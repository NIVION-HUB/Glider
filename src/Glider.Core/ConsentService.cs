namespace Glider.Core;

public enum OperatingMode
{
    DryRun,
    Background,
    Drive,
    Guide
}

public static class OperatingModeExtensions
{
    public static string ToWireString(this OperatingMode mode) => mode switch
    {
        OperatingMode.DryRun => "dry-run",
        OperatingMode.Background => "background",
        OperatingMode.Drive => "drive",
        OperatingMode.Guide => "guide",
        _ => "dry-run"
    };

    public static OperatingMode ParseWire(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "background" => OperatingMode.Background,
        "drive" => OperatingMode.Drive,
        "guide" => OperatingMode.Guide,
        _ => OperatingMode.DryRun
    };
}

/// <summary>
/// Deny-by-default policy for mode capabilities, Drive consent (deferred in Milestone 1),
/// and confirmation timeout fallback.
/// </summary>
public sealed class ConsentService
{
    public bool AllowDriveMode { get; set; }
    public bool ConfirmationsEnabled { get; set; } = true;

    public OperatingMode CoerceEffectiveMode(OperatingMode requested, bool hasBoundPrivateTarget) => requested switch
    {
        OperatingMode.Drive when !AllowDriveMode => OperatingMode.DryRun,
        OperatingMode.Background when !hasBoundPrivateTarget => OperatingMode.DryRun,
        _ => requested
    };

    public static bool ResolveHeadlessOrTimeoutConfirmation() => false; // Timeout or missing UI always denies.
}
