using System.Runtime.InteropServices;
using Glider.Core;
using Glider.Protocol;

namespace Glider.Windows;

/// <summary>
/// Dry-run, Guide, and Background action executor matching upstream clients/windows/src/background.rs
/// and win/input.rs:
/// - Dry-run: zero OS input; returns planned trace.
/// - Guide: client-enforced refusal of all input commands.
/// - Background: requires bound Private target; verifies WindowFromPoint and focus window ownership;
///   posts window messages without moving the mouse cursor; refuses modifier key combos.
/// - Drive: global SendInput tagged with Win32Native.OurTag, held-input tracking, and 1,000-char limit.
/// </summary>
public sealed class BackgroundActionExecutor : IActionExecutor
{
    public const int MaxTypeLength = 1000;
    private readonly object _heldGate = new();
    private readonly HashSet<ushort> _heldVks = [];
    private readonly HashSet<string> _heldMouseButtons = [];
    private static readonly HashSet<string> ModifierNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "cmd", "win", "rightcmd", "shift", "rightshift", "control", "ctrl", "rightcontrol", "option", "alt", "rightoption", "fn"
    };

    private static readonly Dictionary<string, ushort> VkNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["return"] = 0x0D, ["enter"] = 0x0D,
        ["tab"] = 0x09,
        ["escape"] = 0x1B, ["esc"] = 0x1B,
        ["backspace"] = 0x08, ["back"] = 0x08,
        ["delete"] = 0x2E, ["del"] = 0x2E,
        ["space"] = 0x20,
        ["left"] = 0x25, ["up"] = 0x26, ["right"] = 0x27, ["down"] = 0x28,
        ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pagedown"] = 0x22,
        ["ctrl"] = 0x11, ["control"] = 0x11,
        ["shift"] = 0x10,
        ["alt"] = 0x12, ["option"] = 0x12,
        ["win"] = 0x5B, ["cmd"] = 0x5B, ["super"] = 0x5B, ["meta"] = 0x5B, ["command"] = 0x5B,
        ["f1"] = 0x70, ["f2"] = 0x71, ["f3"] = 0x72, ["f4"] = 0x73,
        ["f5"] = 0x74, ["f6"] = 0x75, ["f7"] = 0x76, ["f8"] = 0x77,
        ["f9"] = 0x78, ["f10"] = 0x79, ["f11"] = 0x7A, ["f12"] = 0x7B
    };

    public static bool ContainsModifierKey(string? combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) return false;
        return combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(ModifierNames.Contains);
    }

    public static ActionExecutionResult ValidateForMode(ParsedCommand cmd, OperatingMode mode, TargetBinding? target, double nowTs)
    {
        if (mode == OperatingMode.Guide && cmd.IsInputPosting)
        {
            return new ActionExecutionResult(false, nowTs, "noop", [], "guide_refused_input");
        }

        if (mode == OperatingMode.DryRun || cmd.IsDrawOrNonAct)
        {
            return new ActionExecutionResult(true, nowTs, mode == OperatingMode.DryRun ? "dry-run" : "noop", [$"{cmd.Verb}"]);
        }

        if (mode == OperatingMode.Drive)
        {
            if (cmd.Verb == "type" && (cmd.Text?.Length ?? 0) > MaxTypeLength)
            {
                return new ActionExecutionResult(false, nowTs, "noop", [], "type_too_long");
            }
            return new ActionExecutionResult(true, nowTs, "sendinput", []);
        }

        if (target is null)
        {
            return new ActionExecutionResult(false, nowTs, "noop", [], "no_target_app");
        }

        if (cmd.Verb is "press" or "hold" or "release" && ContainsModifierKey(cmd.KeyCombo))
        {
            return new ActionExecutionResult(false, nowTs, "noop", [], "background mode cannot send modifier shortcuts; drive mode required");
        }

        return new ActionExecutionResult(true, nowTs, "pid-events", []);
    }

    public ActionExecutionResult ExecuteRaw(
        ParsedCommand cmd,
        OperatingMode mode,
        TargetBinding? target,
        DisplayInfo display,
        int frameW,
        int frameH,
        double nowTs)
    {
        var precheck = ValidateForMode(cmd, mode, target, nowTs);
        if (!precheck.Ok || precheck.ObservedVia is "dry-run" or "noop")
        {
            return precheck;
        }

        if (mode == OperatingMode.Drive)
        {
            return ExecuteDrive(cmd, display, frameW, frameH, nowTs);
        }

        // Map screenshot pixel -> physical global pixel without moving cursor.
        var gx = cmd.X.HasValue ? (int)Math.Round(display.Origin[0] + (cmd.X.Value + 0.5) * display.WidthPt / Math.Max(1, frameW)) : 0;
        var gy = cmd.Y.HasValue ? (int)Math.Round(display.Origin[1] + (cmd.Y.Value + 0.5) * display.HeightPt / Math.Max(1, frameH)) : 0;

        switch (cmd.Verb)
        {
            case "wait":
                Thread.Sleep(Math.Clamp(cmd.WaitMs ?? 0, 0, 30_000));
                return new ActionExecutionResult(true, nowTs, "pid-events", [$"wait({cmd.WaitMs})"]);

            case "click" or "double" or "move":
            {
                var pt = new Win32Native.POINT { X = gx, Y = gy };
                var hwnd = Win32Native.WindowFromPoint(pt);
                if (!IsOwnedByTarget(hwnd, target!))
                {
                    return new ActionExecutionResult(false, nowTs, "pid-events", [], "off_target_window");
                }

                if (cmd.Verb == "move")
                {
                    return new ActionExecutionResult(true, nowTs, "pid-events", [$"bg_hover({gx},{gy})"]);
                }

                Win32Native.ScreenToClient(hwnd, ref pt);
                var lparam = (nint)((pt.Y << 16) | (pt.X & 0xFFFF));
                var (downMsg, upMsg, mk) = cmd.Button switch
                {
                    "right" => (Win32Native.WM_RBUTTONDOWN, Win32Native.WM_RBUTTONUP, Win32Native.MK_RBUTTON),
                    "middle" => (Win32Native.WM_MBUTTONDOWN, Win32Native.WM_MBUTTONUP, Win32Native.MK_MBUTTON),
                    _ => (Win32Native.WM_LBUTTONDOWN, Win32Native.WM_LBUTTONUP, Win32Native.MK_LBUTTON)
                };

                var count = cmd.Verb == "double" ? 2 : Math.Max(1, cmd.ClickCount);
                for (var i = 0; i < count; i++)
                {
                    Win32Native.PostMessageW(hwnd, downMsg, mk, lparam);
                    Thread.Sleep(25);
                    Win32Native.PostMessageW(hwnd, upMsg, 0, lparam);
                }
                return new ActionExecutionResult(true, nowTs, "pid-events", [$"{cmd.Verb}({gx},{gy})"]);
            }

            case "scroll":
            {
                var pt = new Win32Native.POINT { X = gx, Y = gy };
                var hwnd = Win32Native.WindowFromPoint(pt);
                if (!IsOwnedByTarget(hwnd, target!))
                {
                    return new ActionExecutionResult(false, nowTs, "pid-events", [], "off_target_window");
                }
                var lparam = (nint)((gy << 16) | (gx & 0xFFFF));
                if (cmd.Dy is not null && cmd.Dy.Value != 0)
                {
                    var delta = (short)Math.Clamp(cmd.Dy.Value * 120, short.MinValue, short.MaxValue);
                    Win32Native.PostMessageW(hwnd, Win32Native.WM_MOUSEWHEEL, (nuint)((uint)(delta << 16)), lparam);
                }
                if (cmd.Dx is not null && cmd.Dx.Value != 0)
                {
                    var delta = (short)Math.Clamp(-cmd.Dx.Value * 120, short.MinValue, short.MaxValue);
                    Win32Native.PostMessageW(hwnd, Win32Native.WM_MOUSEHWHEEL, (nuint)((uint)(delta << 16)), lparam);
                }
                return new ActionExecutionResult(true, nowTs, "pid-events", [$"scroll({gx},{gy})"]);
            }

            case "type":
            {
                var focus = ResolveTargetFocusWindow(target!);
                if (focus == 0)
                {
                    return new ActionExecutionResult(false, nowTs, "pid-events", [], "background_focus");
                }
                foreach (var ch in cmd.Text ?? "")
                {
                    Win32Native.PostMessageW(focus, Win32Native.WM_CHAR, ch, 0);
                }
                return new ActionExecutionResult(true, nowTs, "pid-events", [$"type({(cmd.Text ?? "").Length} chars)"]);
            }

            case "press":
            {
                if (!VkNames.TryGetValue(cmd.KeyCombo ?? "", out var vk))
                {
                    return new ActionExecutionResult(false, nowTs, "pid-events", [], "bad_command");
                }
                var focus = ResolveTargetFocusWindow(target!);
                if (focus == 0)
                {
                    return new ActionExecutionResult(false, nowTs, "pid-events", [], "background_focus");
                }
                Win32Native.PostMessageW(focus, Win32Native.WM_KEYDOWN, vk, 0);
                Win32Native.PostMessageW(focus, Win32Native.WM_KEYUP, vk, 0);
                return new ActionExecutionResult(true, nowTs, "pid-events", [$"press({cmd.KeyCombo})"]);
            }

            default:
                return new ActionExecutionResult(false, nowTs, "noop", [], "bad_command");
        }
    }

    public IReadOnlyList<string> ReleaseAll()
    {
        var released = new List<string>();
        List<ushort> vks;
        List<string> btns;
        lock (_heldGate)
        {
            vks = [.. _heldVks];
            btns = [.. _heldMouseButtons];
            _heldVks.Clear();
            _heldMouseButtons.Clear();
        }

        var inputs = new List<Win32Native.INPUT>();
        foreach (var vk in vks)
        {
            inputs.Add(MakeKeyInput(vk, up: true));
            released.Add($"vk:0x{vk:X2}");
        }
        foreach (var btn in btns)
        {
            inputs.Add(MakeMouseInput(0, 0, btn switch
            {
                "right" => Win32Native.MOUSEEVENTF_RIGHTUP,
                "middle" => Win32Native.MOUSEEVENTF_MIDDLEUP,
                _ => Win32Native.MOUSEEVENTF_LEFTUP
            }));
            released.Add($"mouse:{btn}");
        }

        if (inputs.Count > 0)
        {
            var arr = inputs.ToArray();
            _ = Win32Native.SendInput((uint)arr.Length, arr, Marshal.SizeOf<Win32Native.INPUT>());
        }
        return released;
    }

    private ActionExecutionResult ExecuteDrive(
        ParsedCommand cmd,
        DisplayInfo display,
        int frameW,
        int frameH,
        double nowTs)
    {
        static (int AbsX, int AbsY) ToAbs(double px, double py, DisplayInfo disp, int fw, int fh)
        {
            var gx = disp.Origin[0] + (px + 0.5) * disp.WidthPt / Math.Max(1, fw);
            var gy = disp.Origin[1] + (py + 0.5) * disp.HeightPt / Math.Max(1, fh);
            var vx = Win32Native.GetSystemMetrics(Win32Native.SM_XVIRTUALSCREEN);
            var vy = Win32Native.GetSystemMetrics(Win32Native.SM_YVIRTUALSCREEN);
            var vw = Math.Max(2, Win32Native.GetSystemMetrics(Win32Native.SM_CXVIRTUALSCREEN));
            var vh = Math.Max(2, Win32Native.GetSystemMetrics(Win32Native.SM_CYVIRTUALSCREEN));
            var ax = Math.Clamp((int)Math.Round((gx - vx) * 65535.0 / (vw - 1)), 0, 65535);
            var ay = Math.Clamp((int)Math.Round((gy - vy) * 65535.0 / (vh - 1)), 0, 65535);
            return (ax, ay);
        }

        switch (cmd.Verb)
        {
            case "wait":
                Thread.Sleep(Math.Clamp(cmd.WaitMs ?? 0, 0, 30_000));
                return new ActionExecutionResult(true, nowTs, "sendinput", [$"wait({cmd.WaitMs})"]);

            case "move" when cmd.X.HasValue && cmd.Y.HasValue:
            {
                var (ax, ay) = ToAbs(cmd.X.Value, cmd.Y.Value, display, frameW, frameH);
                SendInputs(MakeMouseMove(ax, ay));
                return new ActionExecutionResult(true, nowTs, "sendinput", [$"move({cmd.X:0},{cmd.Y:0})"]);
            }

            case "click" or "double" when cmd.X.HasValue && cmd.Y.HasValue:
            {
                var (ax, ay) = ToAbs(cmd.X.Value, cmd.Y.Value, display, frameW, frameH);
                var (downFlag, upFlag) = cmd.Button switch
                {
                    "right" => (Win32Native.MOUSEEVENTF_RIGHTDOWN, Win32Native.MOUSEEVENTF_RIGHTUP),
                    "middle" => (Win32Native.MOUSEEVENTF_MIDDLEDOWN, Win32Native.MOUSEEVENTF_MIDDLEUP),
                    _ => (Win32Native.MOUSEEVENTF_LEFTDOWN, Win32Native.MOUSEEVENTF_LEFTUP)
                };
                SendInputs(MakeMouseMove(ax, ay));
                Thread.Sleep(12);
                var count = cmd.Verb == "double" ? 2 : Math.Max(1, cmd.ClickCount);
                for (var i = 0; i < count; i++)
                {
                    SendInputs(MakeMouseInput(ax, ay, Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK | downFlag));
                    Thread.Sleep(25);
                    SendInputs(MakeMouseInput(ax, ay, Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK | upFlag));
                    if (i + 1 < count) Thread.Sleep(45);
                }
                return new ActionExecutionResult(true, nowTs, "sendinput", [$"{cmd.Verb}({cmd.X:0},{cmd.Y:0})"]);
            }

            case "drag" when cmd.X.HasValue && cmd.Y.HasValue && cmd.X2.HasValue && cmd.Y2.HasValue:
            {
                var (sx, sy) = ToAbs(cmd.X.Value, cmd.Y.Value, display, frameW, frameH);
                var (ex, ey) = ToAbs(cmd.X2.Value, cmd.Y2.Value, display, frameW, frameH);
                lock (_heldGate) _heldMouseButtons.Add("left");
                SendInputs(MakeMouseMove(sx, sy), MakeMouseInput(sx, sy, Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK | Win32Native.MOUSEEVENTF_LEFTDOWN));
                Thread.Sleep(40);
                SendInputs(MakeMouseMove(ex, ey));
                Thread.Sleep(40);
                SendInputs(MakeMouseInput(ex, ey, Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK | Win32Native.MOUSEEVENTF_LEFTUP));
                lock (_heldGate) _heldMouseButtons.Remove("left");
                return new ActionExecutionResult(true, nowTs, "sendinput", [$"drag({cmd.X:0},{cmd.Y:0}->{cmd.X2:0},{cmd.Y2:0})"]);
            }

            case "scroll" when cmd.X.HasValue && cmd.Y.HasValue:
            {
                var (ax, ay) = ToAbs(cmd.X.Value, cmd.Y.Value, display, frameW, frameH);
                SendInputs(MakeMouseMove(ax, ay));
                if (cmd.Dy is not null && cmd.Dy.Value != 0)
                {
                    var d = unchecked((uint)Math.Clamp(cmd.Dy.Value * 120, -32000, 32000));
                    SendInputs(MakeMouseInput(ax, ay, Win32Native.MOUSEEVENTF_WHEEL, d));
                }
                if (cmd.Dx is not null && cmd.Dx.Value != 0)
                {
                    var d = unchecked((uint)Math.Clamp(-cmd.Dx.Value * 120, -32000, 32000));
                    SendInputs(MakeMouseInput(ax, ay, Win32Native.MOUSEEVENTF_HWHEEL, d));
                }
                return new ActionExecutionResult(true, nowTs, "sendinput", [$"scroll({cmd.X:0},{cmd.Y:0})"]);
            }

            case "type":
            {
                var text = cmd.Text ?? "";
                if (text.Length > MaxTypeLength)
                {
                    return new ActionExecutionResult(false, nowTs, "noop", [], "type_too_long");
                }
                foreach (var ch in text)
                {
                    SendInputs(MakeUnicodeKey(ch, up: false), MakeUnicodeKey(ch, up: true));
                    Thread.Sleep(4);
                }
                return new ActionExecutionResult(true, nowTs, "sendinput", [$"type({text.Length} chars)"]);
            }

            case "press" or "hold" or "release":
            {
                var vks = ParseKeyCombo(cmd.KeyCombo);
                if (vks.Count == 0)
                {
                    return new ActionExecutionResult(false, nowTs, "noop", [], "bad_command");
                }

                if (cmd.Verb == "hold")
                {
                    foreach (var vk in vks)
                    {
                        lock (_heldGate) _heldVks.Add(vk);
                        SendInputs(MakeKeyInput(vk, up: false));
                    }
                }
                else if (cmd.Verb == "release")
                {
                    foreach (var vk in Enumerable.Reverse(vks))
                    {
                        lock (_heldGate) _heldVks.Remove(vk);
                        SendInputs(MakeKeyInput(vk, up: true));
                    }
                }
                else
                {
                    foreach (var vk in vks)
                    {
                        lock (_heldGate) _heldVks.Add(vk);
                        SendInputs(MakeKeyInput(vk, up: false));
                        Thread.Sleep(8);
                    }
                    Thread.Sleep(15);
                    foreach (var vk in Enumerable.Reverse(vks))
                    {
                        SendInputs(MakeKeyInput(vk, up: true));
                        lock (_heldGate) _heldVks.Remove(vk);
                    }
                }
                return new ActionExecutionResult(true, nowTs, "sendinput", [$"{cmd.Verb}({cmd.KeyCombo})"]);
            }

            default:
                return new ActionExecutionResult(false, nowTs, "noop", [], "bad_command");
        }
    }

    public static List<ushort> ParseKeyCombo(string? combo)
    {
        var result = new List<ushort>();
        if (string.IsNullOrWhiteSpace(combo)) return result;
        foreach (var raw in combo.Split(['+', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (VkNames.TryGetValue(raw, out var vk))
            {
                result.Add(vk);
            }
            else if (raw.Length == 1)
            {
                var c = char.ToUpperInvariant(raw[0]);
                if ((c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9'))
                {
                    result.Add(c);
                }
                else
                {
                    return [];
                }
            }
            else
            {
                return [];
            }
        }
        return result;
    }

    private static void SendInputs(params Win32Native.INPUT[] inputs)
    {
        if (inputs.Length > 0)
        {
            _ = Win32Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Win32Native.INPUT>());
        }
    }

    private static Win32Native.INPUT MakeMouseMove(int absX, int absY) =>
        MakeMouseInput(absX, absY, Win32Native.MOUSEEVENTF_MOVE | Win32Native.MOUSEEVENTF_ABSOLUTE | Win32Native.MOUSEEVENTF_VIRTUALDESK);

    private static Win32Native.INPUT MakeMouseInput(int dx, int dy, uint flags, uint mouseData = 0) => new()
    {
        Type = Win32Native.INPUT_MOUSE,
        U = new Win32Native.INPUTUNION
        {
            Mi = new Win32Native.MOUSEINPUT
            {
                Dx = dx,
                Dy = dy,
                MouseData = mouseData,
                DwFlags = flags,
                DwExtraInfo = (nuint)Win32Native.OurTag
            }
        }
    };

    private static Win32Native.INPUT MakeKeyInput(ushort vk, bool up)
    {
        uint flags = up ? Win32Native.KEYEVENTF_KEYUP : 0;
        if (vk is 0x25 or 0x26 or 0x27 or 0x28 or 0x21 or 0x22 or 0x23 or 0x24 or 0x2E or 0x5B or 0x5C)
        {
            flags |= Win32Native.KEYEVENTF_EXTENDEDKEY;
        }
        return new Win32Native.INPUT
        {
            Type = Win32Native.INPUT_KEYBOARD,
            U = new Win32Native.INPUTUNION
            {
                Ki = new Win32Native.KEYBDINPUT
                {
                    WVk = vk,
                    DwFlags = flags,
                    DwExtraInfo = (nuint)Win32Native.OurTag
                }
            }
        };
    }

    private static Win32Native.INPUT MakeUnicodeKey(char ch, bool up) => new()
    {
        Type = Win32Native.INPUT_KEYBOARD,
        U = new Win32Native.INPUTUNION
        {
            Ki = new Win32Native.KEYBDINPUT
            {
                WScan = ch,
                DwFlags = Win32Native.KEYEVENTF_UNICODE | (up ? Win32Native.KEYEVENTF_KEYUP : 0),
                DwExtraInfo = (nuint)Win32Native.OurTag
            }
        }
    };

    private static bool IsOwnedByTarget(nint hwnd, TargetBinding target)
    {
        if (hwnd == 0) return false;
        var (pid, _) = ProcessWindowEnumerator.ResolveWindowOwner(hwnd);
        return pid == target.Pid && ProcessWindowEnumerator.IsTargetAlive(target);
    }

    private static nint ResolveTargetFocusWindow(TargetBinding target)
    {
        var visible = ProcessWindowEnumerator.EnumerateVisibleWindows();
        var top = ProcessWindowEnumerator.PaintOrderForTarget(visible, target).LastOrDefault();
        if (top is null) return 0;

        var (_, ownerHwnd) = ProcessWindowEnumerator.ResolveWindowOwner(top.Hwnd);
        var threadId = Win32Native.GetWindowThreadProcessId(ownerHwnd, out _);
        var gui = new Win32Native.GUITHREADINFO { CbSize = (uint)Marshal.SizeOf<Win32Native.GUITHREADINFO>() };
        if (Win32Native.GetGUIThreadInfo(threadId, ref gui))
        {
            foreach (var cand in new[] { gui.HwndFocus, gui.HwndCaret, gui.HwndActive, ownerHwnd })
            {
                if (IsOwnedByTarget(cand, target)) return cand;
            }
        }
        return IsOwnedByTarget(ownerHwnd, target) ? ownerHwnd : 0;
    }

    public void Dispose()
    {
    }
}
