using System.ComponentModel;
using STools.Desktop.NativeUi;
using STools.Features.ContextMenu;

namespace STools.Desktop.Ui;

internal sealed partial class ContextMenuPage
{
    private readonly UiTextBox _lockTargetField = new("", "输入或拖入文件、文件夹路径，按 Enter 检查占用");
    private readonly UiStack _lockingProcesses = new();
    private int _lockScanVersion;
    private readonly UiBanner _windowProbeCard = new() { Visible = false };
    private readonly UiText _windowProbeTitle = new("", 14.5f) { Bold = true };
    private readonly UiText _windowProbeDetail = new("", 12.5f, muted: true);
    private UiButton? _killWindowOwnerBtn;
    private UiButton? _revealWindowExeBtn;
    private UiButton? _investigateStartupBtn;
    private WindowOwnerInfo? _lastProbedWindow;
    private CancellationTokenSource? _windowProbeCts;

    private void BuildLocksmithTab()
    {
        _lockTab.Add(new UiSection("文件占用解锁"));
        _lockTargetField.TextChanged += () =>
        {
            _lockScanVersion++;
            _lockingProcesses.Clear();
            Window.Repaint();
        };
        _lockTargetField.EnterPressed += () => _ = Window.Run(CheckLocksAsync);

        var checkBtn = Command("检查占用", CheckLocksAsync, "\uE721", ButtonStyle.Primary);
        var pickFileBtn = new UiButton("选文件", () =>
        {
            string? f = NativeFileDialogs.PickSingleFile(Window.Handle, "选择要检查占用的文件");
            if (!string.IsNullOrEmpty(f)) { _lockTargetField.Text = f; _ = Window.Run(CheckLocksAsync); }
        });
        var pickFolderBtn = new UiButton("选目录", () =>
        {
            string? d = NativeFileDialogs.PickSingleFolder(Window.Handle, "选择要检查占用的目录");
            if (!string.IsNullOrEmpty(d)) { _lockTargetField.Text = d; _ = Window.Run(CheckLocksAsync); }
        });

        _lockTab.Add(new UiInline(_lockTargetField, checkBtn, pickFileBtn, pickFolderBtn) { FlexIndex = 0, MarginTop = 10f, MarginBottom = 6f });
        _lockingProcesses.Add(new UiEmptyRow("可将无法删除或移动的文件、文件夹拖入此处，查询占用进程。"));
        _lockTab.Add(_lockingProcesses);

        _lockTab.Add(new UiSection("定位弹窗与窗口"));
        _lockTab.Add(new UiRow("查找窗口或弹窗来源", "点击后用准星点选屏幕任意窗口或弹窗，立即查出背后程序。",
            Command("选择窗口", RunWindowCrosshairAsync, "\uE81D")));

        _killWindowOwnerBtn = Command("结束进程", async () =>
        {
            if (_lastProbedWindow is not { } owner) return;
            if (!await Window.Confirm("结束进程", $"确定要结束进程「{owner.ProcessName} (PID {owner.ProcessId})」吗？未保存的数据可能会丢失。", isDanger: true)) return;
            try
            {
                await FileLocksmith.TerminateWindowOwnerAsync(owner, allowElevation: true, LifetimeToken);
                Window.ShowMessage("窗口定位", $"已结束进程 {owner.ProcessName}。", true);
            }
            catch (Win32Exception w32) when (w32.NativeErrorCode == 1223) { }
        });
        _revealWindowExeBtn = new UiButton("定位程序", () =>
        {
            if (_lastProbedWindow is { ExecutablePath.Length: > 0 } owner) RevealPathInExplorer(owner.ExecutablePath);
        });
        _investigateStartupBtn = new UiButton("查看关联启动项", () =>
        {
            if (_lastProbedWindow is { } owner) OpenStartupWithFilter(owner.ProcessName ?? "");
        });

        _windowProbeCard.Body.Add(_windowProbeTitle);
        _windowProbeCard.Body.Add(_windowProbeDetail);
        _windowProbeCard.Body.Add(new UiInline(_killWindowOwnerBtn, _revealWindowExeBtn, _investigateStartupBtn) { MarginTop = 4f });
        _lockTab.Add(_windowProbeCard);
    }

    private async Task RunWindowCrosshairAsync()
    {
        _windowProbeCts?.Cancel();
        _windowProbeCts?.Dispose();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(LifetimeToken);
        _windowProbeCts = cts;

        bool wasVisible = Window.Visible;
        if (wasVisible)
        {
            Window.Hide();
            try { await Task.Delay(140, cts.Token); }
            catch (OperationCanceledException) { Window.Show(); return; }
        }

        WindowOwnerInfo? picked = null;
        try { picked = await WindowCrosshairOverlay.PickAsync(cts.Token); }
        finally { if (wasVisible && !LifetimeToken.IsCancellationRequested) Window.Show(); }

        if (LifetimeToken.IsCancellationRequested || picked == null) return;
        ShowWindowProbeResult(picked);
    }

    private void ShowWindowProbeResult(WindowOwnerInfo info)
    {
        _lastProbedWindow = info;
        _windowProbeTitle.Text = $"{info.ProcessName}  ·  PID {info.ProcessId}";
        string titleLine = !string.IsNullOrWhiteSpace(info.WindowTitle)
            ? $"窗口标题：{info.WindowTitle}（类名 {info.ClassName}）" : $"窗口类名：{info.ClassName}";
        string pathLine = info.ExecutablePath.Length > 0 ? $"程序路径：{info.ExecutablePath}" : "程序路径：系统受保护进程";
        _windowProbeDetail.Text = titleLine + "\n" + pathLine;
        if (_killWindowOwnerBtn != null) _killWindowOwnerBtn.Enabled = !info.IsCriticalSystemProcess;
        if (_revealWindowExeBtn != null) _revealWindowExeBtn.Enabled = info.ExecutablePath.Length > 0 && File.Exists(info.ExecutablePath);
        if (_investigateStartupBtn != null) _investigateStartupBtn.Enabled = !string.IsNullOrWhiteSpace(info.ProcessName) && !info.ProcessName.StartsWith("PID ", StringComparison.Ordinal);
        _windowProbeCard.Visible = true;
        Window.Repaint();
    }

    private async Task CheckLocksAsync()
    {
        int version = ++_lockScanVersion;
        _lockingProcesses.Clear();
        var input = _lockTargetField.Text;
        if (string.IsNullOrWhiteSpace(input)) throw new ArgumentException("请先输入、选择或拖入要检查的文件或目录。");

        _lockingProcesses.Add(new UiEmptyRow("正在检查文件句柄与打开的文件夹窗口…"));
        Window.Repaint();

        var scan = await FileLocksmith.FindLockingProcessesDetailedAsync(input, LifetimeToken);
        if (LifetimeToken.IsCancellationRequested || version != _lockScanVersion) return;
        string path = scan.TargetPath;
        _lockTargetField.Editor.SetTextSilent(path);

        _lockingProcesses.Clear();
        if (scan.Truncated)
            _lockingProcesses.Add(new UiText($"目录包含文件较多，已广度优先检查前 {scan.ScannedFileCount} 个文件。", 12.5f, muted: true));

        var list = scan.Processes;
        if (list.Count == 0)
        {
            string hint = scan.IsDirectory
                ? "未检测到打开的文件句柄或资源管理器窗口；若仍无法删除，可能有终端正停留在此目录。"
                : "未检测到占用进程。";

            var openBtn = new UiButton("打开位置", () => RevealPathInExplorer(path));
            var recycleBtn = Command("移入回收站", async () =>
            {
                if (!await Window.Confirm("移入回收站", $"要将以下目标移入回收站吗？\n{path}\n如果 Windows 提示永久删除，请谨慎确认。", isDanger: true)) return;
                if (LifetimeToken.IsCancellationRequested || version != _lockScanVersion) return;
                await Task.Run(() => FileLocksmith.SendToRecycleBin(path));
                if (LifetimeToken.IsCancellationRequested || version != _lockScanVersion) return;
                _lockingProcesses.Clear();
                _lockingProcesses.Add(new UiEmptyRow("系统已完成操作。"));
                Window.ShowMessage("占用解锁", "系统已完成操作。", true);
            });
            _lockingProcesses.Add(new UiEmptyRow(hint, new UiInline(openBtn, recycleBtn)));
            Window.Repaint();
            return;
        }

        foreach (var proc in list)
        {
            var p = proc;
            if (p.IsExplorerWindow)
            {
                _lockingProcesses.Add(new UiRow($"资源管理器窗口 · {p.WindowTitle}", $"正在浏览：{p.ExecutablePath}",
                    Command("关闭窗口", async () =>
                    {
                        await FileLocksmith.TerminateLockingProcessAsync(p, allowElevation: false, LifetimeToken);
                        await CheckLocksAsync();
                        Window.ShowMessage("占用解锁", $"已关闭资源管理器窗口「{p.WindowTitle}」。", true);
                    }), showSubtext: true));
                continue;
            }
            var acts = new List<UiElement>();
            if (p.ExecutablePath.Length > 0 && File.Exists(p.ExecutablePath))
                acts.Add(new UiButton("", () => RevealPathInExplorer(p.ExecutablePath), "\uED25", ButtonStyle.Icon) { Tooltip = "定位程序文件" });
            var kill = Command("结束进程", async () =>
            {
                if (!await Window.Confirm("结束进程", $"要结束「{p.Name} (PID {p.ProcessId})」吗？", isDanger: true)) return;
                try { await FileLocksmith.TerminateLockingProcessAsync(p, allowElevation: true, LifetimeToken); }
                catch (Win32Exception w32) when (w32.NativeErrorCode == 1223) { return; }
                await CheckLocksAsync();
                Window.ShowMessage("占用解锁", $"已结束 {p.Name}。", true);
            });
            kill.Enabled = !p.IsCriticalSystemProcess;
            acts.Add(kill);
            _lockingProcesses.Add(new UiRow($"{p.Name} · PID {p.ProcessId}", p.ExecutablePath.Length > 0 ? p.ExecutablePath : "系统受保护进程",
                new UiInline(acts.ToArray()), showSubtext: true));
        }
        Window.Repaint();
    }

    private void DeactivateLocksmith()
    {
        _lockScanVersion++;
        _windowProbeCts?.Cancel();
        _lockingProcesses.Clear();
        _lockingProcesses.Add(new UiEmptyRow("可将无法删除或移动的文件、文件夹拖入此处，查询占用进程。"));
    }

    private void DisposeLocksmith()
    {
        _windowProbeCts?.Cancel();
        _windowProbeCts?.Dispose();
    }
}
