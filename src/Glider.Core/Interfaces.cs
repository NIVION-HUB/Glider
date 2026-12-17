using Glider.Protocol;

namespace Glider.Core;

public enum CaptureScope
{
    FullScreen,
    PrivateApp
}

public sealed record TargetBinding(uint Pid, ulong StartTime, string ExecutableName);

public sealed record PixelRect(int X, int Y, int Width, int Height);

public sealed record CapturedFrame(
    byte[] JpegBytes,
    int Width,
    int Height,
    uint DisplayId,
    double Scale,
    double[] Region,
    int? WindowCount,
    double CapturedTs,
    bool HasProtectedContent);

public sealed record CaptureAttemptResult(
    CapturedFrame? Frame,
    TargetBinding? ActiveTarget,
    string? FramesHeldReason,
    string? ErrorReason);

public sealed record ActionExecutionResult(
    bool Ok,
    double PostedAtTs,
    string ObservedVia,
    IReadOnlyList<string> Planned,
    string? Error = null);

public interface IScreenCaptureService : IDisposable
{
    IReadOnlyList<DisplayInfo> GetDisplays();
    CaptureAttemptResult TryCapture(
        CaptureScope scope,
        TargetBinding? boundTarget,
        IReadOnlyList<PixelRect>? redactRects,
        double captureTs);
    TargetBinding? FindTargetProcess(string executableName, out string? refusalReason);
    bool IsTargetAlive(TargetBinding target);
}

public interface IAccessibilityService : IDisposable
{
    AxResult Query(string queryId, string? app, TargetBinding? target, double[] region, int frameW, int frameH);
    AxElements? RefreshTable(string tableId, uint frameSeq, TargetBinding? target, double[] region, int frameW, int frameH, out IReadOnlyList<PixelRect> passwordRects, out bool uiaHealthy);
    ActionExecutionResult ExecuteElementAction(string verb, int elementId, string tableId, string? text, bool axOnly, OperatingMode mode, TargetBinding? target, double nowTs);
}

public interface IActionExecutor : IDisposable
{
    ActionExecutionResult ExecuteRaw(
        ParsedCommand command,
        OperatingMode mode,
        TargetBinding? target,
        DisplayInfo display,
        int frameW,
        int frameH,
        double nowTs);
    IReadOnlyList<string> ReleaseAll();
}

public sealed record AudioInputDevice(int DeviceId, string Name);

public sealed record ShortcutBinding(
    bool IsDoubleTap,
    bool RequireCtrl,
    bool RequireShift,
    bool RequireAlt,
    bool RequireWin,
    uint VirtualKey,
    string DisplayText);

public interface ISafetyHookService : IDisposable
{
    bool IsRunning { get; }
    event Action? DoubleEscapeTriggered;
    event Action? UserTakeoverInputObserved;
    event Action? PushToTalkStarted;
    event Action? PushToTalkStopped;
    event Action? HandsFreeToggled;
    event Action<string>? HookFailed;
    void UpdateShortcuts(ShortcutBinding? pushToTalk, ShortcutBinding? handsFree);
    void Start();
    void Stop();
}

public interface IAudioCaptureService : IDisposable
{
    bool IsRecording { get; }
    string? ActiveDeviceName { get; }
    event Action<byte[], double>? ChunkCaptured;
    event Action<string>? CaptureFailed;
    IReadOnlyList<AudioInputDevice> GetInputDevices();
    void SetPreferredDevices(IReadOnlyList<string> priorityNames);
    bool TryStart(out string? errorReason);
    void Stop();
}

public interface IEnvironmentProbe
{
    Point2D GetCursorPosition();
    string? GetForegroundExecutable();
}

public interface IFlyCoordinateMapper
{
    (double LogicalX, double LogicalY) PhysicalToOverlayLogical(double physX, double physY);
}
