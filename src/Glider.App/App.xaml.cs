using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using Glider.Core;
using Glider.Protocol;
using Glider.Windows;
using Forms = System.Windows.Forms;

namespace Glider.App;

public partial class App : System.Windows.Application
{
    private Mutex? _instanceMutex;
    private Forms.NotifyIcon? _trayIcon;
    private CompanionOverlayWindow? _overlay;
    private PillWindow? _pill;
    private PopoverWindow? _popover;
    private SettingsWindow? _settings;
    private StatesPreviewWindow? _statesPreview;
    private HistoryWindow? _history;
    private PreferencesService? _prefs;
    private SessionCoordinator? _coordinator;
    private WgcCaptureService? _capture;
    private UiaAccessibilityService? _uia;
    private BackgroundActionExecutor? _executor;
    private SafetyHookService? _hooks;
    private AudioCaptureService? _audio;
    private EnvironmentProbe? _envProbe;

    private OperatingMode _mode = OperatingMode.DryRun;
    private readonly List<string> _recent = [];
    private string _appRoot = "";
    private string _brainRoot = "";
    private string _pythonExe = "python";
    private volatile bool _sawSayForCurrentTask;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instanceMutex = new Mutex(true, @"Local\GliderWindowsAppMutex", out var createdNew);
        if (!createdNew)
        {
            System.Windows.MessageBox.Show("Glider is already running in the system tray.", "Glider", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DiscoverBrainEnvironment();

        var brainManager = new BrainProcessManager();
        var disclosure = new DisclosureService();
        var consent = new ConsentService();
        _capture = new WgcCaptureService();
        _uia = new UiaAccessibilityService();
        _executor = new BackgroundActionExecutor();
        _hooks = new SafetyHookService();
        _audio = new AudioCaptureService();
        _envProbe = new EnvironmentProbe();
        _prefs = new PreferencesService();
        ApplyPreferencesToServices(_prefs.Current);

        _coordinator = new SessionCoordinator(brainManager, disclosure, consent, _capture, _uia, _executor, _hooks, _audio, _envProbe);

        _overlay = new CompanionOverlayWindow();
        _pill = new PillWindow();
        _popover = new PopoverWindow();
        _settings = new SettingsWindow(_audio);
        _statesPreview = new StatesPreviewWindow();
        _history = new HistoryWindow();

        _settings.LoadPreferences(_prefs.Current, _audio);
        var pttBinding = PreferencesService.ParseShortcut(_prefs.Current.PushToTalkShortcut);
        _popover.SetShortcutHint(pttBinding.DisplayText);
        _pill.SetShortcutHint(pttBinding.DisplayText);

        var initialProvider = Environment.GetEnvironmentVariable("GLIDER_PROVIDER")
                              ?? ReadDotEnvValue("GLIDER_PROVIDER")
                              ?? "gemini:gemini-3.1-flash-lite";
        _settings.SelectProvider(initialProvider);

        var initialStt = Environment.GetEnvironmentVariable("GLIDER_STT")
                         ?? ReadDotEnvValue("GLIDER_STT")
                         ?? "gemini:gemini-3.1-flash-lite";
        _settings.SelectStt(initialStt);

        SetupTrayIcon();
        WireEvents(consent);

        ExcludeWindowFromCapture(_overlay);
        ExcludeWindowFromCapture(_pill);
        ExcludeWindowFromCapture(_popover);
        ExcludeWindowFromCapture(_settings);
        ExcludeWindowFromCapture(_statesPreview);
        ExcludeWindowFromCapture(_history);

        _overlay.Show();
        if (_prefs.Current.ShowFloatingPill)
        {
            _pill.PositionBottomCenter(force: true);
            _pill.Show();
        }
        _popover.PositionAbovePill(_pill.IsVisible ? _pill.GetCurrentBounds() : null, force: true);
        _popover.Show();
        _pill.SetMenuVisible(true);

        _ = ConnectSessionAsync(consent);
    }

    private void ApplyPreferencesToServices(GliderPreferences prefs)
    {
        _audio?.SetPreferredDevices(prefs.MicrophonePriority);
        var ptt = PreferencesService.ParseShortcut(prefs.PushToTalkShortcut);
        var hf = PreferencesService.ParseShortcut(prefs.HandsFreeShortcut, "DoubleTap:RightAlt");
        _hooks?.UpdateShortcuts(ptt, hf);
    }

    private void ToggleVoiceFromUi()
    {
        if (_coordinator is null) return;
        if (_coordinator.IsRecordingVoice)
        {
            _ = _coordinator.StopPushToTalkAsync(sendAudio: true);
        }
        else
        {
            _sawSayForCurrentTask = false;
            _popover?.ShowAnswer(null);
            _coordinator.StartPushToTalk();
        }
    }

    private void ExcludeWindowFromCapture(Window win)
    {
        var helper = new WindowInteropHelper(win);
        var hwnd = helper.EnsureHandle();
        DpiCoordinateConverter.TryExcludeWindowFromCapture(hwnd);
        _capture?.RegisterExcludedHwnd(hwnd);
    }

    private void WireEvents(ConsentService consent)
    {
        _popover!.AskSubmitted += text =>
        {
            _sawSayForCurrentTask = false;
            _popover.ShowAnswer(null);
            _ = _coordinator!.AskAsync(text);
        };
        _popover.MicClicked += ToggleVoiceFromUi;
        _popover.MenuVisibilityChanged += vis => _pill?.SetMenuVisible(vis);
        _pill!.ToggleMenuRequested += TogglePopover;
        _pill.MicClicked += ToggleVoiceFromUi;
        _popover.StopClicked += () => _ = _coordinator!.StopAsync("escape");
        _popover.RetryClicked += () => _ = ConnectSessionAsync(consent);
        _popover.ModeChanged += newMode =>
        {
            if (newMode == OperatingMode.Drive && !consent.AllowDriveMode)
            {
                var choice = System.Windows.MessageBox.Show(
                    "Enable Drive mode?\n\nIn Drive mode, Glider will use real mouse clicks and keyboard typing on your screen. Press Esc twice within 1 second anytime to stop immediately.",
                    "Enable Glider Drive Mode",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (choice != MessageBoxResult.Yes)
                {
                    _popover.SetMode(_mode, consent.AllowDriveMode);
                    return;
                }
                consent.AllowDriveMode = true;
                _settings!.SetDriveConsent(true);
            }

            if (newMode == OperatingMode.Background &&
                !(_settings!.SelectedScope == CaptureScope.PrivateApp && !string.IsNullOrWhiteSpace(_settings.TargetExecutable)))
            {
                _popover.ShowAnswer("Background mode requires selecting a Private Target App in Settings > Privacy.");
                _popover.SetMode(_mode, consent.AllowDriveMode);
                return;
            }

            _mode = consent.CoerceEffectiveMode(newMode, hasBoundPrivateTarget: _settings!.SelectedScope == CaptureScope.PrivateApp && !string.IsNullOrWhiteSpace(_settings.TargetExecutable));
            _popover.SetMode(_mode, consent.AllowDriveMode);
            _ = ConnectSessionAsync(consent);
        };
        _popover.OpenSettingsRequested += () =>
        {
            _settings!.RefreshMicrophoneList(_prefs?.Current.MicrophonePriority);
            _settings.Show();
            _settings.Activate();
        };
        _popover.OpenHistoryRequested += () => { _history!.Show(); _history.Activate(); };
        _popover.OpenStatesRequested += () => { _statesPreview!.Show(); _statesPreview.Activate(); };
        _popover.QuitRequested += Shutdown;

        _settings!.GeneralPreferencesChanged += (show, follow, reduced) => _overlay!.SetPreferences(show, follow, reduced);
        _settings.PillVisibilityPreferenceChanged += showPill =>
        {
            if (_prefs is not null)
            {
                _prefs.Save(_prefs.Current with { ShowFloatingPill = showPill });
            }
            if (showPill)
            {
                _pill?.PositionBottomCenter(force: false);
                _pill?.Show();
            }
            else
            {
                _pill?.Hide();
            }
        };
        _settings.MicrophonePriorityChanged += list =>
        {
            _audio?.SetPreferredDevices(list);
            if (_prefs is not null)
            {
                _prefs.Save(_prefs.Current with { MicrophonePriority = list.ToList() });
            }
        };
        _settings.ShortcutsChanged += (pttRaw, hfRaw) =>
        {
            if (_prefs is not null)
            {
                var updated = _prefs.Current with { PushToTalkShortcut = pttRaw, HandsFreeShortcut = hfRaw };
                _prefs.Save(updated);
                ApplyPreferencesToServices(updated);
            }
            var ptt = PreferencesService.ParseShortcut(pttRaw);
            _popover.SetShortcutHint(ptt.DisplayText);
            _pill?.SetShortcutHint(ptt.DisplayText);
        };
        _settings.OpenStatesRequested += () => { _statesPreview!.Show(); _statesPreview.Activate(); };
        _settings.SessionConfigApplyRequested += () =>
        {
            consent.ConfirmationsEnabled = _settings.ConfirmationsEnabled;
            consent.AllowDriveMode = _settings.DriveConsentAllowed;
            _popover.SetMode(_mode, consent.AllowDriveMode);
            _ = ConnectSessionAsync(consent);
        };

        _statesPreview!.TestFlightRequested += () =>
        {
            _overlay!.ApplySnapshot(new CompanionSnapshot(CompanionVisualState.Working, "Working", "", null, null, false, 0, null));
            _overlay.FlyToDip(540, 320, ripple: true);
        };

        _coordinator!.ConnectionChanged += (st, info) => _popover.SetConnection(st, info);
        _coordinator.CompanionChanged += snap =>
        {
            _overlay!.ApplySnapshot(snap);
            _pill?.ApplyCompanionSnapshot(snap);
        };
        _coordinator.RecordingChanged += rec =>
        {
            _popover.SetRecording(rec);
            _pill?.SetRecording(rec);
        };
        _coordinator.SayReceived += txt =>
        {
            _sawSayForCurrentTask = true;
            _popover.ShowAnswer(txt);
        };
        _coordinator.ErrorReceived += msg => _popover.ShowAnswer(msg);
        _coordinator.TaskUpdatedReceived += t =>
        {
            if (t.State is "done" or "stopped")
            {
                _popover.ShowTask(null);
                var note = ExtractFirstNote(t.Notes);
                if (t.State == "done" && !_sawSayForCurrentTask && !string.IsNullOrWhiteSpace(note))
                {
                    var text = _coordinator.EffectiveMode == OperatingMode.DryRun
                        ? $"Dry-run preview (nothing clicked): {note}"
                        : note;
                    _popover.ShowAnswer(text);
                }
                _recent.Insert(0, $"{t.Title} ({t.State})");
                _popover.UpdateRecent(_recent);
                _history!.SetItems(_recent);
            }
            else
            {
                _sawSayForCurrentTask = false;
                _popover.ShowTask(t.Title);
            }
        };
        _coordinator.ConfirmationChanged += prompt =>
        {
            if (prompt is null) return;
            Dispatcher.BeginInvoke(() =>
            {
                var win = new ConfirmWindow(prompt);
                ExcludeWindowFromCapture(win);
                var approved = win.ShowDialog() == true;
                _ = _coordinator.ReplyConfirmAsync(prompt.ConfirmId, approved);
            });
        };
    }

    private async Task ConnectSessionAsync(ConsentService consent)
    {
        try
        {
            var provider = _settings!.SelectedProvider;
            var scope = _settings.SelectedScope;
            var target = _settings.TargetExecutable;
            var extraEnv = CollectSecretEnvVars();
            var uri = new Uri("ws://127.0.0.1:8765/v1/session");

            _popover!.SetSendingSummary($"{_mode.ToWireString()} · {provider}");
            await _coordinator!.ConnectAsync(
                uri,
                _pythonExe,
                _brainRoot,
                provider,
                _mode,
                scope,
                target,
                extraEnv,
                report =>
                {
                    var tcs = new TaskCompletionSource<bool>();
                    Dispatcher.BeginInvoke(() =>
                    {
                        var dlg = new DisclosureWindow(report);
                        ExcludeWindowFromCapture(dlg);
                        tcs.SetResult(dlg.ShowDialog() == true);
                    });
                    return tcs.Task;
                });
        }
        catch (Exception ex)
        {
            _popover!.SetConnection("unreachable", DiagnosticRedactor.Redact(ex.Message));
        }
    }

    private void DiscoverBrainEnvironment()
    {
        var probeDirs = new[]
        {
            Environment.CurrentDirectory,
            AppContext.BaseDirectory
        };

        foreach (var d in probeDirs)
        {
            var cur = new DirectoryInfo(d);
            while (cur is not null)
            {
                var brainDir = Path.Combine(cur.FullName, "brain");
                if (File.Exists(Path.Combine(brainDir, "src", "glider", "cli.py")))
                {
                    _appRoot = cur.FullName;
                    _brainRoot = brainDir;
                    var venvPy = Path.Combine(cur.FullName, ".venv", "Scripts", "python.exe");
                    if (File.Exists(venvPy))
                    {
                        _pythonExe = venvPy;
                    }
                    return;
                }
                cur = cur.Parent;
            }
        }
    }

    private Dictionary<string, string> CollectSecretEnvVars()
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        string[] keys = ["GEMINI_API_KEY", "GOOGLE_API_KEY", "OPENAI_API_KEY", "ANTHROPIC_API_KEY", "OPENROUTER_API_KEY", "DEEPSEEK_API_KEY", "AI_GATEWAY_API_KEY"];
        foreach (var k in keys)
        {
            var secret = CredentialStore.ReadSecret(k) ?? Environment.GetEnvironmentVariable(k) ?? ReadDotEnvValue(k);
            if (!string.IsNullOrEmpty(secret))
            {
                dict[k] = secret;
            }
        }

        // Configure speech-to-text so Ctrl+Space / mic button works cleanly with active keys.
        var sttSpec = _settings?.SelectedStt;
        if (!string.IsNullOrWhiteSpace(sttSpec))
        {
            dict["GLIDER_STT"] = sttSpec;
        }
        else if (dict.ContainsKey("GEMINI_API_KEY") || dict.ContainsKey("GOOGLE_API_KEY"))
        {
            dict["GLIDER_STT"] = "gemini:gemini-3.1-flash-lite";
        }

        // Keep brain state/run logs inside this standalone folder cleanly.
        if (!string.IsNullOrEmpty(_appRoot))
        {
            dict["GLIDER_DATA_DIR"] = Path.Combine(_appRoot, ".glider-brain");
            dict["GLIDER_RUNS_DIR"] = Path.Combine(_appRoot, ".glider-runs");
        }
        return dict;
    }

    private string? ReadDotEnvValue(string name)
    {
        var envBase = string.IsNullOrEmpty(_appRoot) ? Environment.CurrentDirectory : _appRoot;
        var path = Path.Combine(envBase, ".env");
        if (!File.Exists(path)) return null;
        foreach (var raw in File.ReadAllLines(path))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var idx = line.IndexOf('=');
            if (idx <= 0) continue;
            if (string.Equals(line[..idx].Trim(), name, StringComparison.Ordinal))
            {
                var val = line[(idx + 1)..].Trim();
                if (val.Length > 0) return val;
            }
        }
        return null;
    }

    private void SetupTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Glider", null, (_, _) => TogglePopover());
        menu.Items.Add("Cursor States", null, (_, _) => { _statesPreview?.Show(); _statesPreview?.Activate(); });
        menu.Items.Add("History", null, (_, _) => { _history?.Show(); _history?.Activate(); });
        menu.Items.Add("Settings…", null, (_, _) => { _settings?.Show(); _settings?.Activate(); });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit Glider", null, (_, _) => Shutdown());

        _trayIcon = new Forms.NotifyIcon
        {
            Text = "Glider",
            Icon = GliderVectorRenderer.CreateTrayIcon(CompanionVisualState.Idle),
            Visible = true,
            ContextMenuStrip = menu
        };
        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) TogglePopover();
        };
    }

    private void TogglePopover()
    {
        if (_popover is null) return;
        if (_popover.IsVisible)
        {
            _popover.Hide();
        }
        else
        {
            _popover.PositionAbovePill(_pill?.IsVisible == true ? _pill.GetCurrentBounds() : null, force: !_popover.UserMoved);
            _popover.Show();
            _popover.Activate();
            _popover.AskInput.Focus();
        }
    }

    private static string? ExtractFirstNote(JsonElement? notes)
    {
        if (notes is null || notes.Value.ValueKind != JsonValueKind.Array) return null;
        foreach (var item in notes.Value.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                var s = item.GetString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }
        }
        return null;
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        _trayIcon?.Dispose();
        if (_coordinator is not null) await _coordinator.DisposeAsync();
        _pill?.Close();
        _audio?.Dispose();
        _hooks?.Dispose();
        _executor?.Dispose();
        _uia?.Dispose();
        _capture?.Dispose();
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
