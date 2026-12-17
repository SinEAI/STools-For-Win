using System.ComponentModel;
using STools.Desktop.NativeUi;
using STools.Features.ContextMenu;
using MenuItem = STools.Features.ContextMenu.MenuItem;

namespace STools.Desktop.Ui;

public sealed class MenuListRow(MenuItem item)
{
    internal MenuItem Item { get; set; } = item;
    public string Title
    {
        get
        {
            if (Item.MenuTexts.Count > 0) return string.Join(" / ", Item.MenuTexts);
            string title = Item.Title ?? "";
            if (title.EndsWith(" Class", StringComparison.OrdinalIgnoreCase))
            {
                if (Item.Software.Length > 0 && Item.Software is not ("未知" or "系统"))
                    return Item.Software;
                string stem = title[..^6].Trim();
                if (stem.EndsWith("shellext", StringComparison.OrdinalIgnoreCase) && stem.Length > 8)
                    stem = stem[..^8];
                if (stem.Length > 0) return stem;
            }
            return title;
        }
    }
    public string Subtitle => Item.ScopeLabel + " · " + (Item.Hive == RegHive.LocalMachine ? "所有用户" : "当前用户") +
        (Item.View == 32 ? " · 32 位" : "") + (Item.Software.Length > 0 ? " · " + Item.Software : "") +
        (Item.IsHandler ? " · 动态扩展" : "");
    public string Detail =>
        $"生效范围：{Item.ScopeLabel}\n" +
        $"来源权限：{Item.SourceLabel}{(Item.IsHandler ? " · 动态外壳扩展" : " · 静态菜单")}\n" +
        $"注册表位置：{Item.Location}\n" +
        $"目标路径：{(Item.DllPath.Length > 0 ? Item.DllPath : Item.Command)}" +
        (Item.Software.Length > 0 ? $"\n所属软件：{Item.Software}" : "") +
        (Item.OnlyWithShift ? "\n触发方式：按住 Shift 右键时显示" : "") +
        (Item.IsMissingTarget ? "\n状态提醒：指向的程序或扩展文件在磁盘上已不存在，可能是卸载残留项" : "") +
        (Item.Editable ? "" : $"\n只读说明：{Item.Reason}");
    public override string ToString() => Title;
}

public sealed class MenuHistoryRow(MenuRecord record, RecoveryState state)
{
    internal MenuRecord Record { get; } = record;
    internal RecoveryState State { get; } = state;
    public string Title => Record.Label;
    public string Subtitle => Record.Time.ToString("yyyy-MM-dd HH:mm") + " · " + (State switch
    {
        RecoveryState.UndoSafe => "可撤销",
        RecoveryState.NotApplied => "已恢复",
        _ => "已被其他程序修改"
    });
    public override string ToString() => Title;
}

internal sealed partial class ContextMenuPage
{
    private enum MenuFilterMode { All, ThirdParty, Hidden, Missing }

    private readonly UiTextBox _filter = new("", "搜索右键菜单、来源软件或命令", leadingIcon: SinE.Icons.SineIconId.Search);
    private readonly UiText _menuCount = new("读取中…", 12.5f, muted: true) { Wrap = false };
    private readonly UiStack _menuRows = new();
    private UiToggle? _win11ClassicToggle;
    private UiButton? _win11RestartBtn;
    private bool _syncingWin11Toggle;

    private UiSegmented _menuFilterSeg = null!;
    private MenuFilterMode _menuFilterMode = MenuFilterMode.All;
    private List<MenuListRow> _allMenus = [];
    private List<MenuHistoryRow> _historyRows = [];
    private bool _allClasses;
    private bool _menusLoaded;
    private int _menuDisplayLimit = 60;
    private int _scanVersion, _probeVersion;
    private CancellationTokenSource? _probe, _filterDelay;
    private UiButton? _probeBtnField;

    private void BuildMenuTab()
    {
        if (Win11ContextMenu.IsWindows11)
        {
            _win11RestartBtn = Command("重启资源管理器生效", async () =>
            {
                if (!await Window.Confirm("重启资源管理器", "重启资源管理器将关闭当前已打开的文件夹窗口，使右键菜单样式立即生效，是否继续？")) return;
                await Win11ContextMenu.RestartExplorerAsync();
                if (_win11RestartBtn != null) _win11RestartBtn.Visible = false;
                Window.ShowMessage("右键菜单", "资源管理器已重启，新菜单样式已生效。", true);
            });
            _win11RestartBtn.Visible = false;

            _win11ClassicToggle = new UiToggle(Win11ContextMenu.IsClassicEnabled(), on =>
            {
                if (_syncingWin11Toggle) return;
                try
                {
                    Win11ContextMenu.SetClassicEnabled(on);
                    if (_win11RestartBtn != null) _win11RestartBtn.Visible = true;
                    Window.ShowMessage("右键菜单", on ? "已切换为经典完整右键菜单，重启资源管理器后生效。" : "已恢复 Win11 默认右键菜单，重启资源管理器后生效。", true);
                }
                catch (Exception ex)
                {
                    _syncingWin11Toggle = true;
                    _win11ClassicToggle!.IsOn = !on;
                    _syncingWin11Toggle = false;
                    Window.ShowMessage("右键菜单", ex.Message);
                }
            });

            _menuTab.Add(new UiRow("Windows 11 经典右键菜单", "直接展开完整右键菜单，无需点击「显示更多选项」。",
                new UiInline(_win11RestartBtn, _win11ClassicToggle)));
        }

        _probeBtnField = new UiButton("识别菜单名", () => _ = ToggleProbeMenusAsync()) { Tooltip = "读取系统与第三方插件在右键菜单中实际显示的文字" };
        _filter.TextChanged += ScheduleMenuFilter;

        var searchRow = new UiInline(_filter,
            Command("刷新", RefreshMenusAsync, "\uE72C"),
            _probeBtnField,
            Command("添加…", OpenAddMenuDialogAsync, "\uE710"),
            Command("记录…", OpenHistoryDialogAsync))
        { FlexIndex = 0, MarginTop = 10f, MarginBottom = 8f };
        _menuTab.Add(searchRow);

        var filterModes = new[] { MenuFilterMode.All, MenuFilterMode.ThirdParty, MenuFilterMode.Hidden, MenuFilterMode.Missing };
        _menuFilterSeg = new UiSegmented(["全部", "第三方", "已隐藏", "缺失"], 0, idx =>
        {
            _menuFilterMode = filterModes[Math.Clamp(idx, 0, filterModes.Length - 1)];
            _menuDisplayLimit = 60;
            RenderMenuRows();
        }, compact: true, equalWidths: false);

        var singleExtLabel = new UiText("含特定格式", 12.5f, muted: true) { Wrap = false, Tooltip = "同时显示仅针对单一文件格式（如 .zip、.png）生效的右键菜单" };
        var singleExtToggle = new UiToggle(_allClasses, on => { _allClasses = on; _menuDisplayLimit = 60; _ = Window.Run(RefreshMenusAsync); });
        _menuTab.Add(new UiInline(_menuFilterSeg, new UiInline(singleExtLabel, singleExtToggle) { Spacing = 6f }, _menuCount) { Spacing = 14f, MarginBottom = 8f });

        _menuTab.Add(_menuRows);
    }

    private void RefreshWin11ClassicToggle()
    {
        if (_win11ClassicToggle == null) return;
        _syncingWin11Toggle = true;
        try { _win11ClassicToggle.IsOn = Win11ContextMenu.IsClassicEnabled(); }
        finally { _syncingWin11Toggle = false; }
    }

    private void UpdateMenuFilterChipLabels()
    {
        int total = _allMenus.Count;
        int tp = _allMenus.Count(x => !x.Item.IsSystemItem);
        int hid = _allMenus.Count(x => x.Item.Hidden);
        int mis = _allMenus.Count(x => x.Item.IsMissingTarget);
        _menuFilterSeg.SetLabel(0, $"全部 {total}");
        _menuFilterSeg.SetLabel(1, $"第三方 {tp}");
        _menuFilterSeg.SetLabel(2, hid > 0 ? $"已隐藏 {hid}" : "已隐藏");
        _menuFilterSeg.SetLabel(3, mis > 0 ? $"缺失 {mis}" : "缺失");
    }

    private async Task RefreshMenusAsync()
    {
        _probe?.Cancel();
        _probeVersion++;
        if (_probeBtnField != null) _probeBtnField.Label = "识别菜单名";
        int version = ++_scanVersion;
        _menuCount.Text = "正在读取…";
        _menuRows.Clear();
        _menuRows.Add(new UiEmptyRow("正在扫描右键菜单注册项…"));
        Window.Repaint();

        var result = await Host.ContextMenu.ScanAsync(_allClasses);
        var history = await Task.Run(() => result.Records.Select(record =>
        {
            RecoveryState state;
            try { state = BackupStore.Recovery(record, RegTree.Snapshot(record.Hive, record.View, record.Path)); }
            catch { state = RecoveryState.Conflict; }
            return new MenuHistoryRow(record, state);
        }).ToList());

        if (LifetimeToken.IsCancellationRequested || version != _scanVersion) return;

        _allMenus = result.Items
            .OrderByDescending(x => x.IsMissingTarget)
            .ThenBy(x => x.IsSystemItem)
            .ThenByDescending(x => x.Editable)
            .ThenBy(x => x.ScopeLabel, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(x => x.Title, StringComparer.CurrentCultureIgnoreCase)
            .Select(item => new MenuListRow(item))
            .ToList();
        _historyRows = history;
        UpdateMenuFilterChipLabels();
        RenderMenuRows();
    }

    private async void ScheduleMenuFilter()
    {
        _filterDelay?.Cancel();
        _filterDelay?.Dispose();
        _filterDelay = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
        var token = _filterDelay.Token;
        try
        {
            await Task.Delay(80, token);
            if (!token.IsCancellationRequested)
            {
                _menuDisplayLimit = 60;
                Host.Dispatcher.BeginInvoke(RenderMenuRows);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void RenderMenuRows()
    {
        _menuRows.Clear();
        string q = _filter.Text.Trim();
        var matches = _allMenus.Where(row =>
        {
            bool modeOk = _menuFilterMode switch
            {
                MenuFilterMode.ThirdParty => !row.Item.IsSystemItem,
                MenuFilterMode.Hidden => row.Item.Hidden,
                MenuFilterMode.Missing => row.Item.IsMissingTarget,
                _ => true
            };
            if (!modeOk) return false;
            return q.Length == 0 ||
                   row.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   row.Item.Software.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   row.Item.ScopeLabel.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   row.Item.Command.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   row.Item.DllPath.Contains(q, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        _menuCount.Text = matches.Count == 0 ? "无匹配项"
            : matches.Count == _allMenus.Count ? $"{matches.Count} 项" : $"显示 {matches.Count} / {_allMenus.Count} 项";

        if (matches.Count == 0)
        {
            _menuRows.Add(new UiEmptyRow("没有符合条件的右键菜单项。"));
            Window.Repaint();
            return;
        }

        int visible = Math.Min(matches.Count, _menuDisplayLimit);
        for (int i = 0; i < visible; i++)
            _menuRows.Add(BuildMenuRow(matches[i]));

        if (matches.Count > visible)
        {
            int rem = matches.Count - visible;
            _menuRows.Add(new UiButton($"显示更多（剩余 {rem} 项）", () => { _menuDisplayLimit += 80; RenderMenuRows(); }) { MarginTop = 10f });
        }
        Window.Repaint();
    }

    private UiRow BuildMenuRow(MenuListRow row)
    {
        var right = new List<UiElement>
        {
            new UiButton("", () => _ = Window.Run(() => ShowMenuDetailDialogAsync(row)), "\uE946", ButtonStyle.Icon) { Tooltip = "查看详情" }
        };

        UiRow uiRow = null!;
        void SyncVisuals()
        {
            var cur = row.Item;
            uiRow.Title = row.Title;
            uiRow.Subtext = row.Subtitle;
            uiRow.Dimmed = cur.Hidden;
            uiRow.Tags.Clear();
            if (cur.IsMissingTarget) uiRow.Tags.Add(("文件已缺失", true));
            if (cur.OnlyWithShift) uiRow.Tags.Add(("Shift", false));
            if (cur.Hidden) uiRow.Tags.Add(("已隐藏", false));
        }

        if (row.Item.Editable)
        {
            bool reverting = false;
            UiToggle toggle = null!;
            toggle = new UiToggle(!row.Item.Hidden, async on =>
            {
                if (reverting) return;
                toggle.Enabled = false;
                Window.Repaint();
                try
                {
                    bool applied = await ToggleMenuInlineAsync(row, wantVisible: on);
                    if (!applied) { reverting = true; toggle.IsOn = !on; reverting = false; return; }
                    SyncVisuals();
                    UpdateMenuFilterChipLabels();
                }
                catch (Exception ex)
                {
                    reverting = true; toggle.IsOn = !on; reverting = false;
                    Window.ShowMessage("右键菜单", ex.Message);
                }
                finally { toggle.Enabled = row.Item.Editable; Window.Repaint(); }
            });
            right.Add(toggle);
        }
        else
        {
            right.Add(new UiText(row.Item.IsSystemItem ? "系统保护" : "只读", 12f, muted: true) { Wrap = false });
        }

        uiRow = new UiRow(row.Title, row.Subtitle, new UiInline(right.ToArray()), showSubtext: true, minHeight: 52f)
        {
            Tooltip = row.Item.DllPath.Length > 0 ? row.Item.DllPath : row.Item.Location
        };
        SyncVisuals();
        return uiRow;
    }

    private async Task<bool> ToggleMenuInlineAsync(MenuListRow row, bool wantVisible)
    {
        var item = row.Item;
        bool undo = item.IsHandler && item.Hidden && wantVisible;
        var record = undo
            ? item.Backup ?? throw new InvalidOperationException("未找到对应备份，请点刷新后重试。")
            : MenuOperations.ToggleRecord(item);

        if (!await ApplyMenuRecordAsync(record, undo)) return false;

        var (updated, history) = await Task.Run(() =>
        {
            var records = Host.ContextMenu.Store.LoadAll();
            var u = MenuScanner.Read(item.Hive, item.View, item.Scope, item.Verb, item.Path, item.IsHandler, records);
            if (u.MenuTexts.Count == 0 && item.MenuTexts.Count > 0) u.MenuTexts = item.MenuTexts;
            var h = records.Select(r =>
            {
                RecoveryState st;
                try { st = BackupStore.Recovery(r, RegTree.Snapshot(r.Hive, r.View, r.Path)); }
                catch { st = RecoveryState.Conflict; }
                return new MenuHistoryRow(r, st);
            }).ToList();
            return (u, h);
        });
        row.Item = updated;
        _historyRows = history;
        Window.ShowMessage("右键菜单", wantVisible ? $"已恢复「{row.Title}」。" : $"已隐藏「{row.Title}」。", true);
        return true;
    }

    private async Task<bool> ApplyMenuRecordAsync(MenuRecord record, bool undo)
    {
        try
        {
            await Task.Run(() =>
            {
                if (undo) Host.ContextMenu.Writer.Undo(record);
                else Host.ContextMenu.Writer.Apply(record);
            });
            return true;
        }
        catch (RegistryOperationException ex) when (ex.IsAccessDenied)
        {
            try { await MenuOperations.ApplyElevatedAsync(record, undo, LifetimeToken, Host.ContextMenu.Store.Directory); return true; }
            catch (Win32Exception w32) when (w32.NativeErrorCode == 1223) { return false; }
        }
    }

    private async Task ShowMenuDetailDialogAsync(MenuListRow row)
    {
        string targetFile = row.Item.DllPath.Length > 0 ? row.Item.DllPath : MenuScanner.ExecutableOf(row.Item.Command);
        bool canLocate = !string.IsNullOrEmpty(targetFile) && File.Exists(targetFile);
        var body = new UiStack();
        body.Add(new UiText(row.Detail, 13f) { Wrap = true });
        if (await NativeModalDialog.ShowAsync(Window.Handle, row.Title, body, canLocate ? "定位文件" : null, "关闭") && canLocate)
            RevealPathInExplorer(targetFile);
    }

    private async Task OpenAddMenuDialogAsync()
    {
        var scopes = MenuRules.CreateScopes.ToArray();
        int scopeIdx = 0;
        var label = new UiTextBox("", "菜单名称", width: 250f);
        var executable = new UiTextBox("", "程序路径 (.exe)", width: 176f);
        var arguments = new UiTextBox(scopes[0].Argument, width: 250f);
        var scopeChoice = new UiChoice(scopes.Select(x => x.Label), 0, idx => { scopeIdx = idx; arguments.Text = scopes[idx].Argument; }, width: 250f);
        var err = new UiText("", 12f) { Error = true, Visible = false };

        var pickExe = new UiButton("浏览…", () =>
        {
            string? f = NativeFileDialogs.PickSingleFile(Window.Handle, "选择目标程序", ".exe");
            if (!string.IsNullOrEmpty(f)) executable.Text = f;
        });

        var body = new UiStack { Spacing = 2f };
        body.Add(new UiRow("显示范围", "", scopeChoice, minHeight: 44f));
        body.Add(new UiRow("菜单名称", "", label, minHeight: 44f));
        body.Add(new UiRow("目标程序", "", new UiInline(executable, pickExe), minHeight: 44f));
        body.Add(new UiRow("启动参数", "", arguments, minHeight: 44f));
        body.Add(err);

        MenuRecord? pending = null;
        if (await NativeModalDialog.ShowAsync(Window.Handle, "添加自定义右键菜单", body, "添加", "取消", () =>
        {
            try
            {
                pending = MenuWriter.CreateRecord(scopes[scopeIdx].Scope, label.Text, executable.Text.Trim().Trim('"'), arguments.Text.Trim());
                err.Visible = false;
                return true;
            }
            catch (Exception ex) { err.Text = ex.Message; err.Visible = true; return false; }
        }) && pending != null)
        {
            await Window.Run(async () =>
            {
                if (await ApplyMenuRecordAsync(pending, undo: false))
                {
                    await RefreshMenusAsync();
                    Window.ShowMessage("右键菜单", "已添加自定义右键菜单。", true);
                }
            });
        }
    }

    private async Task OpenHistoryDialogAsync()
    {
        var body = new UiStack { Spacing = 2f };
        MenuRecord? pendingUndo = null;
        NativeModalDialog? dlgRef = null;
        if (_historyRows.Count == 0)
            body.Add(new UiText("暂无修改记录。", 13.5f, muted: true));
        else
        {
            foreach (var row in _historyRows)
            {
                var r = row;
                body.Add(new UiRow(r.Title, r.Subtitle, new UiButton("撤销", () => { pendingUndo = r.Record; dlgRef?.Close(true); })
                { Enabled = r.State == RecoveryState.UndoSafe }, showSubtext: true));
            }
        }
        await NativeModalDialog.ShowAsync(Window.Handle, "备份与修改记录", body, primaryText: null, closeText: "关闭", onCreated: d => dlgRef = d);
        if (pendingUndo != null)
        {
            await Window.Run(async () =>
            {
                if (await ApplyMenuRecordAsync(pendingUndo, undo: true))
                {
                    await RefreshMenusAsync();
                    Window.ShowMessage("右键菜单", "已撤销所选修改。", true);
                }
            });
        }
    }

    private async Task ToggleProbeMenusAsync()
    {
        if (_probe != null)
        {
            _probe.Cancel(); _probe.Dispose(); _probe = null;
            if (_probeBtnField != null) _probeBtnField.Label = "识别菜单名";
            Window.Repaint();
            return;
        }
        var targets = _allMenus.Select(r => r.Item).ToList();
        int total = targets.Count(x => x.IsHandler && MenuRules.IsGuid(x.Clsid) && MenuProbe.Cached(x) == null);
        if (total == 0) { Window.ShowMessage("右键菜单", "所有扩展菜单的显示名称均已识别。", true); return; }

        var cts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
        _probe = cts;
        int version = ++_probeVersion, done = 0;
        if (_probeBtnField != null) _probeBtnField.Label = $"停止 (0/{total})";
        Window.Repaint();
        try
        {
            await MenuProbe.ProbeAsync(targets, (item, texts) => Host.Dispatcher.BeginInvoke(() =>
            {
                if (version != _probeVersion || LifetimeToken.IsCancellationRequested) return;
                done++;
                if (_probeBtnField != null) _probeBtnField.Label = $"停止 ({Math.Min(done, total)}/{total})";
                item.MenuTexts = texts;
                ScheduleMenuFilter();
            }), cts.Token);
        }
        catch (OperationCanceledException) { }
        finally
        {
            if (ReferenceEquals(_probe, cts))
            {
                _probe.Dispose(); _probe = null;
                if (_probeBtnField != null) _probeBtnField.Label = "识别菜单名";
                Host.Dispatcher.BeginInvoke(Window.Repaint);
            }
        }
    }

    private void DeactivateMenus()
    {
        _probe?.Cancel(); _probeVersion++; _scanVersion++;
        _menusLoaded = false; _allMenus = []; _historyRows = [];
        _menuRows.Clear();
    }

    private void DisposeMenus()
    {
        _probe?.Cancel(); _probe?.Dispose();
        _filterDelay?.Cancel(); _filterDelay?.Dispose();
    }
}
