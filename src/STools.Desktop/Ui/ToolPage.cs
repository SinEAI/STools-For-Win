using STools.Ai;
using STools.Contracts;
using STools.Desktop.NativeUi;
using STools.Platform.Windows;

namespace STools.Desktop.Ui;

internal class ToolPage : IDisposable
{
    protected readonly AppHost Host;
    protected readonly MainWindow Window;
    protected readonly CancellationTokenSource Lifetime = new();
    protected CancellationToken LifetimeToken { get; }
    protected readonly List<Action> Cleanup = [];
    public UiStack Root { get; } = new() { Spacing = 0f, AutoCardGroups = false, EdgeInsetH = 24f };
    public bool IsActive { get; private set; }
    public string PageTitle { get; }
    public string PageOverview { get; }

    private readonly string? _key;
    protected readonly UiHeader Header;
    private readonly UiToggle? _enabled;
    private readonly UiBanner _errorBanner = new() { Visible = false, IsError = true };
    private readonly UiText _errorText = new("", 13f) { Error = true };
    private readonly List<Action> _stateControls = [];
    private bool _refreshing;
    private bool _disposed;

    public ToolPage(AppHost host, MainWindow window, string title, string? helpTip = null, string? key = null, bool showToggle = true, string? backLabel = null, Action? onBack = null)
    {
        Host = host;
        Window = window;
        LifetimeToken = Lifetime.Token;
        _key = key;
        PageTitle = title;
        PageOverview = helpTip ?? "";

        if (key != null && showToggle && host.Tools.TryGet(key) is { } state && state.Service.Category != ToolCategory.Management)
        {
            _enabled = new UiToggle(state.Enabled, on =>
            {
                if (_refreshing) return;
                host.Tools.SetEnabled(key, on);
                Refresh();
            });
        }

        Header = new UiHeader(title, helpTip, _enabled, backLabel, onBack);
        Root.Add(Header);
        _errorBanner.Body.Add(_errorText);
        Root.Add(_errorBanner);
        RefreshEnabled();
    }

    internal static ToolPage SettingsRecovery(AppHost host, MainWindow window, IToolService tool, Func<bool, bool> reload)
    {
        var page = new ToolPage(host, window, tool.DisplayName, backLabel: "工具", onBack: () => window.Navigate("Home"));
        string file = tool.Key + ".json";
        void Recover(bool reset)
        {
            if (!reload(reset))
            {
                window.ShowMessage(tool.DisplayName, $"仍无法{(reset ? "备份并重置" : "读取")} {file}，请检查文件和权限。");
                return;
            }
            host.Tools.Get(tool.Key).Error = null;
            window.RebindAfterSettingsRecovery();
            window.ShowMessage(tool.DisplayName, reset ? "已备份并重置设置，可以重新开启工具。" : "已恢复设置，可以重新开启工具。", true);
        }
        var retry = new UiButton("重试读取", () => Recover(false));
        var reset = page.Command("备份并重置", async () =>
        {
            if (await window.Confirm("备份并重置" + tool.DisplayName, $"将备份原 {file} 并恢复默认设置。是否继续？", isDanger: true))
                Recover(true);
        });
        page.Root.Add(new UiEmptyRow($"无法读取 {file}，工具已暂停。原文件保留。", new UiInline(retry, reset)));
        return page;
    }

    public virtual void SelectSubTab(int index) { }

    public virtual InspectorInfo GetDefaultInspector()
    {
        var metrics = new List<(string Label, string Value)>();
        if (_key != null && Host.Tools.TryGet(_key) is { } state && state.Service.Category != ToolCategory.Management)
        {
            metrics.Add(("状态", state.Error != null ? "需要处理" : state.Enabled ? "运行中" : "已关闭"));
            var shortcuts = Host.Actions.Commands
                .Where(a => a.ToolKey == _key && a.Shortcut != null)
                .Select(a => a.Shortcut!.Read())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Take(2)
                .ToArray();
            if (shortcuts.Length > 0)
                metrics.Add(("快捷键", FormatCompactShortcuts(shortcuts)));
        }
        return new InspectorInfo(
            PageTitle,
            string.IsNullOrWhiteSpace(PageOverview) ? "选择任意设置项，在此查看详细说明。" : PageOverview,
            Metrics: metrics.Count > 0 ? metrics.ToArray() : null);
    }

    internal static string FormatCompactShortcuts(string[] shortcuts)
    {
        if (shortcuts.Length == 0) return "";
        static string Compact(string chord) => chord
            .Replace("PageUp", "PgUp", StringComparison.OrdinalIgnoreCase)
            .Replace("PageDown", "PgDn", StringComparison.OrdinalIgnoreCase);

        if (shortcuts.Length == 1) return Compact(shortcuts[0]);
        string a = Compact(shortcuts[0]);
        string b = Compact(shortcuts[1]);
        int pa = a.LastIndexOf('+');
        int pb = b.LastIndexOf('+');
        if (pa > 0 && pb == pa && a.AsSpan(0, pa + 1).Equals(b.AsSpan(0, pb + 1), StringComparison.OrdinalIgnoreCase))
        {
            string tailA = a[(pa + 1)..];
            string tailB = b[(pb + 1)..];
            if (tailA.Equals("PgUp", StringComparison.OrdinalIgnoreCase) && tailB.Equals("PgDn", StringComparison.OrdinalIgnoreCase))
                return $"{a[..(pa + 1)]}PgUp/Dn";
            return $"{a}/{tailB}";
        }
        return $"{a} / {b}";
    }

    private static void SetTogglesQuiet(UiElement element, bool inactive)
    {
        switch (element)
        {
            case UiRow row:
                if (row.RightControl != null) SetTogglesQuiet(row.RightControl, inactive);
                break;
            case UiStack stack:
                foreach (var child in stack.Children) SetTogglesQuiet(child, inactive);
                break;
            case UiInline inline:
                foreach (var child in inline.Children) SetTogglesQuiet(child, inactive);
                break;
            case UiToggle toggle:
                toggle.Quiet = inactive;
                break;
        }
    }

    private void RefreshEnabled()
    {
        if (_key != null && Host.Tools.TryGet(_key) is { } state)
        {
            if (_enabled != null)
            {
                _refreshing = true;
                _enabled.IsOn = state.Enabled;
                _refreshing = false;
            }
            _errorText.Text = state.Error ?? "";
            _errorBanner.Visible = !string.IsNullOrEmpty(state.Error);
            if (_enabled != null)
                SetTogglesQuiet(Root, !state.Enabled);
        }
        foreach (var u in _stateControls) u();
    }

    public virtual void Refresh() { RefreshEnabled(); Window.Repaint(); }
    public virtual void Activate() { IsActive = true; Refresh(); }
    public virtual void Deactivate() => IsActive = false;
    public virtual void OnFilesDropped(string[] files) { }

    protected UiRow Row(string title, string helpTip, UiElement? control, bool showSubtext = true, float minHeight = 56f, string? cue = null, string? detail = null)
    {
        var r = new UiRow(title, helpTip, control, showSubtext, minHeight) { Cue = cue, DetailText = detail };
        Root.Add(r);
        return r;
    }

    protected UiButton Command(string title, Func<Task> action, string? glyph = null, ButtonStyle style = ButtonStyle.Default) =>
        UiButton.Async(title, action, e => Window.ShowMessage("操作未完成", e.Message), glyph, style);

    // Read back the effective value even if the service rejected or rolled back the change.
    protected UiToggle BoundToggle(Func<bool> read, Action<bool> update)
    {
        UiToggle? toggle = null;
        toggle = new UiToggle(read(), value =>
        {
            Save(() => update(value));
            toggle!.IsOn = read();
        });
        return toggle;
    }

    protected UiNumber BoundNumber(Func<int> read, int min, int max, int step, Action<int> update)
    {
        UiNumber? number = null;
        number = new UiNumber(read(), min, max, step, value =>
        {
            Save(() => update((int)value));
            number!.Value = read();
        });
        return number;
    }

    protected void AddShortcutLink()
    {
        var shortcuts = Host.Actions.Commands.Where(a => a.ToolKey == _key && a.Shortcut != null).ToArray();
        if (shortcuts.Length == 0) return;
        _stateControls.Add(() =>
        {
            var chords = shortcuts.Select(a => a.Shortcut!.Read()).Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
            Header.SetShortcutAction(FormatCompactShortcuts(chords), () => Window.Navigate("Shortcuts"));
        });
        RefreshEnabled();
    }

    protected UiRow AiServiceRow(string title, string helpTip, AiUse use) =>
        AiSlotRow(title, helpTip, AiSlot.FromUse(use));

    protected UiRow AiSlotRow(string title, string helpTip, AiSlot slot)
    {
        Host.AiServices.RegisterSlot(slot);
        var selections = new List<Guid?>();
        bool refreshing = false;
        UiChoice select = null!;
        select = new UiChoice([], 0, idx =>
        {
            if (refreshing || idx < 0 || idx >= selections.Count) return;
            var chosen = selections[idx];
            Save(() =>
            {
                try { Host.AiServices.SelectSlot(slot, chosen); }
                finally { Update(); }
            });
        }, width: 208f)
        {
            FooterLabel = "管理 AI 连接…",
            FooterAction = Host.OpenAiSettings
        };

        void Update()
        {
            refreshing = true;
            try
            {
                var catalog = Host.AiServices;
                var profiles = catalog.Profiles.Where(x => x.ModelForCapability(slot.Capability).Length != 0).ToArray();
                var active = catalog.SelectionForSlot(slot.Id);
                string autoLabel = catalog.OfflineMode ? "已暂停（离线）"
                    : profiles.Length switch { 0 => "未配置连接", 1 => $"自动 · {profiles[0].Name}", _ => "自动 · 请指定连接" };
                var labels = new List<string> { autoLabel, "停用" };
                selections.Clear();
                selections.Add(null);
                selections.Add(Guid.Empty);
                foreach (var p in profiles)
                {
                    selections.Add(p.Id);
                    labels.Add($"{p.Name} · {p.ModelForCapability(slot.Capability)}");
                }
                if (active is { } id && !selections.Contains(id))
                {
                    selections.Add(id);
                    labels.Add("原连接已移除");
                }
                select.SetItems(labels, selections.IndexOf(active));
            }
            finally { refreshing = false; }
        }

        Action onAiChanged = () => Host.Dispatcher.BeginInvoke(() => { Update(); Window.Repaint(); });
        Host.AiServices.Changed += onAiChanged;
        Cleanup.Add(() => Host.AiServices.Changed -= onAiChanged);
        Update();
        return new UiRow(title, helpTip, select) { InspectorAction = ("管理 AI 连接", Host.OpenAiSettings) };
    }

    protected UiRow ShortcutRow(string actionId, string title, string shortcut, Action<string> save, string helpTip = "")
    {
        bool suspended = false;
        UiShortcutBox field = null!;
        void ResumeIfSuspended()
        {
            if (!suspended) return;
            suspended = false;
            Host.Hotkeys.Resume();
        }
        field = new UiShortcutBox(
            shortcut,
            candidate =>
            {
                candidate = candidate.Trim();
                if (candidate == shortcut) return;
                bool ok = false;
                Save(() =>
                {
                    var chord = HotkeyRegistry.ValidateAcrossAll(actionId, candidate, Host.Actions.AllConfiguredShortcuts());
                    string norm = chord.ToString();
                    save(norm);
                    shortcut = norm;
                    field.Text = norm;
                    ok = true;
                    Window.ShowMessage(title, $"已更新为 {norm}。", true);
                });
                if (!ok) field.Text = shortcut;
            },
            onFocus: () => { if (!suspended) { suspended = true; Host.Hotkeys.Suspend(); } },
            onBlur: ResumeIfSuspended,
            getCommitted: () => shortcut);
        Cleanup.Add(ResumeIfSuspended);
        return new UiRow(title, helpTip, field);
    }

    protected void Save(Action action) => Window.Safe(action);

    public virtual void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Lifetime.Cancel();
        foreach (var a in Cleanup) a();
        Lifetime.Dispose();
    }
}
