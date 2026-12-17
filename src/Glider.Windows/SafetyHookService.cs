using System.Runtime.InteropServices;
using Glider.Core;

namespace Glider.Windows;

/// <summary>
/// Dedicated Win32 low-level hook thread (WH_KEYBOARD_LL + WH_MOUSE_LL):
/// - Never swallows input (always calls CallNextHookEx)
/// - Ignores Glider-tagged input (OurTag in dwExtraInfo)
/// - Fires DoubleEscapeTriggered on two Esc presses within 1.0 s
/// - Fails closed via HookFailed if GetMessageW fails (-1) or hooks cannot install
/// </summary>
public sealed class SafetyHookService : ISafetyHookService
{
    private Thread? _thread;
    private uint _threadId;
    private Win32Native.LowLevelHookProc? _kbProc;
    private Win32Native.LowLevelHookProc? _mouseProc;
    private double? _lastEscTime;
    private double? _lastHandsFreeTapTime;
    private readonly HashSet<uint> _downKeys = [];
    private volatile bool _pttActive;
    private ShortcutBinding _pushToTalk = PreferencesService.ParseShortcut("Ctrl+Space");
    private ShortcutBinding _handsFree = PreferencesService.ParseShortcut("DoubleTap:RightAlt");
    private readonly ManualResetEventSlim _ready = new(false);
    private volatile bool _running;

    public bool IsRunning => _running;
    public event Action? DoubleEscapeTriggered;
    public event Action? UserTakeoverInputObserved;
    public event Action? PushToTalkStarted;
    public event Action? PushToTalkStopped;
    public event Action? HandsFreeToggled;
    public event Action<string>? HookFailed;

    public void UpdateShortcuts(ShortcutBinding? pushToTalk, ShortcutBinding? handsFree)
    {
        if (pushToTalk is not null) _pushToTalk = pushToTalk;
        if (handsFree is not null) _handsFree = handsFree;
    }

    public static bool EvaluateChordMatch(ShortcutBinding binding, uint vk, bool ctrl, bool shift, bool alt, bool win)
    {
        if (!KeyMatches(binding.VirtualKey, vk)) return false;
        // For standalone modifier bindings (e.g. RightAlt), ignore its own modifier group flag.
        var ctrlReq = binding.RequireCtrl && !IsCtrlVk(vk);
        var shiftReq = binding.RequireShift && !IsShiftVk(vk);
        var altReq = binding.RequireAlt && !IsAltVk(vk);
        var winReq = binding.RequireWin && !IsWinVk(vk);
        return (!ctrlReq || ctrl) && (!shiftReq || shift) && (!altReq || alt) && (!winReq || win);
    }

    private static bool KeyMatches(uint expectedVk, uint actualVk) => expectedVk switch
    {
        0x10 or Win32Native.VK_LSHIFT or Win32Native.VK_RSHIFT => expectedVk == actualVk || (expectedVk == 0x10 && IsShiftVk(actualVk)),
        0x11 or Win32Native.VK_LCONTROL or Win32Native.VK_RCONTROL => expectedVk == actualVk || (expectedVk == 0x11 && IsCtrlVk(actualVk)),
        0x12 or Win32Native.VK_LMENU or Win32Native.VK_RMENU => expectedVk == actualVk || (expectedVk == 0x12 && IsAltVk(actualVk)),
        0x5B or Win32Native.VK_RWIN => expectedVk == actualVk,
        _ => expectedVk == actualVk
    };

    private static bool IsCtrlVk(uint vk) => vk is Win32Native.VK_CONTROL or Win32Native.VK_LCONTROL or Win32Native.VK_RCONTROL;
    private static bool IsShiftVk(uint vk) => vk is Win32Native.VK_SHIFT or Win32Native.VK_LSHIFT or Win32Native.VK_RSHIFT;
    private static bool IsAltVk(uint vk) => vk is Win32Native.VK_MENU or Win32Native.VK_LMENU or Win32Native.VK_RMENU;
    private static bool IsWinVk(uint vk) => vk is Win32Native.VK_LWIN or Win32Native.VK_RWIN;

    public static bool EvaluateEscapeSequence(ref double? lastEscSeconds, double nowSeconds, double windowSeconds = 1.0)
    {
        if (lastEscSeconds.HasValue && nowSeconds - lastEscSeconds.Value >= 0 && nowSeconds - lastEscSeconds.Value <= windowSeconds)
        {
            lastEscSeconds = null;
            return true;
        }
        lastEscSeconds = nowSeconds;
        return false;
    }

    public void Start()
    {
        if (_running) return;
        _ready.Reset();
        _thread = new Thread(HookThreadProc) { IsBackground = true, Name = "GliderSafetyHooks" };
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(2));
    }

    private void HookThreadProc()
    {
        // Create thread message queue before installing hooks or accepting WM_QUIT.
        Win32Native.PeekMessageW(out _, 0, 0, 0, 0);
        _threadId = Win32Native.GetCurrentThreadId();

        _kbProc = (nCode, wParam, lParam) =>
        {
            if (nCode >= 0)
            {
                var info = Marshal.PtrToStructure<Win32Native.KBDLLHOOKSTRUCT>(lParam);
                var tagged = (nint)info.DwExtraInfo == Win32Native.OurTag;
                var wp = (uint)wParam;
                var isDown = wp is Win32Native.WM_KEYDOWN or Win32Native.WM_SYSKEYDOWN;
                var isUp = wp is Win32Native.WM_KEYUP or Win32Native.WM_SYSKEYUP;

                if (!tagged)
                {
                    var isRepeat = isDown && !_downKeys.Add(info.VkCode);
                    if (isUp) _downKeys.Remove(info.VkCode);

                    var ctrl = _downKeys.Any(IsCtrlVk) || (Win32Native.GetAsyncKeyState(Win32Native.VK_CONTROL) & 0x8000) != 0;
                    var shift = _downKeys.Any(IsShiftVk) || (Win32Native.GetAsyncKeyState(Win32Native.VK_SHIFT) & 0x8000) != 0;
                    var alt = _downKeys.Any(IsAltVk) || (Win32Native.GetAsyncKeyState(Win32Native.VK_MENU) & 0x8000) != 0;
                    var win = _downKeys.Any(IsWinVk) || (Win32Native.GetAsyncKeyState(Win32Native.VK_LWIN) & 0x8000) != 0;

                    var ptt = _pushToTalk;
                    var hf = _handsFree;

                    if (isDown && !isRepeat)
                    {
                        var now = Environment.TickCount64 / 1000.0;
                        if (info.VkCode == Win32Native.VK_ESCAPE)
                        {
                            if (EvaluateEscapeSequence(ref _lastEscTime, now))
                            {
                                DoubleEscapeTriggered?.Invoke();
                            }
                            return Win32Native.CallNextHookEx(0, nCode, wParam, lParam);
                        }

                        if (!hf.IsDoubleTap && EvaluateChordMatch(hf, info.VkCode, ctrl, shift, alt, win))
                        {
                            HandsFreeToggled?.Invoke();
                            if (!IsCtrlVk(info.VkCode) && !IsShiftVk(info.VkCode) && !IsAltVk(info.VkCode)) return 1;
                            return Win32Native.CallNextHookEx(0, nCode, wParam, lParam);
                        }

                        if (hf.IsDoubleTap && KeyMatches(hf.VirtualKey, info.VkCode) && EvaluateEscapeSequence(ref _lastHandsFreeTapTime, now, 0.45))
                        {
                            _pttActive = false;
                            HandsFreeToggled?.Invoke();
                            return Win32Native.CallNextHookEx(0, nCode, wParam, lParam);
                        }

                        if (!ptt.IsDoubleTap && EvaluateChordMatch(ptt, info.VkCode, ctrl, shift, alt, win))
                        {
                            if (!_pttActive)
                            {
                                _pttActive = true;
                                PushToTalkStarted?.Invoke();
                            }
                            if (info.VkCode == Win32Native.VK_SPACE) return 1;
                            return Win32Native.CallNextHookEx(0, nCode, wParam, lParam);
                        }

                        if (!_pttActive && !IsCtrlVk(info.VkCode) && !IsShiftVk(info.VkCode) && !IsAltVk(info.VkCode) && !IsWinVk(info.VkCode))
                        {
                            UserTakeoverInputObserved?.Invoke();
                        }
                    }
                    else if (isUp && _pttActive)
                    {
                        var releasedTarget = KeyMatches(ptt.VirtualKey, info.VkCode);
                        var lostMod = (ptt.RequireCtrl && IsCtrlVk(info.VkCode)) ||
                                      (ptt.RequireShift && IsShiftVk(info.VkCode)) ||
                                      (ptt.RequireAlt && IsAltVk(info.VkCode)) ||
                                      (ptt.RequireWin && IsWinVk(info.VkCode));
                        if (releasedTarget || lostMod)
                        {
                            _pttActive = false;
                            PushToTalkStopped?.Invoke();
                        }
                    }
                }
            }
            return Win32Native.CallNextHookEx(0, nCode, wParam, lParam);
        };

        _mouseProc = (nCode, wParam, lParam) =>
        {
            if (nCode >= 0)
            {
                var info = Marshal.PtrToStructure<Win32Native.MSLLHOOKSTRUCT>(lParam);
                var tagged = (nint)info.DwExtraInfo == Win32Native.OurTag;
                var wp = (uint)wParam;
                if (!tagged && wp is Win32Native.WM_LBUTTONDOWN or Win32Native.WM_RBUTTONDOWN or Win32Native.WM_MBUTTONDOWN or Win32Native.WM_MOUSEWHEEL or Win32Native.WM_MOUSEHWHEEL)
                {
                    UserTakeoverInputObserved?.Invoke();
                }
            }
            return Win32Native.CallNextHookEx(0, nCode, wParam, lParam);
        };

        var hMod = Win32Native.GetModuleHandleW(null);
        var hKb = Win32Native.SetWindowsHookExW(Win32Native.WH_KEYBOARD_LL, _kbProc, hMod, 0);
        if (hKb == 0)
        {
            _running = false;
            _ready.Set();
            HookFailed?.Invoke("Failed to install keyboard safety hook.");
            return;
        }

        var hMouse = Win32Native.SetWindowsHookExW(Win32Native.WH_MOUSE_LL, _mouseProc, hMod, 0);
        if (hMouse == 0)
        {
            Win32Native.UnhookWindowsHookEx(hKb);
            _running = false;
            _ready.Set();
            HookFailed?.Invoke("Failed to install mouse safety hook.");
            return;
        }

        _running = true;
        _ready.Set();
        try
        {
            while (true)
            {
                var gm = Win32Native.GetMessageW(out _, 0, 0, 0);
                if (gm == 0) break;
                if (gm == -1)
                {
                    HookFailed?.Invoke("Windows hook message loop failed (-1); failing closed.");
                    DoubleEscapeTriggered?.Invoke();
                    break;
                }
            }
        }
        finally
        {
            _running = false;
            Win32Native.UnhookWindowsHookEx(hKb);
            Win32Native.UnhookWindowsHookEx(hMouse);
            _threadId = 0;
        }
    }

    public void Stop()
    {
        var tid = _threadId;
        if (tid != 0)
        {
            Win32Native.PostThreadMessageW(tid, Win32Native.WM_QUIT, 0, 0);
            _thread?.Join(TimeSpan.FromSeconds(1));
        }
        _running = false;
    }

    public void Dispose() => Stop();
}
