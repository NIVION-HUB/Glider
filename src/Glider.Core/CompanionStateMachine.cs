namespace Glider.Core;

public enum CompanionVisualState
{
    Idle = 0,
    Listening = 1,
    Thinking = 2,
    Working = 3,
    Paused = 4,
    Error = 5,
    Done = 6
}

public sealed record CompanionSnapshot(
    CompanionVisualState State,
    string PillText,
    string LegendCaption,
    double? TargetX,
    double? TargetY,
    bool ClickRipple,
    double MicRms,
    string? ErrorMessage);

/// <summary>
/// Strict precedence Companion state machine (Plan Section 7.2):
/// 1. Error -> 2. Paused / Pending Confirmation -> 3. Working -> 4. Thinking -> 5. Listening -> 6. Done -> 7. Idle.
/// </summary>
public sealed class CompanionStateMachine
{
    private readonly HashSet<string> _unackedCommands = [];
    private string? _errorMessage;
    private string? _brainLabel;
    private bool _localPaused;
    private bool _hasPendingConfirm;
    private double? _targetX;
    private double? _targetY;
    private bool _clickRipple;
    private string? _previewCmdId;
    private bool _working;
    private bool _micOpen;
    private double _micRms;
    private bool _doneHeld;

    public static string GetLegendCaption(CompanionVisualState state) => state switch
    {
        CompanionVisualState.Idle => "Follows your cursor",
        CompanionVisualState.Listening => "Rings follow your voice",
        CompanionVisualState.Thinking => "Shimmers while it plans",
        CompanionVisualState.Working => "Flies to the spot and acts",
        CompanionVisualState.Paused => "Amber and still. You're in charge",
        CompanionVisualState.Error => "Shakes once, with a plain message",
        CompanionVisualState.Done => "Landed and checked",
        _ => ""
    };

    public CompanionSnapshot Snapshot()
    {
        if (!string.IsNullOrEmpty(_errorMessage))
        {
            return new CompanionSnapshot(
                CompanionVisualState.Error,
                "Error",
                GetLegendCaption(CompanionVisualState.Error),
                null,
                null,
                false,
                0,
                _errorMessage);
        }

        if (_localPaused || _hasPendingConfirm ||
            string.Equals(_brainLabel, "Paused", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(_brainLabel, "Waiting for you", StringComparison.OrdinalIgnoreCase))
        {
            var pill = _hasPendingConfirm ? "Waiting for you" : "Paused";
            return new CompanionSnapshot(
                CompanionVisualState.Paused,
                pill,
                GetLegendCaption(CompanionVisualState.Paused),
                null,
                null,
                false,
                0,
                null);
        }

        if (_working || string.Equals(_brainLabel, "Working", StringComparison.OrdinalIgnoreCase))
        {
            return new CompanionSnapshot(
                CompanionVisualState.Working,
                "Working",
                GetLegendCaption(CompanionVisualState.Working),
                _targetX,
                _targetY,
                _clickRipple,
                0,
                null);
        }

        if (string.Equals(_brainLabel, "Thinking", StringComparison.OrdinalIgnoreCase))
        {
            return new CompanionSnapshot(
                CompanionVisualState.Thinking,
                "Thinking",
                GetLegendCaption(CompanionVisualState.Thinking),
                null,
                null,
                false,
                0,
                null);
        }

        // Listening ONLY when mic hardware capture is genuinely open (never solely from resting brain label).
        if (_micOpen)
        {
            return new CompanionSnapshot(
                CompanionVisualState.Listening,
                "Listening",
                GetLegendCaption(CompanionVisualState.Listening),
                null,
                null,
                false,
                _micRms,
                null);
        }

        if (_doneHeld && _unackedCommands.Count == 0)
        {
            return new CompanionSnapshot(
                CompanionVisualState.Done,
                "Done",
                GetLegendCaption(CompanionVisualState.Done),
                null,
                null,
                false,
                0,
                null);
        }

        return new CompanionSnapshot(
            CompanionVisualState.Idle,
            "",
            GetLegendCaption(CompanionVisualState.Idle),
            null,
            null,
            false,
            0,
            null);
    }

    public void OnUserTaskStarted()
    {
        _errorMessage = null;
        _localPaused = false;
        _doneHeld = false;
        _brainLabel = "Thinking";
    }

    public void OnBrainLabel(string label)
    {
        _brainLabel = label;
        if (!string.Equals(label, "Error", StringComparison.OrdinalIgnoreCase))
        {
            _errorMessage = null;
        }
        // "Listening" resting label from brain clears pending working/target preview cleanly.
        if (string.Equals(label, "Listening", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(label, "Paused", StringComparison.OrdinalIgnoreCase))
        {
            _working = false;
            _targetX = null;
            _targetY = null;
            _previewCmdId = null;
        }
    }

    public void OnSafetyStarted(string cmdId, double? targetX, double? targetY)
    {
        if (targetX is not null && targetY is not null)
        {
            _previewCmdId = cmdId;
            _targetX = targetX;
            _targetY = targetY;
            _clickRipple = false;
            _working = true;
            _doneHeld = false;
        }
    }

    public void OnSafetyFinished(string cmdId, bool withdrawn)
    {
        if (withdrawn && string.Equals(_previewCmdId, cmdId, StringComparison.Ordinal))
        {
            _working = false;
            _targetX = null;
            _targetY = null;
            _previewCmdId = null;
        }
    }

    public void OnCommandDispatched(string cmdId, double? targetX, double? targetY, bool isClick)
    {
        _unackedCommands.Add(cmdId);
        _doneHeld = false;
        _errorMessage = null;
        if (targetX is not null && targetY is not null)
        {
            _targetX = targetX;
            _targetY = targetY;
            _clickRipple = isClick;
        }
        _working = true;
    }

    public void OnCommandAcknowledged(string cmdId)
    {
        _unackedCommands.Remove(cmdId);
        if (_unackedCommands.Count == 0)
        {
            _working = false;
        }
    }

    public void OnConfirmRequested()
    {
        _hasPendingConfirm = true;
        _working = false;
    }

    public void OnConfirmCleared() => _hasPendingConfirm = false;

    public void OnLocalPauseOrTakeover()
    {
        _localPaused = true;
        _working = false;
        _targetX = null;
        _targetY = null;
        _doneHeld = false;
    }

    public void ClearLocalPause() => _localPaused = false;

    public void OnMicChanged(bool isOpen, double rms = 0)
    {
        _micOpen = isOpen;
        _micRms = isOpen ? Math.Clamp(rms, 0.0, 1.0) : 0.0;
    }

    public void OnError(string plainMessage)
    {
        _errorMessage = DiagnosticRedactor.Redact(plainMessage);
        _working = false;
        _doneHeld = false;
    }

    public void ClearError() => _errorMessage = null;

    public void OnTaskUpdated(string state)
    {
        if (string.Equals(state, "done", StringComparison.OrdinalIgnoreCase))
        {
            _working = false;
            _targetX = null;
            _targetY = null;
            _hasPendingConfirm = false;
            _brainLabel = null;
            if (_unackedCommands.Count == 0 && !_localPaused)
            {
                _doneHeld = true;
            }
        }
        else if (string.Equals(state, "stopped", StringComparison.OrdinalIgnoreCase))
        {
            // Never show Done for stopped/failed tasks.
            _doneHeld = false;
            _working = false;
            _targetX = null;
            _targetY = null;
            _hasPendingConfirm = false;
            _localPaused = true;
        }
    }

    public void OnDonePulseExpired() => _doneHeld = false;
}
