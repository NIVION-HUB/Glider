using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Glider.Core;
using Glider.Windows;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace Glider.App;

public partial class SettingsWindow : Window
{
    private enum ShortcutCaptureTarget { None, PushToTalk, HandsFree }

    private bool _suppressApply;
    private IAudioCaptureService? _audioService;
    private string _pttRaw = "Ctrl+Space";
    private string _handsFreeRaw = "DoubleTap:RightAlt";
    private ShortcutCaptureTarget _capturing = ShortcutCaptureTarget.None;
    private Key? _pendingSoloModifier;

    public event Action<bool, bool, bool>? GeneralPreferencesChanged;
    public event Action<bool>? PillVisibilityPreferenceChanged;
    public event Action? SessionConfigApplyRequested;
    public event Action? OpenStatesRequested;
    public event Action<IReadOnlyList<string>>? MicrophonePriorityChanged;
    public event Action<string, string>? ShortcutsChanged;

    public SettingsWindow(IAudioCaptureService? audioService = null)
    {
        InitializeComponent();
        _audioService = audioService;
        PreviewKeyDown += OnSettingsPreviewKeyDown;
        PreviewKeyUp += OnSettingsPreviewKeyUp;

        foreach (var spec in new[]
        {
            "gemini:gemini-3.1-flash-lite",
            "openai:gpt-6-luna",
            "anthropic:claude-haiku-5-5",
            "openrouter:anthropic/claude-haiku-5.5",
            "deepseek:deepseek-flash",
            "ollama:qwen3-vl:4b-instruct",
            "fake:demo"
        })
        {
            ProviderCombo.Items.Add(spec);
        }
        ProviderCombo.SelectedIndex = 0;

        foreach (var stt in new[]
        {
            "gemini:gemini-3.1-flash-lite",
            "openai:gpt-4o-mini-transcribe",
            "groq:whisper-large-v3-turbo",
            "whisper-local",
            "off"
        })
        {
            SttCombo.Items.Add(stt);
        }
        SttCombo.SelectedIndex = 0;
        RefreshTargetWindows();
        LoadPreferences(new GliderPreferences());
    }

    public void LoadPreferences(GliderPreferences prefs, IAudioCaptureService? audioService = null)
    {
        if (audioService is not null) _audioService = audioService;
        _suppressApply = true;
        try
        {
            ShowPillChk.IsChecked = prefs.ShowFloatingPill;
            _pttRaw = string.IsNullOrWhiteSpace(prefs.PushToTalkShortcut) ? "Ctrl+Space" : prefs.PushToTalkShortcut;
            _handsFreeRaw = string.IsNullOrWhiteSpace(prefs.HandsFreeShortcut) ? "DoubleTap:RightAlt" : prefs.HandsFreeShortcut;
            UpdateShortcutButtons();
            RefreshMicrophoneList(prefs.MicrophonePriority);
        }
        finally
        {
            _suppressApply = false;
        }
    }

    public void RefreshMicrophoneList(IReadOnlyList<string>? existingPriority = null)
    {
        var currentOrder = existingPriority ?? GetMicrophonePriority();
        var detected = (_audioService?.GetInputDevices() ?? []).Select(d => d.Name).ToList();

        var ordered = new List<string>();
        foreach (var entry in currentOrder)
        {
            if (string.Equals(entry, PreferencesService.AutoDetectEntry, StringComparison.OrdinalIgnoreCase) ||
                detected.Any(d => string.Equals(d, entry, StringComparison.OrdinalIgnoreCase)))
            {
                if (!ordered.Contains(entry, StringComparer.OrdinalIgnoreCase)) ordered.Add(entry);
            }
        }
        foreach (var dev in detected)
        {
            if (!ordered.Contains(dev, StringComparer.OrdinalIgnoreCase)) ordered.Add(dev);
        }
        if (!ordered.Contains(PreferencesService.AutoDetectEntry, StringComparer.OrdinalIgnoreCase))
        {
            ordered.Add(PreferencesService.AutoDetectEntry);
        }

        var prevSel = MicPriorityList.SelectedItem as string;
        MicPriorityList.Items.Clear();
        foreach (var item in ordered)
        {
            MicPriorityList.Items.Add(item);
        }
        if (prevSel is not null && MicPriorityList.Items.Contains(prevSel))
        {
            MicPriorityList.SelectedItem = prevSel;
        }
        else if (MicPriorityList.Items.Count > 0)
        {
            MicPriorityList.SelectedIndex = 0;
        }

        MicStatusText.Text = detected.Count == 0
            ? "No active microphones detected right now."
            : $"{detected.Count} microphone(s) detected · Top choice: {ordered[0]}";
    }

    public IReadOnlyList<string> GetMicrophonePriority() =>
        MicPriorityList.Items.Cast<string>().ToList();

    public string SelectedProvider => ProviderCombo.SelectedItem as string ?? "gemini:gemini-3.1-flash-lite";
    public string SelectedStt => SttCombo.SelectedItem as string ?? "gemini:gemini-3.1-flash-lite";
    public CaptureScope SelectedScope => ScopePrivateRadio.IsChecked == true ? CaptureScope.PrivateApp : CaptureScope.FullScreen;
    public string? TargetExecutable => string.IsNullOrWhiteSpace(TargetAppCombo.Text) ? null : TargetAppCombo.Text.Trim();
    public bool ConfirmationsEnabled => ConfirmChk.IsChecked == true;
    public bool DriveConsentAllowed => DriveConsentChk.IsChecked == true;

    public void SetDriveConsent(bool allowed)
    {
        _suppressApply = true;
        try { DriveConsentChk.IsChecked = allowed; }
        finally { _suppressApply = false; }
    }

    public void SelectStt(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return;
        _suppressApply = true;
        try
        {
            if (!SttCombo.Items.Contains(spec)) SttCombo.Items.Add(spec);
            SttCombo.SelectedItem = spec;
        }
        finally { _suppressApply = false; }
    }

    public void SelectProvider(string? spec)
    {
        if (string.IsNullOrWhiteSpace(spec)) return;
        _suppressApply = true;
        try
        {
            if (!ProviderCombo.Items.Contains(spec)) ProviderCombo.Items.Add(spec);
            ProviderCombo.SelectedItem = spec;
        }
        finally { _suppressApply = false; }
    }

    private void RefreshTargetWindows()
    {
        TargetAppCombo.Items.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var win in ProcessWindowEnumerator.EnumerateVisibleWindows())
        {
            var path = ProcessWindowEnumerator.GetProcessImageName(win.Pid);
            if (string.IsNullOrEmpty(path)) continue;
            var exe = Path.GetFileName(path);
            if (!ProcessWindowEnumerator.IsAmbiguousTargetName(exe) && seen.Add(exe))
            {
                TargetAppCombo.Items.Add(exe);
            }
        }
        if (TargetAppCombo.Items.Count > 0 && string.IsNullOrWhiteSpace(TargetAppCombo.Text))
        {
            TargetAppCombo.SelectedIndex = 0;
        }
    }

    private void OnSidebarChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        var panes = new[]
        {
            PaneGeneral, PanePrivacy, PaneModels, PaneMicrophone,
            PaneKeys, PaneSafety, PaneShortcuts, PaneAbout
        };
        for (var i = 0; i < panes.Length; i++)
        {
            panes[i].Visibility = Sidebar.SelectedIndex == i ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnGeneralChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        GeneralPreferencesChanged?.Invoke(
            ShowCompanionChk.IsChecked == true,
            FollowCursorChk.IsChecked == true,
            ReducedMotionChk.IsChecked == true);
    }

    private void OnPillPrefChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressApply) return;
        PillVisibilityPreferenceChanged?.Invoke(ShowPillChk.IsChecked == true);
    }

    private void OnMicMoveUp(object sender, RoutedEventArgs e)
    {
        var idx = MicPriorityList.SelectedIndex;
        if (idx <= 0) return;
        MoveMicIndex(idx, idx - 1);
    }

    private void OnMicMoveDown(object sender, RoutedEventArgs e)
    {
        var idx = MicPriorityList.SelectedIndex;
        if (idx < 0 || idx + 1 >= MicPriorityList.Items.Count) return;
        MoveMicIndex(idx, idx + 1);
    }

    private void OnMicSetTop(object sender, RoutedEventArgs e)
    {
        var idx = MicPriorityList.SelectedIndex;
        if (idx <= 0) return;
        MoveMicIndex(idx, 0);
    }

    private void MoveMicIndex(int fromIdx, int toIdx)
    {
        var item = MicPriorityList.Items[fromIdx];
        MicPriorityList.Items.RemoveAt(fromIdx);
        MicPriorityList.Items.Insert(toIdx, item);
        MicPriorityList.SelectedIndex = toIdx;
        var list = GetMicrophonePriority();
        MicStatusText.Text = $"Priority saved · Top choice: {list.FirstOrDefault() ?? PreferencesService.AutoDetectEntry}";
        MicrophonePriorityChanged?.Invoke(list);
    }

    private void OnRefreshMics(object sender, RoutedEventArgs e) => RefreshMicrophoneList();

    private void OnStartPttCapture(object sender, RoutedEventArgs e)
    {
        _capturing = ShortcutCaptureTarget.PushToTalk;
        _pendingSoloModifier = null;
        PttCaptureButton.Content = "Press key or chord…";
        HandsFreeCaptureButton.Content = $"{PreferencesService.ParseShortcut(_handsFreeRaw, "DoubleTap:RightAlt").DisplayText}  ✎";
        ShortcutStatusText.Text = "Press a chord (e.g. Ctrl+Space) or tap Right Alt, Esc to cancel";
        Focus();
    }

    private void OnStartHandsFreeCapture(object sender, RoutedEventArgs e)
    {
        _capturing = ShortcutCaptureTarget.HandsFree;
        _pendingSoloModifier = null;
        HandsFreeCaptureButton.Content = "Press key or chord…";
        PttCaptureButton.Content = $"{PreferencesService.ParseShortcut(_pttRaw).DisplayText}  ✎";
        ShortcutStatusText.Text = "Press a hotkey (e.g. Alt+Space or Right Alt), Esc to cancel";
        Focus();
    }

    private void OnSetHandsFreeDoubleAlt(object sender, RoutedEventArgs e)
    {
        _capturing = ShortcutCaptureTarget.None;
        _handsFreeRaw = "DoubleTap:RightAlt";
        ApplyShortcutsFromUi("Saved Hands-free: Double-tap RightAlt");
    }

    private void OnResetShortcuts(object sender, RoutedEventArgs e)
    {
        _capturing = ShortcutCaptureTarget.None;
        _pttRaw = "Ctrl+Space";
        _handsFreeRaw = "DoubleTap:RightAlt";
        ApplyShortcutsFromUi("Reset to defaults");
    }

    private void OnSettingsPreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (_capturing == ShortcutCaptureTarget.None) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            _capturing = ShortcutCaptureTarget.None;
            _pendingSoloModifier = null;
            UpdateShortcutButtons();
            ShortcutStatusText.Text = "Cancelled";
            return;
        }

        if (IsModifierKey(key))
        {
            _pendingSoloModifier = key;
            return;
        }

        _pendingSoloModifier = null;
        var chord = BuildChordString(Keyboard.Modifiers, key);
        if (chord is null)
        {
            ShortcutStatusText.Text = "Unsupported key — try Ctrl+Space, Right Alt, or F1–F12";
            return;
        }
        CommitCapturedShortcut(chord);
    }

    private void OnSettingsPreviewKeyUp(object sender, WpfKeyEventArgs e)
    {
        if (_capturing == ShortcutCaptureTarget.None || _pendingSoloModifier is null) return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key != _pendingSoloModifier.Value) return;
        e.Handled = true;

        var soloName = key switch
        {
            Key.RightAlt => "RightAlt",
            Key.LeftAlt => "LeftAlt",
            Key.RightCtrl => "RightCtrl",
            Key.LeftCtrl => "LeftCtrl",
            Key.RightShift => "RightShift",
            Key.LeftShift => "LeftShift",
            _ => null
        };
        _pendingSoloModifier = null;
        if (soloName is not null)
        {
            CommitCapturedShortcut(soloName);
        }
    }

    private void CommitCapturedShortcut(string rawChord)
    {
        if (!PreferencesService.TryParseShortcut(rawChord, out _))
        {
            ShortcutStatusText.Text = "Unsupported shortcut";
            _capturing = ShortcutCaptureTarget.None;
            UpdateShortcutButtons();
            return;
        }

        if (_capturing == ShortcutCaptureTarget.PushToTalk) _pttRaw = rawChord;
        else if (_capturing == ShortcutCaptureTarget.HandsFree) _handsFreeRaw = rawChord;
        _capturing = ShortcutCaptureTarget.None;
        ApplyShortcutsFromUi("Shortcut saved");
    }

    private void ApplyShortcutsFromUi(string statusNote)
    {
        UpdateShortcutButtons();
        ShortcutStatusText.Text = statusNote;
        ShortcutsChanged?.Invoke(_pttRaw, _handsFreeRaw);
    }

    private void UpdateShortcutButtons()
    {
        PttCaptureButton.Content = $"{PreferencesService.ParseShortcut(_pttRaw).DisplayText}  ✎";
        HandsFreeCaptureButton.Content = $"{PreferencesService.ParseShortcut(_handsFreeRaw, "DoubleTap:RightAlt").DisplayText}  ✎";
    }

    private static bool IsModifierKey(Key k) =>
        k is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    private static string? BuildChordString(ModifierKeys mods, Key key)
    {
        var keyToken = key switch
        {
            Key.Space => "Space",
            Key.Return => "Enter",
            Key.Tab => "Tab",
            >= Key.F1 and <= Key.F12 => key.ToString(),
            >= Key.A and <= Key.Z => key.ToString(),
            >= Key.D0 and <= Key.D9 => ((char)('0' + (key - Key.D0))).ToString(),
            _ => null
        };
        if (keyToken is null) return null;

        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(keyToken);
        return string.Join("+", parts);
    }

    private void OnRefreshWindows(object sender, RoutedEventArgs e) => RefreshTargetWindows();

    private void OnApplySessionClick(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressApply) return;
        SessionConfigApplyRequested?.Invoke();
    }

    private void OnSaveSecret(object sender, RoutedEventArgs e)
    {
        var envName = (KeyNameCombo.SelectedItem as ComboBoxItem)?.Content as string ?? "GEMINI_API_KEY";
        var secret = SecretInput.Password;
        if (string.IsNullOrWhiteSpace(secret))
        {
            KeyStatusText.Text = "Enter a non-empty key first.";
            return;
        }

        var ok = CredentialStore.WriteSecret(envName, secret);
        SecretInput.Clear();
        KeyStatusText.Text = ok ? $"Saved {envName} to Windows Credential Manager." : $"Failed saving {envName}.";
    }

    private void OnOpenStates(object sender, RoutedEventArgs e) => OpenStatesRequested?.Invoke();

    protected override void OnClosing(CancelEventArgs e)
    {
        e.Cancel = true;
        Hide();
    }
}
