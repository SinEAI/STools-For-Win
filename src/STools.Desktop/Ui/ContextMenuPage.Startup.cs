using System.ComponentModel;
using STools.Desktop.NativeUi;
using STools.Features.ContextMenu;

namespace STools.Desktop.Ui;

internal sealed partial class ContextMenuPage
{
    private enum StartupFilterGroup { All, Registry, Folder, ScheduledTask, Service }

    private readonly UiTextBox _startupFilter = new("", "筛选启动项、计划任务或第三方服务", leadingIcon: SinE.Icons.SineIconId.Search);
    private readonly UiText _startupCount = new("", 12.5f, muted: true) { Wrap = false };
    private readonly UiStack _startupRows = new();
    private UiSegmented _startupFilterSeg = null!;

    private StartupFilterGroup? _startupSourceFilter;
    private bool _startupLoaded;
    private bool _includeMicrosoftTasks;
    private int _startupDisplayLimit = 80;
    private int _startupScanVersion;
    private CancellationTokenSource? _startupFilterDelay;
    private List<StartupEntry> _allStartups = [];

    private void BuildStartupTab()
    {
        _startupFilter.TextChanged += ScheduleStartupFilter;
        _startupTab.Add(new UiInline(_startupFilter, Command("刷新", RefreshStartupsAsync, "\uE72C")) { FlexIndex = 0, MarginTop = 10f, MarginBottom = 8f });

        var groups = new[] { StartupFilterGroup.All, StartupFilterGroup.Registry, StartupFilterGroup.Folder, StartupFilterGroup.ScheduledTask, StartupFilterGroup.Service };
        _startupFilterSeg = new UiSegmented(["全部", "注册表", "目录", "计划任务", "服务"], 0, idx =>
        {
            var g = groups[Math.Clamp(idx, 0, groups.Length - 1)];
            _startupSourceFilter = g == StartupFilterGroup.All ? null : g;
            _startupDisplayLimit = 80;
            RenderStartupRows();
        }, compact: true, equalWidths: false);

        var sysTaskLabel = new UiText("含系统任务", 12.5f, muted: true) { Wrap = false };
        var sysTaskToggle = new UiToggle(_includeMicrosoftTasks, on => { _includeMicrosoftTasks = on; _startupDisplayLimit = 80; _ = Window.Run(RefreshStartupsAsync); });
        _startupTab.Add(new UiInline(_startupFilterSeg, new UiInline(sysTaskLabel, sysTaskToggle) { Spacing = 6f }, _startupCount) { Spacing = 14f, MarginBottom = 8f });

        _startupTab.Add(_startupRows);
    }

    private void UpdateStartupFilterChipStyles()
    {
        var active = _startupSourceFilter ?? StartupFilterGroup.All;
        _startupFilterSeg.SelectedIndex = active switch
        {
            StartupFilterGroup.Registry => 1,
            StartupFilterGroup.Folder => 2,
            StartupFilterGroup.ScheduledTask => 3,
            StartupFilterGroup.Service => 4,
            _ => 0
        };
    }

    private void UpdateStartupFilterChipLabels()
    {
        int total = _allStartups.Count;
        int reg = _allStartups.Count(x => x.Source is StartupSourceKind.RegistryCurrentUser or StartupSourceKind.RegistryLocalMachine);
        int folder = _allStartups.Count(x => x.Source is StartupSourceKind.StartupFolderUser or StartupSourceKind.StartupFolderCommon);
        int tasks = _allStartups.Count(x => x.Source == StartupSourceKind.ScheduledTask);
        int svcs = _allStartups.Count(x => x.Source == StartupSourceKind.WindowsService);
        _startupFilterSeg.SetLabel(0, $"全部 {total}");
        _startupFilterSeg.SetLabel(1, $"注册表 {reg}");
        _startupFilterSeg.SetLabel(2, $"目录 {folder}");
        _startupFilterSeg.SetLabel(3, $"计划任务 {tasks}");
        _startupFilterSeg.SetLabel(4, $"服务 {svcs}");
    }

    private async void ScheduleStartupFilter()
    {
        _startupFilterDelay?.Cancel();
        _startupFilterDelay?.Dispose();
        _startupFilterDelay = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
        var token = _startupFilterDelay.Token;
        try
        {
            await Task.Delay(80, token);
            if (!token.IsCancellationRequested)
            {
                _startupDisplayLimit = 80;
                Host.Dispatcher.BeginInvoke(RenderStartupRows);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RefreshStartupsAsync()
    {
        int version = ++_startupScanVersion;
        _startupCount.Text = "正在扫描…";
        _startupRows.Clear();
        _startupRows.Add(new UiEmptyRow("正在扫描自启项、计划任务与第三方服务…"));
        Window.Repaint();

        var scanned = await Host.ContextMenu.Startup.ScanAsync(_includeMicrosoftTasks);
        if (LifetimeToken.IsCancellationRequested || version != _startupScanVersion) return;
        _allStartups = scanned.ToList();
        UpdateStartupFilterChipLabels();
        RenderStartupRows();
    }

    private void RenderStartupRows()
    {
        _startupRows.Clear();
        var q = _startupFilter.Text.Trim();
        var activeGroup = _startupSourceFilter ?? StartupFilterGroup.All;

        var filtered = _allStartups.Where(x =>
        {
            bool groupOk = activeGroup switch
            {
                StartupFilterGroup.Registry => x.Source is StartupSourceKind.RegistryCurrentUser or StartupSourceKind.RegistryLocalMachine,
                StartupFilterGroup.Folder => x.Source is StartupSourceKind.StartupFolderUser or StartupSourceKind.StartupFolderCommon,
                StartupFilterGroup.ScheduledTask => x.Source == StartupSourceKind.ScheduledTask,
                StartupFilterGroup.Service => x.Source == StartupSourceKind.WindowsService,
                _ => true
            };
            if (!groupOk) return false;
            return q.Length == 0 ||
                   x.Name.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   x.Command.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   x.PublisherOrHint.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   x.Location.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   x.SystemTarget.Contains(q, StringComparison.OrdinalIgnoreCase);
        }).ToArray();

        int enabledCount = filtered.Count(x => x.Enabled);
        _startupCount.Text = filtered.Length == 0 ? "无匹配项" : $"{filtered.Length} 项 · {enabledCount} 项已启用";

        if (filtered.Length == 0)
        {
            _startupRows.Add(new UiEmptyRow("没有符合条件的启动项或后台任务。"));
            Window.Repaint();
            return;
        }

        int visible = Math.Min(filtered.Length, _startupDisplayLimit);
        for (int i = 0; i < visible; i++) _startupRows.Add(BuildStartupRow(filtered[i]));
        if (filtered.Length > visible)
        {
            int rem = filtered.Length - visible;
            _startupRows.Add(new UiButton($"显示更多（剩余 {rem} 项）", () => { _startupDisplayLimit += 80; RenderStartupRows(); }) { MarginTop = 10f });
        }
        Window.Repaint();
    }

    private UiRow BuildStartupRow(StartupEntry initialEntry)
    {
        var cur = initialEntry;
        var controls = new List<UiElement>();
        if (cur.HasExecutableFile)
        {
            string file = cur.ResolvedExecutablePath;
            controls.Add(new UiButton("", () => RevealPathInExplorer(file), "\uED25", ButtonStyle.Icon) { Tooltip = "定位程序文件" });
        }

        UiRow uiRow = null!;
        void SyncVisuals()
        {
            var parts = new List<string>(3) { cur.SourceLabel };
            if (!string.IsNullOrWhiteSpace(cur.TriggerOrMode)) parts.Add(cur.TriggerOrMode);
            if (!string.IsNullOrWhiteSpace(cur.PublisherOrHint) && !cur.PublisherOrHint.Equals(cur.Name, StringComparison.OrdinalIgnoreCase))
                parts.Add(cur.PublisherOrHint);
            uiRow.Title = cur.Name;
            uiRow.Subtext = string.Join(" · ", parts);
            uiRow.Dimmed = !cur.Enabled;
            uiRow.Tags.Clear();
            if (cur.IsMissingTarget) uiRow.Tags.Add(("文件已缺失", true));
            if (!cur.Enabled) uiRow.Tags.Add((cur.Source == StartupSourceKind.WindowsService ? "已改手动" : "已禁用", false));
        }

        if (cur.CanToggle)
        {
            bool reverting = false;
            UiToggle toggle = null!;
            toggle = new UiToggle(cur.Enabled, async on =>
            {
                if (reverting) return;
                toggle.Enabled = false;
                Window.Repaint();
                try
                {
                    await Host.ContextMenu.Startup.SetEnabledAsync(cur, on, allowElevation: true, LifetimeToken);
                    string newMode = cur.Source == StartupSourceKind.WindowsService ? (on ? "开机自启" : "已改为手动") : cur.TriggerOrMode;
                    cur = cur with { Enabled = on, TriggerOrMode = newMode, LegacyBackup = null };
                    int idx = _allStartups.FindIndex(x => x.Id.Equals(cur.Id, StringComparison.OrdinalIgnoreCase));
                    if (idx >= 0) _allStartups[idx] = cur;
                    SyncVisuals();
                    Window.ShowMessage("启动与后台", on ? $"已启用「{cur.Name}」。" : $"已禁用「{cur.Name}」。", true);
                }
                catch (Win32Exception w32) when (w32.NativeErrorCode == 1223) { reverting = true; toggle.IsOn = !on; reverting = false; }
                catch (OperationCanceledException) { reverting = true; toggle.IsOn = !on; reverting = false; }
                catch (Exception ex) { reverting = true; toggle.IsOn = !on; reverting = false; Window.ShowMessage("启动与后台", ex.Message); }
                finally { toggle.Enabled = true; Window.Repaint(); }
            });
            controls.Add(toggle);
        }
        else
        {
            controls.Add(new UiText("系统只读", 12f, muted: true) { Wrap = false });
        }

        uiRow = new UiRow(cur.Name, "", new UiInline(controls.ToArray()), showSubtext: true, minHeight: 52f)
        {
            Tooltip = $"{cur.Location}\n{cur.Command}"
        };
        SyncVisuals();
        return uiRow;
    }

    private void DeactivateStartups()
    {
        _startupFilterDelay?.Cancel();
        _startupScanVersion++;
        _startupLoaded = false;
        _allStartups = [];
        _startupRows.Clear();
    }

    private void DisposeStartups()
    {
        _startupFilterDelay?.Cancel();
        _startupFilterDelay?.Dispose();
    }
}
