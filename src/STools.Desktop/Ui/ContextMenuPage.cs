using System.Diagnostics;
using STools.Desktop.NativeUi;

namespace STools.Desktop.Ui;

/// <summary>无开关「本机管理」面板：右键菜单、启动与后台、占用与定位（进入即扫描、离开即释放）。</summary>
internal sealed partial class ContextMenuPage : ToolPage
{
    private readonly UiTabs _tabs;
    private readonly UiStack _menuTab = new() { Spacing = 0f };
    private readonly UiStack _startupTab = new() { Spacing = 0f, Visible = false };
    private readonly UiStack _lockTab = new() { Spacing = 0f, Visible = false };

    public ContextMenuPage(AppHost host, MainWindow window)
        : base(host, window, "管理", "按需扫描系统项，修改自动备份并支持随时撤销。", "ContextMenu", showToggle: false)
    {
        _tabs = new UiTabs(["右键菜单", "启动与后台", "占用与定位"], 0, SwitchTab);
        Root.Add(_tabs);

        BuildMenuTab();
        Root.Add(_menuTab);

        BuildStartupTab();
        Root.Add(_startupTab);

        BuildLocksmithTab();
        Root.Add(_lockTab);
    }

    public void OpenLocksmithForPath(string targetPath)
    {
        _tabs.SelectedIndex = 2;
        SwitchTab(2);
        _lockTargetField.Text = targetPath;
        _ = Window.Run(CheckLocksAsync);
    }

    public void OpenStartupWithFilter(string query)
    {
        _startupSourceFilter = null;
        UpdateStartupFilterChipStyles();
        _startupFilter.Text = query.Trim();
        _tabs.SelectedIndex = 1;
        SwitchTab(1);
        if (_startupLoaded) RenderStartupRows();
    }

    public override void Refresh()
    {
        base.Refresh();
        ConsumePendingRoute();
    }

    public override void Activate()
    {
        base.Activate();
        if (ConsumePendingRoute()) return;
        SwitchTab(_tabs.SelectedIndex);
    }

    public override void OnFilesDropped(string[] files)
    {
        if (_tabs.SelectedIndex == 2 && files.Length > 0)
        {
            _lockTargetField.Text = files[0];
            _ = Window.Run(CheckLocksAsync);
        }
    }

    private bool ConsumePendingRoute()
    {
        if (!string.IsNullOrEmpty(Host.PendingLocksmithPath))
        {
            var pending = Host.PendingLocksmithPath;
            Host.PendingLocksmithPath = null;
            Host.PendingManageTab = null;
            OpenLocksmithForPath(pending);
            return true;
        }
        if (Host.PendingManageTab is { } tab && tab >= 0 && tab < 3)
        {
            Host.PendingManageTab = null;
            _tabs.SelectedIndex = tab;
            SwitchTab(tab);
            return true;
        }
        return false;
    }

    public override void Deactivate()
    {
        base.Deactivate();
        DeactivateMenus();
        DeactivateStartups();
        DeactivateLocksmith();
    }

    private void SwitchTab(int index)
    {
        _menuTab.Visible = index == 0;
        _startupTab.Visible = index == 1;
        _lockTab.Visible = index == 2;

        if (index == 0 && !_menusLoaded)
        {
            _menusLoaded = true;
            RefreshWin11ClassicToggle();
            _ = Window.Run(RefreshMenusAsync);
        }
        else if (index == 1 && !_startupLoaded)
        {
            _startupLoaded = true;
            _ = Window.Run(RefreshStartupsAsync);
        }
        Window.Repaint();
    }

    private void RevealPathInExplorer(string path)
    {
        try
        {
            if (File.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
            else if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
            else Window.ShowMessage("定位文件", "目标路径已不存在。");
        }
        catch (Exception ex) { Window.ShowMessage("定位文件", "无法打开资源管理器：" + ex.Message); }
    }

    public override void Dispose()
    {
        DisposeMenus();
        DisposeStartups();
        DisposeLocksmith();
        base.Dispose();
    }
}
