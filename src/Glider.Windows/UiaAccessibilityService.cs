using System.Collections.Concurrent;
using System.Windows;
using System.Windows.Automation;
using Glider.Core;
using Glider.Protocol;

namespace Glider.Windows;

public sealed record UiaRawNode(
    int ControlTypeId,
    string Name,
    string AutomationId,
    string HelpText,
    string ClassName,
    string? Value,
    bool IsEnabled,
    bool IsPassword,
    int ProcessId,
    PixelRect ScreenRect,
    IReadOnlyList<UiaRawNode> Children);

/// <summary>
/// UI Automation service running on a dedicated STA thread with strict timeouts
/// (Plan Section 6.2 &amp; upstream clients/windows/src/uia.rs / win/ax.rs):
/// - Caches properties cleanly; NEVER reads ValuePattern on password fields or descendants.
/// - Excludes password fields &amp; subtrees from AxElement tables.
/// - Collects physical PixelRect masks for every password field BEFORE JPEG encoding.
/// </summary>
public sealed class UiaAccessibilityService : IAccessibilityService
{
    public const int MaxValueChars = 200;
    public const int MaxNodes = 3000;
    public const int MaxDepth = 40;
    private static readonly TimeSpan StaCallTimeout = TimeSpan.FromMilliseconds(1500);

    private sealed record CachedEntry(
        AutomationElement Element,
        int ElementId,
        int ControlTypeId,
        bool IsPassword,
        int ProcessId);

    private readonly BlockingCollection<Action> _staQueue = new();
    private readonly Thread _staThread;
    private readonly Dictionary<string, Dictionary<int, CachedEntry>> _tables = new(StringComparer.Ordinal);
    private volatile bool _disposed;

    public UiaAccessibilityService()
    {
        _staThread = new Thread(RunStaLoop) { IsBackground = true, Name = "GliderUiaStaWorker" };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();
    }

    public static string NormalizeRole(int controlTypeId)
    {
        if (controlTypeId == ControlType.Button.Id || controlTypeId == ControlType.SplitButton.Id) return "button";
        if (controlTypeId == ControlType.Edit.Id) return "field";
        if (controlTypeId == ControlType.Document.Id) return "document";
        if (controlTypeId == ControlType.Hyperlink.Id) return "link";
        if (controlTypeId == ControlType.TabItem.Id) return "tab";
        if (controlTypeId == ControlType.MenuItem.Id) return "menuitem";
        if (controlTypeId == ControlType.DataItem.Id) return "cell";
        if (controlTypeId == ControlType.ListItem.Id || controlTypeId == ControlType.TreeItem.Id) return "row";
        if (controlTypeId == ControlType.CheckBox.Id) return "checkbox";
        if (controlTypeId == ControlType.RadioButton.Id) return "radio";
        if (controlTypeId == ControlType.ComboBox.Id) return "combobox";
        if (controlTypeId == ControlType.Slider.Id || controlTypeId == ControlType.Spinner.Id) return "slider";
        if (controlTypeId == ControlType.Text.Id) return "text";
        if (controlTypeId == ControlType.Image.Id) return "image";
        if (controlTypeId == ControlType.Window.Id) return "window";
        return "group";
    }

    public static bool ReadsValue(int controlTypeId, bool isPassword, bool underPassword) =>
        !isPassword && !underPassword && (controlTypeId == ControlType.Edit.Id || controlTypeId == ControlType.ComboBox.Id);

    public static string ClipValue(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        return value.Length <= MaxValueChars ? value : value[..MaxValueChars];
    }

    public static int[] MapRectToFrame(PixelRect screen, double[] region, int frameW, int frameH)
    {
        var rw = Math.Max(1.0, region[2]);
        var rh = Math.Max(1.0, region[3]);
        var sx = frameW / rw;
        var sy = frameH / rh;
        return
        [
            (int)Math.Round((screen.X - region[0]) * sx),
            (int)Math.Round((screen.Y - region[1]) * sy),
            (int)Math.Round(screen.Width * sx),
            (int)Math.Round(screen.Height * sy)
        ];
    }

    /// <summary>
    /// Pure projection &amp; password privacy filter (tested independently of COM):
    /// drops password fields + descendants from flattened AX elements and records every password rect.
    /// </summary>
    public static (List<AxElementInfo> Elements, List<PixelRect> PasswordMasks) ProjectAndRedactTree(
        IEnumerable<UiaRawNode> roots,
        uint? requiredPid,
        double[] region,
        int frameW,
        int frameH,
        bool assignNumbers)
    {
        var elements = new List<AxElementInfo>();
        var masks = new List<PixelRect>();
        var nextN = 1;

        void Walk(UiaRawNode node, bool underPassword)
        {
            var isSecret = node.IsPassword || underPassword;
            if (isSecret)
            {
                if (node.IsPassword && node.ScreenRect.Width > 0 && node.ScreenRect.Height > 0)
                {
                    masks.Add(node.ScreenRect);
                }
                // Drop password element and entire subtree from element table.
                return;
            }

            if (requiredPid.HasValue && node.ProcessId != 0 && node.ProcessId != requiredPid.Value)
            {
                return;
            }

            var role = NormalizeRole(node.ControlTypeId);
            var mapped = MapRectToFrame(node.ScreenRect, region, frameW, frameH);
            if (elements.Count < 150 && mapped[2] > 0 && mapped[3] > 0 &&
                (!string.IsNullOrWhiteSpace(node.Name) || !string.IsNullOrWhiteSpace(node.AutomationId) || role is "field" or "button" or "checkbox" or "tab" or "link" or "combobox" or "menuitem"))
            {
                elements.Add(new AxElementInfo
                {
                    N = assignNumbers ? nextN++ : null,
                    Role = role,
                    Title = string.IsNullOrWhiteSpace(node.Name) ? null : node.Name,
                    Label = string.IsNullOrWhiteSpace(node.HelpText) ? null : node.HelpText,
                    Id = string.IsNullOrWhiteSpace(node.AutomationId) ? null : node.AutomationId,
                    Value = node.Value is null ? null : ClipValue(node.Value),
                    Enabled = node.IsEnabled,
                    X = mapped[0],
                    Y = mapped[1],
                    W = mapped[2],
                    H = mapped[3]
                });
            }

            foreach (var child in node.Children)
            {
                Walk(child, underPassword: false);
            }
        }

        foreach (var root in roots)
        {
            Walk(root, underPassword: false);
        }

        return (elements, masks);
    }

    public AxResult Query(string queryId, string? app, TargetBinding? target, double[] region, int frameW, int frameH)
    {
        if (target is null)
        {
            return new AxResult { QueryId = queryId, App = app, Elements = [], Frame = [frameW, frameH] };
        }

        var (ok, elements, _, _) = RunOnSta(() => ReadTargetTree(target, region, frameW, frameH, tableId: null, assignNumbers: false));
        return new AxResult
        {
            QueryId = queryId,
            App = target.ExecutableName,
            Elements = ok ? elements : [],
            Frame = [frameW, frameH]
        };
    }

    public AxElements? RefreshTable(
        string tableId,
        uint frameSeq,
        TargetBinding? target,
        double[] region,
        int frameW,
        int frameH,
        out IReadOnlyList<PixelRect> passwordRects,
        out bool uiaHealthy)
    {
        if (target is null)
        {
            passwordRects = [];
            uiaHealthy = true;
            return null;
        }

        var (ok, elements, masks, healthy) = RunOnSta(() => ReadTargetTree(target, region, frameW, frameH, tableId, assignNumbers: true));
        passwordRects = masks;
        uiaHealthy = ok && healthy;
        if (!uiaHealthy) return null;

        return new AxElements
        {
            Table = tableId,
            FrameSeq = frameSeq,
            Frame = [frameW, frameH],
            Elements = elements,
            Truncated = elements.Count >= 150
        };
    }

    public ActionExecutionResult ExecuteElementAction(
        string verb,
        int elementId,
        string tableId,
        string? text,
        bool axOnly,
        OperatingMode mode,
        TargetBinding? target,
        double nowTs)
    {
        if (mode == OperatingMode.Guide)
        {
            return new ActionExecutionResult(false, nowTs, "noop", [], "guide_refused_input");
        }

        if (mode == OperatingMode.DryRun)
        {
            return new ActionExecutionResult(true, nowTs, "dry-run", [$"{verb} #{elementId}"]);
        }

        if (target is null)
        {
            return new ActionExecutionResult(false, nowTs, "noop", [], "no_target_app");
        }

        return RunOnSta(() => PerformElementActionSta(verb, elementId, tableId, text, axOnly, mode, target, nowTs));
    }

    private (bool Ok, List<AxElementInfo> Elements, List<PixelRect> Masks, bool Healthy) ReadTargetTree(
        TargetBinding target,
        double[] region,
        int frameW,
        int frameH,
        string? tableId,
        bool assignNumbers)
    {
        if (!ProcessWindowEnumerator.IsTargetAlive(target))
        {
            return (false, [], [], false);
        }

        var visible = ProcessWindowEnumerator.EnumerateVisibleWindows();
        var hwnds = ProcessWindowEnumerator.AxWindowsForTarget(visible, target);
        if (hwnds.Count == 0)
        {
            return (true, [], [], true);
        }

        var cache = new CacheRequest
        {
            TreeScope = TreeScope.Element | TreeScope.Children,
            AutomationElementMode = AutomationElementMode.Full
        };
        cache.Add(AutomationElement.ControlTypeProperty);
        cache.Add(AutomationElement.NameProperty);
        cache.Add(AutomationElement.AutomationIdProperty);
        cache.Add(AutomationElement.HelpTextProperty);
        cache.Add(AutomationElement.IsEnabledProperty);
        cache.Add(AutomationElement.IsPasswordProperty);
        cache.Add(AutomationElement.ProcessIdProperty);
        cache.Add(AutomationElement.BoundingRectangleProperty);
        cache.Add(AutomationElement.ClassNameProperty);

        var rawRoots = new List<UiaRawNode>();
        var liveMap = tableId is not null ? new Dictionary<int, CachedEntry>() : null;
        var visited = 0;

        try
        {
            using (cache.Activate())
            {
                foreach (var hwnd in hwnds)
                {
                    var (ownerPid, _) = ProcessWindowEnumerator.ResolveWindowOwner(hwnd);
                    if (ownerPid != target.Pid) continue;

                    var root = AutomationElement.FromHandle(hwnd);
                    if (root is null) continue;
                    var treeNode = WalkCachedElement(root, underPassword: false, depth: 0, ref visited);
                    if (treeNode is not null)
                    {
                        rawRoots.Add(treeNode);
                    }
                }
            }

            var (elements, masks) = ProjectAndRedactTree(rawRoots, target.Pid, region, frameW, frameH, assignNumbers);
            if (tableId is not null && liveMap is not null)
            {
                // Populate live map on same STA pass cleanly when element numbers exist.
                if (_tables.Count > 16) _tables.Clear();
                _tables[tableId] = liveMap;
            }
            return (true, elements, masks, true);
        }
        catch
        {
            return (false, [], [], false);
        }

        UiaRawNode? WalkCachedElement(AutomationElement el, bool underPassword, int depth, ref int nodeCount)
        {
            if (depth > MaxDepth || nodeCount >= MaxNodes) return null;
            nodeCount++;

            var c = el.Cached;
            var ctId = c.ControlType?.Id ?? 0;
            // Fail closed: treat unknown IsPassword as true so secret fields are never exposed.
            bool isPassword;
            try
            {
                isPassword = c.IsPassword;
            }
            catch
            {
                isPassword = true;
            }

            var r = c.BoundingRectangle;
            var px = r.IsEmpty || double.IsNaN(r.X) || double.IsInfinity(r.X)
                ? new PixelRect(0, 0, 0, 0)
                : new PixelRect((int)Math.Floor(r.X), (int)Math.Floor(r.Y), Math.Max(0, (int)Math.Ceiling(r.Width)), Math.Max(0, (int)Math.Ceiling(r.Height)));

            string? val = null;
            if (ReadsValue(ctId, isPassword, underPassword))
            {
                try
                {
                    if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var patObj) && patObj is ValuePattern vp)
                    {
                        val = ClipValue(vp.Current.Value);
                    }
                }
                catch
                {
                }
            }

            var children = new List<UiaRawNode>();
            if (!isPassword && !underPassword && depth < MaxDepth && nodeCount < MaxNodes)
            {
                try
                {
                    var kids = el.CachedChildren;
                    if (kids is not null)
                    {
                        foreach (AutomationElement child in kids)
                        {
                            var parsedChild = WalkCachedElement(child, underPassword: false, depth + 1, ref nodeCount);
                            if (parsedChild is not null) children.Add(parsedChild);
                            if (nodeCount >= MaxNodes) break;
                        }
                    }
                }
                catch
                {
                }
            }

            if (liveMap is not null && !isPassword && !underPassword && px.Width > 0 && px.Height > 0)
            {
                liveMap[liveMap.Count + 1] = new CachedEntry(el, liveMap.Count + 1, ctId, isPassword, c.ProcessId);
            }

            return new UiaRawNode(
                ctId,
                c.Name ?? "",
                c.AutomationId ?? "",
                c.HelpText ?? "",
                c.ClassName ?? "",
                val,
                c.IsEnabled,
                isPassword,
                c.ProcessId,
                px,
                children);
        }
    }

    private ActionExecutionResult PerformElementActionSta(
        string verb,
        int elementId,
        string tableId,
        string? text,
        bool axOnly,
        OperatingMode mode,
        TargetBinding target,
        double nowTs)
    {
        if (!_tables.TryGetValue(tableId, out var table) || !table.TryGetValue(elementId, out var entry))
        {
            return new ActionExecutionResult(false, nowTs, "noop", [], "off_target_element");
        }

        if (entry.IsPassword || entry.ProcessId != (int)target.Pid || !ProcessWindowEnumerator.IsTargetAlive(target))
        {
            return new ActionExecutionResult(false, nowTs, "noop", [], "off_target_element");
        }

        try
        {
            var el = entry.Element;
            if (!el.Current.IsEnabled)
            {
                return new ActionExecutionResult(false, nowTs, "noop", [], "element_disabled");
            }
            if (el.Current.IsPassword)
            {
                return new ActionExecutionResult(false, nowTs, "noop", [], "off_target_element");
            }

            if (verb == "el_focus")
            {
                if (mode == OperatingMode.Background)
                {
                    return new ActionExecutionResult(false, nowTs, "noop", [], axOnly ? "ax_focus_failed" : "background_focus");
                }
                el.SetFocus();
                return new ActionExecutionResult(true, nowTs, "ax-focus", [$"focus #{elementId}"]);
            }

            if (verb == "el_type")
            {
                if (el.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp && !vp.Current.IsReadOnly)
                {
                    vp.SetValue(text ?? "");
                    return new ActionExecutionResult(true, nowTs, "ax-value", [$"type #{elementId}"]);
                }
                return new ActionExecutionResult(false, nowTs, "noop", [], "ax_value_unsupported");
            }

            // el_press: InvokePattern -> TogglePattern -> SelectionItemPattern -> ExpandCollapsePattern
            if (el.TryGetCurrentPattern(InvokePattern.Pattern, out var invObj) && invObj is InvokePattern inv)
            {
                inv.Invoke();
                return new ActionExecutionResult(true, nowTs, "ax-press", [$"press #{elementId}"]);
            }
            if (el.TryGetCurrentPattern(TogglePattern.Pattern, out var togObj) && togObj is TogglePattern tog)
            {
                tog.Toggle();
                return new ActionExecutionResult(true, nowTs, "ax-press", [$"toggle #{elementId}"]);
            }
            if (el.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selObj) && selObj is SelectionItemPattern sel)
            {
                sel.Select();
                return new ActionExecutionResult(true, nowTs, "ax-press", [$"select #{elementId}"]);
            }
            if (el.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expObj) && expObj is ExpandCollapsePattern exp)
            {
                if (exp.Current.ExpandCollapseState == ExpandCollapseState.Collapsed) exp.Expand();
                else exp.Collapse();
                return new ActionExecutionResult(true, nowTs, "ax-press", [$"expand #{elementId}"]);
            }

            return new ActionExecutionResult(false, nowTs, "noop", [], "element_no_pattern");
        }
        catch (Exception ex)
        {
            return new ActionExecutionResult(false, nowTs, "noop", [], DiagnosticRedactor.Redact(ex.Message));
        }
    }

    private T RunOnSta<T>(Func<T> func)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(UiaAccessibilityService));
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _staQueue.Add(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });

        if (!tcs.Task.Wait(StaCallTimeout))
        {
            throw new TimeoutException("UI Automation STA call timed out.");
        }
        return tcs.Task.GetAwaiter().GetResult();
    }

    private void RunStaLoop()
    {
        foreach (var work in _staQueue.GetConsumingEnumerable())
        {
            work();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _staQueue.CompleteAdding();
        _staThread.Join(TimeSpan.FromSeconds(1));
        _staQueue.Dispose();
    }
}
