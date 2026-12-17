using System.IO;
using System.Runtime.InteropServices;
using Glider.Core;

namespace Glider.Windows;

public sealed record NativeWindowInfo(
    nint Hwnd,
    uint Pid,
    ulong StartTime,
    PixelRect Bounds,
    string ClassName,
    string Title,
    bool IsStoreFrame);

/// <summary>
/// Process identity (PID + FILETIME creation time) and window enumeration matching
/// upstream clients/windows/src/winlist.rs &amp; win/probe.rs.
/// </summary>
public static class ProcessWindowEnumerator
{
    public const string FrameHostClass = "ApplicationFrameWindow";
    public const string CoreWindowClass = "Windows.UI.Core.CoreWindow";
    public const string FrameHostImage = "ApplicationFrameHost.exe";

    private static readonly HashSet<string> ShellClasses = new(StringComparer.Ordinal)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd", "#32769"
    };

    private static readonly HashSet<string> FolderClasses = new(StringComparer.Ordinal)
    {
        "CabinetWClass", "ExploreWClass"
    };

    private static readonly HashSet<string> AmbiguousHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "windowsterminal", "windowsterminal.exe", "wt", "wt.exe",
        "applicationframehost", "applicationframehost.exe"
    };

    public static bool IsAmbiguousTargetName(string? targetApp)
    {
        if (string.IsNullOrWhiteSpace(targetApp)) return false;
        return AmbiguousHosts.Contains(targetApp.Trim());
    }

    public static ulong? GetProcessStartTime(uint pid)
    {
        if (pid == 0) return null;
        var h = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION | Win32Native.SYNCHRONIZE, false, pid);
        if (h == 0) return null;
        try
        {
            // WaitForSingleObject(..., 0) == WAIT_TIMEOUT confirms the process is still running.
            if (Win32Native.WaitForSingleObject(h, 0) != Win32Native.WAIT_TIMEOUT)
            {
                return null;
            }
            if (!Win32Native.GetProcessTimes(h, out var created, out _, out _, out _))
            {
                return null;
            }
            var val = created.ToUInt64();
            return val != 0 ? val : null;
        }
        finally
        {
            Win32Native.CloseHandle(h);
        }
    }

    public static bool IsTargetAlive(TargetBinding binding) =>
        GetProcessStartTime(binding.Pid) == binding.StartTime;

    public static string? GetProcessImageName(uint pid)
    {
        if (pid == 0) return null;
        var h = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == 0) return null;
        try
        {
            var buf = new char[1024];
            var size = (uint)buf.Length;
            if (!Win32Native.QueryFullProcessImageNameW(h, Win32Native.PROCESS_NAME_WIN32, buf, ref size))
            {
                return null;
            }
            return new string(buf, 0, (int)size);
        }
        finally
        {
            Win32Native.CloseHandle(h);
        }
    }

    public static IReadOnlyList<NativeWindowInfo> EnumerateVisibleWindows(IReadOnlySet<nint>? excludeHwnds = null)
    {
        var selfPid = Win32Native.GetCurrentProcessId();
        var hwnds = new List<nint>(64);
        Win32Native.EnumWindows((h, _) => { hwnds.Add(h); return true; }, 0);

        var startTimes = new Dictionary<uint, ulong?>();
        ulong? CachedStart(uint pid)
        {
            if (!startTimes.TryGetValue(pid, out var val))
            {
                val = GetProcessStartTime(pid);
                startTimes[pid] = val;
            }
            return val;
        }

        var result = new List<NativeWindowInfo>();
        foreach (var h in hwnds)
        {
            if (excludeHwnds is not null && excludeHwnds.Contains(h)) continue;
            if (!Win32Native.IsWindowVisible(h) || Win32Native.IsIconic(h)) continue;
            if (Win32Native.DwmGetWindowAttribute(h, Win32Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
            {
                continue;
            }

            if (Win32Native.DwmGetWindowAttribute(h, Win32Native.DWMWA_EXTENDED_FRAME_BOUNDS, out Win32Native.RECT bounds, Marshal.SizeOf<Win32Native.RECT>()) != 0)
            {
                if (!Win32Native.GetWindowRect(h, out bounds)) continue;
            }

            var w = bounds.Right - bounds.Left;
            var ht = bounds.Bottom - bounds.Top;
            if (w <= 0 || ht <= 0) continue;

            _ = Win32Native.GetWindowThreadProcessId(h, out var rawPid);
            if (rawPid == 0 || rawPid == selfPid) continue;

            var cls = GetClassName(h);
            var title = GetWindowTitle(h);

            // Resolve UWP / Store CoreWindow inside ApplicationFrameWindow.
            var ownerPid = rawPid;
            var isStoreFrame = false;
            if (string.Equals(cls, FrameHostClass, StringComparison.Ordinal))
            {
                var corePid = FindCoreWindowPid(h);
                if (corePid is null) continue; // Suspended UWP frame without live CoreWindow.
                ownerPid = corePid.Value;
                isStoreFrame = true;
            }

            var st = CachedStart(ownerPid);
            if (st is null) continue;

            result.Add(new NativeWindowInfo(
                h,
                ownerPid,
                st.Value,
                new PixelRect(bounds.Left, bounds.Top, w, ht),
                cls,
                title,
                isStoreFrame));
        }

        return result;
    }

    public static TargetBinding? ResolveTarget(string executableName, IReadOnlySet<nint>? excludeHwnds, out string? refusalReason)
    {
        refusalReason = null;
        if (string.IsNullOrWhiteSpace(executableName))
        {
            refusalReason = "Private mode requires a target executable name.";
            return null;
        }

        var trimmed = executableName.Trim();
        if (AmbiguousHosts.Contains(trimmed))
        {
            refusalReason = $"Refusing shared host '{trimmed}' in Private mode: tabs or frames may belong to unrelated processes.";
            return null;
        }

        var normalized = trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? trimmed[..^4]
            : trimmed;

        var visible = EnumerateVisibleWindows(excludeHwnds);
        foreach (var win in visible)
        {
            var img = GetProcessImageName(win.Pid);
            if (string.IsNullOrEmpty(img)) continue;
            var stem = Path.GetFileNameWithoutExtension(img);
            if (string.Equals(stem, normalized, StringComparison.OrdinalIgnoreCase))
            {
                return new TargetBinding(win.Pid, win.StartTime, Path.GetFileName(img));
            }
        }

        refusalReason = $"No visible top-level window matched '{executableName}'.";
        return null;
    }

    public static (uint Pid, nint OwnerHwnd) ResolveWindowOwner(nint hwnd)
    {
        _ = Win32Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (string.Equals(GetClassName(hwnd), FrameHostClass, StringComparison.Ordinal))
        {
            nint coreHwnd = 0;
            uint corePid = 0;
            Win32Native.EnumChildWindows(hwnd, (child, _lp) =>
            {
                if (string.Equals(GetClassName(child), CoreWindowClass, StringComparison.Ordinal))
                {
                    Win32Native.GetWindowThreadProcessId(child, out var childPid);
                    corePid = childPid;
                    coreHwnd = child;
                    return false;
                }
                return true;
            }, 0);
            if (coreHwnd != 0 && corePid != 0)
            {
                return (corePid, coreHwnd);
            }
        }
        return (pid, hwnd);
    }

    /// <summary>
    /// Windows belonging to `target` in bottom-to-top paint order (excluding Explorer desktop/taskbar when a folder window exists).
    /// </summary>
    public static IReadOnlyList<NativeWindowInfo> PaintOrderForTarget(IReadOnlyList<NativeWindowInfo> allTopMostFirst, TargetBinding target)
    {
        var owned = allTopMostFirst
            .Where(w => w.Pid == target.Pid && w.StartTime == target.StartTime)
            .ToList();

        var hasFolder = owned.Any(w => FolderClasses.Contains(w.ClassName));
        if (hasFolder)
        {
            owned = owned.Where(w => !string.IsNullOrEmpty(w.ClassName) && !ShellClasses.Contains(w.ClassName)).ToList();
        }

        owned.Reverse(); // EnumWindows is topmost first; reverse gives bottom-to-top composite order.
        return owned;
    }

    public static IReadOnlyList<nint> AxWindowsForTarget(IReadOnlyList<NativeWindowInfo> allTopMostFirst, TargetBinding target)
    {
        var owned = allTopMostFirst
            .Where(w => w.Pid == target.Pid && w.StartTime == target.StartTime)
            .ToList();

        var hasFolder = owned.Any(w => FolderClasses.Contains(w.ClassName));
        if (hasFolder)
        {
            owned = owned.Where(w => !string.IsNullOrEmpty(w.ClassName) && !ShellClasses.Contains(w.ClassName)).ToList();
        }

        return owned.Select(w => ResolveWindowOwner(w.Hwnd).OwnerHwnd).ToList();
    }

    private static uint? FindCoreWindowPid(nint frameHwnd)
    {
        uint found = 0;
        Win32Native.EnumChildWindows(frameHwnd, (child, _lp) =>
        {
            if (string.Equals(GetClassName(child), CoreWindowClass, StringComparison.Ordinal))
            {
                Win32Native.GetWindowThreadProcessId(child, out var childPid);
                found = childPid;
                return false;
            }
            return true;
        }, 0);
        return found != 0 ? found : null;
    }

    public static string GetClassName(nint hwnd)
    {
        var buf = new char[256];
        var n = Win32Native.GetClassNameW(hwnd, buf, buf.Length);
        return n > 0 ? new string(buf, 0, n) : "";
    }

    public static string GetWindowTitle(nint hwnd)
    {
        var buf = new char[512];
        var n = Win32Native.GetWindowTextW(hwnd, buf, buf.Length);
        return n > 0 ? new string(buf, 0, n) : "";
    }
}
