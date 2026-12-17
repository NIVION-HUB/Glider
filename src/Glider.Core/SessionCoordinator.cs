using System.Diagnostics;
using Glider.Protocol;

namespace Glider.Core;

public sealed record ConfirmationPromptState(string ConfirmId, string? CmdId, string Summary, double CountdownS);

public sealed record TaskHistoryItem(string TaskId, string Title, string State, double ElapsedS);

/// <summary>
/// Central coordinator between BrainProcessManager, GliderWebSocketSession,
/// DisclosureService, Capture/UIA/Background/Hooks, and CompanionStateMachine.
/// </summary>
public sealed class SessionCoordinator : IAsyncDisposable
{
    private readonly BrainProcessManager _brainManager;
    private readonly DisclosureService _disclosure;
    private readonly ConsentService _consent;
    private readonly CommandLedger _ledger = new();
    private readonly IScreenCaptureService _capture;
    private readonly IAccessibilityService _uia;
    private readonly IActionExecutor _executor;
    private readonly ISafetyHookService _hooks;
    private readonly IAudioCaptureService? _audio;
    private readonly IEnvironmentProbe? _envProbe;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private GliderWebSocketSession? _ws;
    private CancellationTokenSource? _sessionCts;
    private Task? _captureLoopTask;

    private OperatingMode _requestedMode = OperatingMode.DryRun;
    private OperatingMode _effectiveMode = OperatingMode.DryRun;
    private CaptureScope _captureScope = CaptureScope.FullScreen;
    private string? _targetAppName;
    private TargetBinding? _boundTarget;

    private DisplayInfo _activeDisplay = new() { Id = 1, WidthPt = 1920, HeightPt = 1080, Scale = 1.0, Origin = [0, 0] };
    private int _lastFrameW = 1920;
    private int _lastFrameH = 1080;
    private double[] _lastRegion = [0, 0, 1920, 1080];
    private uint _frameSeq;
    private uint _audioSeq;
    private int _audioChunksSent;
    private double _lastStateReportTs = -10;
    private double? _framesHeldSince;
    private string? _lastFramesHeldReason;
    private volatile bool _hasSentFirstFrame;
    private volatile bool _isTaskActive;
    private volatile bool _voiceStreaming;

    public CompanionStateMachine Companion { get; } = new();
    public SessionCreated? ActiveSession { get; private set; }
    public DisclosureReport? PendingDisclosure { get; private set; }
    public ConfirmationPromptState? ActiveConfirmation { get; private set; }
    public bool IsConnected => _ws is { IsVerified: true };
    public bool IsRecordingVoice => _voiceStreaming;
    public OperatingMode EffectiveMode => _effectiveMode;

    public event Action<string, string>? ConnectionChanged;
    public event Action<DisclosureReport>? DisclosureRequired;
    public event Action<CompanionSnapshot>? CompanionChanged;
    public event Action<string>? SayReceived;
    public event Action<TaskUpdated>? TaskUpdatedReceived;
    public event Action<ConfirmationPromptState?>? ConfirmationChanged;
    public event Action<string>? ErrorReceived;
    public event Action<bool>? RecordingChanged;

    public SessionCoordinator(
        BrainProcessManager brainManager,
        DisclosureService disclosure,
        ConsentService consent,
        IScreenCaptureService capture,
        IAccessibilityService uia,
        IActionExecutor executor,
        ISafetyHookService hooks,
        IAudioCaptureService? audio = null,
        IEnvironmentProbe? envProbe = null)
    {
        _brainManager = brainManager;
        _disclosure = disclosure;
        _consent = consent;
        _capture = capture;
        _uia = uia;
        _executor = executor;
        _hooks = hooks;
        _audio = audio;
        _envProbe = envProbe;

        _hooks.DoubleEscapeTriggered += OnDoubleEscape;
        _hooks.UserTakeoverInputObserved += OnUserTakeover;
        _hooks.PushToTalkStarted += OnHookPushToTalkStarted;
        _hooks.PushToTalkStopped += OnHookPushToTalkStopped;
        _hooks.HandsFreeToggled += OnHookHandsFreeToggled;
        _hooks.HookFailed += OnHookFailure;

        if (_audio is not null)
        {
            _audio.ChunkCaptured += OnAudioChunkCaptured;
            _audio.CaptureFailed += OnAudioCaptureFailed;
        }
    }

    public double SessionTimeSeconds => _clock.Elapsed.TotalSeconds;

    public async Task ConnectAsync(
        Uri preferredBrainUri,
        string pythonExe,
        string brainRoot,
        string? providerSpec,
        OperatingMode requestedMode,
        CaptureScope captureScope,
        string? targetAppName,
        IReadOnlyDictionary<string, string>? extraEnv = null,
        Func<DisclosureReport, Task<bool>>? interactiveDisclosurePrompt = null,
        CancellationToken ct = default)
    {
        await DisconnectAsync().ConfigureAwait(false);

        _requestedMode = requestedMode;
        _captureScope = captureScope;
        _targetAppName = targetAppName;
        _boundTarget = null;
        _ledger.Clear();

        if (_captureScope == CaptureScope.PrivateApp && !string.IsNullOrWhiteSpace(_targetAppName))
        {
            _boundTarget = _capture.FindTargetProcess(_targetAppName, out var refusal);
            if (_boundTarget is null)
            {
                var errMsg = refusal ?? $"Private mode: visible window for '{_targetAppName}' not found.";
                Companion.OnError(errMsg);
                EmitCompanion();
                ErrorReceived?.Invoke(errMsg);
                ConnectionChanged?.Invoke("unreachable", errMsg);
                return;
            }
        }

        _effectiveMode = _consent.CoerceEffectiveMode(_requestedMode, _boundTarget is not null);
        ConnectionChanged?.Invoke("connecting", "");

        var uri = await _brainManager.EnsureBrainAsync(preferredBrainUri, pythonExe, brainRoot, providerSpec, extraEnv, ct)
            .ConfigureAwait(false);

        var displays = _capture.GetDisplays();
        if (displays.Count > 0)
        {
            _activeDisplay = displays[0];
            _lastRegion = [_activeDisplay.Origin[0], _activeDisplay.Origin[1], _activeDisplay.WidthPt, _activeDisplay.HeightPt];
        }

        var ws = new GliderWebSocketSession();
        ws.EnvelopeReceived += OnEnvelopeReceivedAsync;
        ws.Disconnected += OnWebSocketDisconnected;

        var nonce = _brainManager.OwnerToken is not null ? OwnerProof.GenerateNonce() : null;
        // ADR-06: Advertise only implemented & tested capabilities (ax.query, ax.elements).
        var create = new SessionCreate
        {
            Client = "Glider.Windows/0.3",
            Platform = "windows",
            Displays = displays,
            Modes = _consent.AllowDriveMode
                ? ["dry-run", "background", "drive", "guide"]
                : ["dry-run", "background", "guide"],
            Mode = _effectiveMode.ToWireString(),
            InputBackend = _effectiveMode switch
            {
                OperatingMode.Drive => "windows-sendinput",
                OperatingMode.Background => "windows-uia",
                _ => "dry-run"
            },
            Capture = _captureScope == CaptureScope.PrivateApp ? "app" : "screen",
            TargetApp = _captureScope == CaptureScope.PrivateApp ? _targetAppName : null,
            Capabilities = ["ax.query", "ax.elements"],
            DriveConsent = _consent.AllowDriveMode,
            Confirmations = _consent.ConfirmationsEnabled
        };

        var created = await ws.ConnectAndVerifyAsync(uri, create, _brainManager.OwnerToken, nonce, ct)
            .ConfigureAwait(false);

        _ws = ws;
        ActiveSession = created;

        var report = DisclosureService.BuildReport(created, create.Capture ?? "screen", create.TargetApp);
        if (report.SendsExternally && !_disclosure.HasConsented(report))
        {
            PendingDisclosure = report;
            var accepted = false;
            if (interactiveDisclosurePrompt is not null)
            {
                accepted = await interactiveDisclosurePrompt(report).ConfigureAwait(false);
            }
            else
            {
                DisclosureRequired?.Invoke(report);
            }

            if (!accepted)
            {
                await DisconnectAsync().ConfigureAwait(false);
                ConnectionChanged?.Invoke("off", "Disclosure required before capturing or sending data.");
                return;
            }
            _disclosure.RecordConsent(report);
            PendingDisclosure = null;
        }

        _hooks.Start();
        if (!_hooks.IsRunning && _effectiveMode == OperatingMode.Drive)
        {
            // Fail closed if hooks cannot run in Drive mode.
            _effectiveMode = OperatingMode.DryRun;
        }

        ConnectionChanged?.Invoke("connected", $"{_effectiveMode.ToWireString()} · {created.Provider}");
        _sessionCts = new CancellationTokenSource();
        _captureLoopTask = Task.Run(() => RunCaptureLoopAsync(_sessionCts.Token), CancellationToken.None);
    }

    public async Task AskAsync(string prompt)
    {
        if (_ws is null || !_ws.IsVerified || string.IsNullOrWhiteSpace(prompt))
        {
            return;
        }

        if (_isTaskActive)
        {
            ErrorReceived?.Invoke("Busy — stop the active task first.");
            return;
        }

        if (!await EnsureFirstFrameAsync().ConfigureAwait(false))
        {
            return;
        }

        await SendClientStateAsync(framesHeld: null, framesHeldSince: null, CancellationToken.None).ConfigureAwait(false);
        _isTaskActive = true;
        Companion.OnUserTaskStarted();
        EmitCompanion();
        await _ws.SendControlAsync(ProtocolEventTypes.InputTextAppend, new InputTextAppend { Text = prompt.Trim() })
            .ConfigureAwait(false);
    }

    public bool StartPushToTalk()
    {
        if (_voiceStreaming) return true;
        if (_ws is null || !_ws.IsVerified)
        {
            ErrorReceived?.Invoke("Voice input is unavailable until Glider finishes connecting.");
            return false;
        }
        if (_audio is null)
        {
            ErrorReceived?.Invoke("Microphone capture service is not initialized.");
            return false;
        }
        if (_isTaskActive)
        {
            ErrorReceived?.Invoke("Busy — stop the active task first.");
            return false;
        }

        Interlocked.Exchange(ref _audioChunksSent, 0);
        if (!_audio.TryStart(out var err))
        {
            var msg = string.IsNullOrWhiteSpace(err) ? "Could not open microphone." : err!;
            Companion.OnError(msg);
            EmitCompanion();
            ErrorReceived?.Invoke(msg);
            return false;
        }

        _voiceStreaming = true;
        Companion.ClearError();
        Companion.ClearLocalPause();
        Companion.OnMicChanged(true, 0);
        EmitCompanion();
        RecordingChanged?.Invoke(true);
        return true;
    }

    public async Task StopPushToTalkAsync(bool sendAudio = true)
    {
        if (!_voiceStreaming && (_audio is null || !_audio.IsRecording))
        {
            return;
        }

        _voiceStreaming = false;
        _handsFreeSession = false;
        _audio?.Stop();
        Companion.OnMicChanged(false, 0);
        EmitCompanion();
        RecordingChanged?.Invoke(false);

        if (!sendAudio || _ws is not { IsVerified: true })
        {
            return;
        }

        if (Volatile.Read(ref _audioChunksSent) == 0)
        {
            ErrorReceived?.Invoke("No audio captured — hold Ctrl+Space or Mic slightly longer while speaking.");
            return;
        }

        if (!await EnsureFirstFrameAsync().ConfigureAwait(false))
        {
            return;
        }

        await SendClientStateAsync(framesHeld: null, framesHeldSince: null, CancellationToken.None).ConfigureAwait(false);
        await _ws.SendControlAsync(ProtocolEventTypes.InputAudioEnd, new EmptyPayload(), ts: SessionTimeSeconds)
            .ConfigureAwait(false);
    }

    private async Task<bool> EnsureFirstFrameAsync()
    {
        for (var i = 0; i < 30 && !_hasSentFirstFrame && _ws is { IsVerified: true }; i++)
        {
            await Task.Delay(50).ConfigureAwait(false);
        }

        if (!_hasSentFirstFrame)
        {
            ErrorReceived?.Invoke(_lastFramesHeldReason ?? "Screen capture is not ready yet.");
            return false;
        }

        return true;
    }

    public async Task StopAsync(string scope = "escape")
    {
        await StopPushToTalkAsync(sendAudio: false).ConfigureAwait(false);
        _isTaskActive = false;
        Companion.OnLocalPauseOrTakeover();
        EmitCompanion();

        var released = _executor.ReleaseAll();
        if (_ws is { IsVerified: true })
        {
            await _ws.SendControlAsync(
                ProtocolEventTypes.ComputerInputNack,
                new InputNack { Scope = scope, CmdIds = [], Released = released })
                .ConfigureAwait(false);
        }
    }

    public async Task ReplyConfirmAsync(string confirmId, bool approved)
    {
        ActiveConfirmation = null;
        Companion.OnConfirmCleared();
        EmitCompanion();
        ConfirmationChanged?.Invoke(null);

        if (_ws is { IsVerified: true })
        {
            await _ws.SendControlAsync(
                ProtocolEventTypes.ConfirmReply,
                new ConfirmReply { ConfirmId = confirmId, Approved = approved })
                .ConfigureAwait(false);
        }
    }

    private async Task RunCaptureLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _ws is { IsVerified: true })
        {
            try
            {
                if (_boundTarget is not null && !_capture.IsTargetAlive(_boundTarget))
                {
                    await EmitFramesHeldAsync("Bound target process exited.", ct).ConfigureAwait(false);
                    break;
                }

                // Extract password bounding rectangles cleanly BEFORE encoding JPEG.
                IReadOnlyList<PixelRect>? passwordMasks = null;
                var uiaHealthy = true;
                if (_boundTarget is not null)
                {
                    _ = _uia.RefreshTable($"t_{_frameSeq + 1}", _frameSeq + 1, _boundTarget, _lastRegion, _lastFrameW, _lastFrameH, out passwordMasks, out uiaHealthy);
                    if (!uiaHealthy)
                    {
                        await EmitFramesHeldAsync("UI Automation inaccessible; holding frames to protect passwords.", ct)
                            .ConfigureAwait(false);
                        await Task.Delay(500, ct).ConfigureAwait(false);
                        continue;
                    }
                }

                var captureTs = SessionTimeSeconds;
                var attempt = _capture.TryCapture(_captureScope, _boundTarget, passwordMasks, captureTs);
                if (attempt.FramesHeldReason is not null)
                {
                    await EmitFramesHeldAsync(attempt.FramesHeldReason, ct).ConfigureAwait(false);
                    await Task.Delay(500, ct).ConfigureAwait(false);
                    continue;
                }

                if (attempt.Frame is { } frame)
                {
                    var wasHeld = _framesHeldSince is not null;
                    _framesHeldSince = null;
                    _lastFramesHeldReason = null;

                    if (wasHeld)
                    {
                        await SendClientStateAsync(framesHeld: null, framesHeldSince: null, ct).ConfigureAwait(false);
                    }

                    var seq = Interlocked.Increment(ref _frameSeq);
                    _lastFrameW = frame.Width;
                    _lastFrameH = frame.Height;
                    _lastRegion = frame.Region;

                    if (_ws.TryEnqueueScreenFrame(
                        frame.CapturedTs,
                        seq,
                        frame.JpegBytes,
                        new FrameMeta
                        {
                            Seq = seq,
                            Width = frame.Width,
                            Height = frame.Height,
                            Display = frame.DisplayId,
                            Scale = frame.Scale,
                            ChangedRect = [],
                            Region = frame.Region,
                            Windows = frame.WindowCount,
                            Captured = frame.CapturedTs
                        }))
                    {
                        _hasSentFirstFrame = true;
                    }

                    var now = SessionTimeSeconds;
                    if (!wasHeld && now - _lastStateReportTs >= 1.0)
                    {
                        await SendClientStateAsync(framesHeld: null, framesHeldSince: null, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                await EmitFramesHeldAsync(DiagnosticRedactor.Redact(ex.Message), ct).ConfigureAwait(false);
            }

            await Task.Delay(333, ct).ConfigureAwait(false);
        }
    }

    public static string SanitizeFramesHeldReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return "frames held";
        }

        var chars = reason.Select(c => char.IsControl(c) ? ' ' : c).ToArray();
        var collapsed = string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (string.IsNullOrEmpty(collapsed))
        {
            return "frames held";
        }

        return collapsed.Length > 200 ? collapsed[..200] : collapsed;
    }

    private async Task EmitFramesHeldAsync(string reason, CancellationToken ct)
    {
        var safeReason = SanitizeFramesHeldReason(reason);
        _framesHeldSince ??= SessionTimeSeconds;
        _lastFramesHeldReason = safeReason;
        await SendClientStateAsync(safeReason, _framesHeldSince, ct).ConfigureAwait(false);
    }

    private async Task SendClientStateAsync(string? framesHeld, double? framesHeldSince, CancellationToken ct)
    {
        if (_ws is not { IsVerified: true } || ct.IsCancellationRequested)
        {
            return;
        }

        _lastStateReportTs = SessionTimeSeconds;
        var ptr = _envProbe?.GetCursorPosition() ?? new Point2D { X = 0, Y = 0 };
        var front = _boundTarget?.ExecutableName ?? _envProbe?.GetForegroundExecutable();
        await _ws.SendControlAsync(
            ProtocolEventTypes.ClientState,
            new ClientState
            {
                Held = [],
                FrontmostApp = front,
                Pointer = ptr,
                DriveConsent = _consent.AllowDriveMode,
                FramesHeld = framesHeld,
                FramesHeldSince = framesHeldSince
            },
            ts: _lastStateReportTs).ConfigureAwait(false);
    }

    private async Task OnEnvelopeReceivedAsync(Envelope env)
    {
        switch (env.Type)
        {
            case ProtocolEventTypes.ComputerLabelUpdated:
            {
                var lbl = ProtocolCodec.DeserializeData<LabelUpdated>(env);
                Companion.OnBrainLabel(lbl.Label);
                EmitCompanion();
                break;
            }
            case ProtocolEventTypes.ComputerSafetyStarted:
            {
                var safety = ProtocolCodec.DeserializeData<SafetyEvent>(env);
                var (lx, ly) = MapSafetyTarget(safety.Target);
                Companion.OnSafetyStarted(safety.CmdId, lx, ly);
                EmitCompanion();
                break;
            }
            case ProtocolEventTypes.ComputerSafetyFinished:
            {
                var safety = ProtocolCodec.DeserializeData<SafetyEvent>(env);
                Companion.OnSafetyFinished(safety.CmdId, safety.Withdrawn == true);
                EmitCompanion();
                break;
            }
            case ProtocolEventTypes.ComputerCommands:
            {
                var cmds = ProtocolCodec.DeserializeData<CommandsEvent>(env);
                await HandleCommandsAsync(cmds).ConfigureAwait(false);
                break;
            }
            case ProtocolEventTypes.ConfirmRequest:
            {
                var req = ProtocolCodec.DeserializeData<ConfirmRequest>(env);
                ActiveConfirmation = new ConfirmationPromptState(req.ConfirmId, req.CmdId, req.Summary, req.CountdownS);
                Companion.OnConfirmRequested();
                EmitCompanion();
                ConfirmationChanged?.Invoke(ActiveConfirmation);
                break;
            }
            case ProtocolEventTypes.TaskUpdated:
            {
                var task = ProtocolCodec.DeserializeData<TaskUpdated>(env);
                _isTaskActive = task.State is "running" or "paused" or "waiting_confirm";
                Companion.OnTaskUpdated(task.State);
                EmitCompanion();
                TaskUpdatedReceived?.Invoke(task);
                break;
            }
            case ProtocolEventTypes.Say:
            {
                var say = ProtocolCodec.DeserializeData<SayEvent>(env);
                SayReceived?.Invoke(say.Text);
                break;
            }
            case ProtocolEventTypes.Error:
            {
                _isTaskActive = false;
                var err = ProtocolCodec.DeserializeData<ErrorEvent>(env);
                var redacted = DiagnosticRedactor.Redact(err.Message);
                Companion.OnError(redacted);
                EmitCompanion();
                ErrorReceived?.Invoke(redacted);
                break;
            }
            case ProtocolEventTypes.AxQuery:
            {
                var q = ProtocolCodec.DeserializeData<AxQuery>(env);
                var axResult = _uia.Query(q.QueryId, q.App, _boundTarget, _lastRegion, _lastFrameW, _lastFrameH);
                if (_ws is { IsVerified: true })
                {
                    await _ws.SendControlAsync(ProtocolEventTypes.AxResult, axResult, ts: SessionTimeSeconds)
                        .ConfigureAwait(false);
                }
                break;
            }
        }
    }

    private async Task HandleCommandsAsync(CommandsEvent ev)
    {
        var results = new List<CommandResult>();
        foreach (var cmd in ev.Cmds)
        {
            if (!_ledger.TryClaim(cmd.CmdId))
            {
                continue; // Deduplicate retried cmd_ids.
            }

            if (!CommandLineParser.TryParse(cmd.Line, out var parsed) || parsed is null)
            {
                results.Add(new CommandResult
                {
                    CmdId = cmd.CmdId,
                    Ok = true,
                    At = SessionTimeSeconds,
                    Observed = new Dictionary<string, object?> { ["via"] = "noop", ["planned"] = Array.Empty<string>() }
                });
                continue;
            }

            var (ox, oy) = MapWireTarget(cmd.Target);
            Companion.OnCommandDispatched(cmd.CmdId, ox, oy, parsed.Verb is "click" or "double" or "drag");
            EmitCompanion();

            // Client-side mode safety: Guide and Dry-run NEVER post OS input; Drive requires explicit consent.
            var effective = _consent.CoerceEffectiveMode(_effectiveMode, _boundTarget is not null);
            ActionExecutionResult exec;
            if (parsed.IsElementCommand && cmd.Element is not null)
            {
                exec = _uia.ExecuteElementAction(
                    parsed.Verb,
                    cmd.Element.N,
                    cmd.Element.Table,
                    parsed.Text,
                    cmd.AxOnly == true,
                    effective,
                    _boundTarget,
                    SessionTimeSeconds);
            }
            else
            {
                exec = _executor.ExecuteRaw(parsed, effective, _boundTarget, _activeDisplay, _lastFrameW, _lastFrameH, SessionTimeSeconds);
            }

            Companion.OnCommandAcknowledged(cmd.CmdId);
            EmitCompanion();

            results.Add(new CommandResult
            {
                CmdId = cmd.CmdId,
                Ok = exec.Ok,
                At = exec.PostedAtTs,
                Error = exec.Error,
                Observed = new Dictionary<string, object?>
                {
                    ["via"] = exec.ObservedVia,
                    ["planned"] = exec.Planned
                }
            });
        }

        if (results.Count > 0 && _ws is { IsVerified: true })
        {
            await _ws.SendControlAsync(
                ProtocolEventTypes.ComputerCommandResults,
                new CommandResults { Results = results },
                ts: SessionTimeSeconds).ConfigureAwait(false);
        }
    }

    private (double? X, double? Y) MapSafetyTarget(TargetPoint? target) => MapWireTarget(target);

    private (double? X, double? Y) MapWireTarget(TargetPoint? target)
    {
        if (target is null) return (null, null);
        var gx = _activeDisplay.Origin[0] + (target.X + 0.5) * _activeDisplay.WidthPt / Math.Max(1, _lastFrameW);
        var gy = _activeDisplay.Origin[1] + (target.Y + 0.5) * _activeDisplay.HeightPt / Math.Max(1, _lastFrameH);
        return (gx, gy);
    }

    private volatile bool _handsFreeSession;

    private void OnDoubleEscape() => _ = StopAsync("escape");

    private void OnHookPushToTalkStarted()
    {
        if (_handsFreeSession) return;
        _ = StartPushToTalk();
    }

    private void OnHookPushToTalkStopped()
    {
        if (_handsFreeSession) return;
        _ = StopPushToTalkAsync(sendAudio: true);
    }

    private void OnHookHandsFreeToggled()
    {
        if (_voiceStreaming)
        {
            _handsFreeSession = false;
            _ = StopPushToTalkAsync(sendAudio: true);
        }
        else
        {
            _handsFreeSession = true;
            if (!StartPushToTalk())
            {
                _handsFreeSession = false;
            }
        }
    }

    private void OnAudioChunkCaptured(byte[] pcmChunk, double rms)
    {
        if (!_voiceStreaming || _ws is not { IsVerified: true })
        {
            return;
        }

        var seq = Interlocked.Increment(ref _audioSeq);
        if (_ws.TryEnqueueAudioChunk(SessionTimeSeconds, seq, pcmChunk))
        {
            Interlocked.Increment(ref _audioChunksSent);
        }
        Companion.OnMicChanged(true, rms);
        EmitCompanion();
    }

    private void OnAudioCaptureFailed(string reason)
    {
        _ = StopPushToTalkAsync(sendAudio: false);
        var plain = DiagnosticRedactor.Redact(reason);
        Companion.OnError(plain);
        EmitCompanion();
        ErrorReceived?.Invoke(plain);
    }

    private void OnUserTakeover()
    {
        // Only abort an actively running Drive task on user input takeover; idle cursor motion must not pause.
        if (_effectiveMode == OperatingMode.Drive && _isTaskActive)
        {
            _ = StopAsync("user-input");
        }
    }

    private void OnHookFailure(string reason)
    {
        Companion.OnLocalPauseOrTakeover();
        EmitCompanion();
        ErrorReceived?.Invoke(DiagnosticRedactor.Redact(reason));
        _ = StopAsync("escape");
    }

    private void OnWebSocketDisconnected(Exception? ex)
    {
        var msg = ex is null ? "" : DiagnosticRedactor.Redact(ex.Message);
        ConnectionChanged?.Invoke(ex is null ? "off" : "unreachable", msg);
    }

    private void EmitCompanion() => CompanionChanged?.Invoke(Companion.Snapshot());

    public async Task DisconnectAsync()
    {
        _isTaskActive = false;
        _hasSentFirstFrame = false;
        _framesHeldSince = null;
        _lastFramesHeldReason = null;
        _voiceStreaming = false;
        _handsFreeSession = false;
        _audio?.Stop();
        Companion.OnMicChanged(false, 0);
        RecordingChanged?.Invoke(false);
        _hooks.Stop();
        _sessionCts?.Cancel();
        if (_captureLoopTask is not null)
        {
            await Task.WhenAny(_captureLoopTask, Task.Delay(500)).ConfigureAwait(false);
        }
        _sessionCts?.Dispose();
        _sessionCts = null;

        if (_ws is not null)
        {
            await _ws.DisposeAsync().ConfigureAwait(false);
            _ws = null;
        }
        ActiveSession = null;
    }

    public async ValueTask DisposeAsync()
    {
        _hooks.DoubleEscapeTriggered -= OnDoubleEscape;
        _hooks.UserTakeoverInputObserved -= OnUserTakeover;
        _hooks.PushToTalkStarted -= OnHookPushToTalkStarted;
        _hooks.PushToTalkStopped -= OnHookPushToTalkStopped;
        _hooks.HandsFreeToggled -= OnHookHandsFreeToggled;
        _hooks.HookFailed -= OnHookFailure;
        if (_audio is not null)
        {
            _audio.ChunkCaptured -= OnAudioChunkCaptured;
            _audio.CaptureFailed -= OnAudioCaptureFailed;
        }
        await DisconnectAsync().ConfigureAwait(false);
        await _brainManager.DisposeAsync().ConfigureAwait(false);
    }
}
