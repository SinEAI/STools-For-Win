using STools.Desktop.NativeUi;
using STools.Features.ClipboardHistory;

namespace STools.Desktop.Ui;

internal sealed class ClipboardPage : ToolPage
{
    private readonly UiToggle _pauseToggle;
    private readonly UiEmptyRow _readFailedRow;
    private readonly UiStack _pinnedList = new();
    private readonly UiText _excludedSummary = new("", 13f, muted: true) { Wrap = false };
    private readonly UiText _historySummary = new("", 13f, muted: true) { Wrap = false };
    private readonly UiText _pinnedCount = new("", 13f, muted: true) { Wrap = false };
    private bool _syncingPause;

    public ClipboardPage(AppHost host, MainWindow window)
        : base(host, window, "剪贴板历史", "自动记录文本、图片与文件，支持全文预览与固定短语。", "ClipboardHistory",
            backLabel: "工具", onBack: () => window.Navigate("Home"))
    {
        AddShortcutLink();
        var retryClip = new UiButton("重试读取", () =>
        {
            if (host.Clipboard.TryReloadSettings())
            {
                Window.ShowMessage("剪贴板历史", "已重新读取 ClipboardHistory.json。", true);
                Window.RebindAfterSettingsRecovery();
            }
            else Window.ShowMessage("剪贴板历史", "仍无法读取 ClipboardHistory.json，请检查文件或选择备份并重置。");
        });
        var resetClip = Command("备份并重置", async () =>
        {
            if (!await Window.Confirm("备份并重置剪贴板设置", "将备份原 ClipboardHistory.json（.bak）并恢复默认排除规则。是否继续？", isDanger: true)) return;
            if (host.Clipboard.BackupAndResetSettings())
            {
                Window.ShowMessage("剪贴板历史", "已备份原文件并重置剪贴板设置。", true);
                Window.RebindAfterSettingsRecovery();
            }
            else Window.ShowMessage("剪贴板历史", "无法写入 ClipboardHistory.json，请检查设置目录权限。");
        });
        _readFailedRow = new UiEmptyRow("排除规则读取失败，已暂停记录和向外同步（原文件未覆盖）。", new UiInline(retryClip, resetClip))
        {
            Visible = host.Clipboard.SettingsReadFailed
        };
        Root.Add(_readFailedRow);
        var s = host.Clipboard.Settings;

        _pauseToggle = new UiToggle(host.Clipboard.IsPaused, on =>
        {
            if (_syncingPause) return;
            host.Clipboard.SetPaused(on);
        });
        Row("暂停记录新内容", "保留已有历史与固定短语。", _pauseToggle);
        Row("选中后自动粘贴", "按 Enter、双击或 Alt+1~9 直接粘贴；Ctrl+C 仅复制。",
            BoundToggle(() => s.AutoPasteOnSelect, on => { s.AutoPasteOnSelect = on; host.Clipboard.SaveSettings(); }));
        Row("去除网页版权声明", "自动清理网页正文末尾的来源与版权文本。",
            BoundToggle(() => s.StripWebCopyTails, on => { s.StripWebCopyTails = on; host.Clipboard.SaveSettings(); }));
        Row("最大保留条数", "超限时清理最早的未固定条目（图片上限 30 张 / 80 MB）。",
            BoundNumber(() => s.MaxEntries, 20, 1000, 20, v => { s.MaxEntries = v; host.Clipboard.SaveSettings(); }));
        var editExcludedBtn = Command("编辑…", EditExcludedAsync);
        editExcludedBtn.FixedWidth = 84f;
        Row("排除应用", "指定应用内复制的内容不记录、不同步。",
            new UiInline(_excludedSummary, editExcludedBtn));
        var clearUnpinnedBtn = Command("清空", async () =>
        {
            if (await Window.Confirm("清空未固定记录", "确定要清除所有未固定的历史记录与图片缓存吗？已固定的常用短语不会受影响。", isDanger: true))
            {
                if (host.Clipboard.ClearUnpinned())
                    Window.ShowMessage("剪贴板历史", "已清空未固定记录。", true);
                else
                    Window.ShowMessage("剪贴板历史", "未能清空磁盘上的记录或图片缓存，请检查目录权限或文件占用后重试。");
                RenderState();
            }
        });
        clearUnpinnedBtn.FixedWidth = 84f;
        Row("未固定记录", "清除未固定历史与图片缓存。",
            new UiInline(_historySummary, clearUnpinnedBtn));

        Root.Add(new UiSection("固定短语", new UiInline(_pinnedCount, Command("添加…", AddPinnedAsync, "\uE710", ButtonStyle.Primary))));
        Root.Add(_pinnedList);

        Action onChanged = () => Host.Dispatcher.BeginInvoke(RenderState);
        host.Clipboard.Changed += onChanged;
        Cleanup.Add(() => host.Clipboard.Changed -= onChanged);
        RenderState();
    }

    private async Task AddPinnedAsync()
    {
        var body = new UiStack { Spacing = 10f };
        var labelBox = new UiTextBox("", "备注（如：发票税号、常用地址）");
        var contentBox = new UiTextBox("", "短语正文", multiLine: true, height: 130f);
        var err = new UiText("", 12f) { Error = true, Visible = false };
        body.Add(labelBox).Add(contentBox).Add(err);

        bool ok = await NativeModalDialog.ShowAsync(Window.Handle, "添加固定短语", body, "添加", "取消", () =>
        {
            try { Host.Clipboard.AddOrUpdateSnippet(contentBox.Text, labelBox.Text, pinned: true); return true; }
            catch (Exception ex) { err.Text = ex.Message; err.Visible = true; return false; }
        });
        if (ok) { RenderState(); Window.ShowMessage("剪贴板历史", "已添加固定短语。", true); }
    }

    private async Task EditPinnedAsync(ClipboardEntry item)
    {
        var body = new UiStack { Spacing = 10f };
        var labelBox = new UiTextBox(item.Label, "备注（留空可清除）");
        body.Add(labelBox);
        UiTextBox? contentBox = null;
        if (item.IsText)
        {
            contentBox = new UiTextBox(item.Text, "短语正文", multiLine: true, height: 130f);
            body.Add(contentBox);
        }
        var err = new UiText("", 12f) { Error = true, Visible = false };
        body.Add(err);

        bool ok = await NativeModalDialog.ShowAsync(Window.Handle, item.IsText ? "编辑固定短语" : "编辑备注", body, "保存", "取消", () =>
        {
            try { Host.Clipboard.EditEntry(item.Id, contentBox?.Text ?? item.Text, labelBox.Text, pinned: true); return true; }
            catch (Exception ex) { err.Text = ex.Message; err.Visible = true; return false; }
        });
        if (ok) { RenderState(); Window.ShowMessage("剪贴板历史", "已保存修改。", true); }
    }

    private async Task EditExcludedAsync()
    {
        var s = Host.Clipboard.Settings;
        var body = new UiStack { Spacing = 8f };
        var box = new UiTextBox(string.Join("\n", s.ExcludedProcesses), "每行输入一个进程名称（不含 .exe），例如 KeePass", multiLine: true, height: 180f);
        body.Add(box);

        if (await NativeModalDialog.ShowAsync(Window.Handle, "排除应用", body, "保存", "取消"))
        {
            Save(() =>
            {
                s.ExcludedProcesses = box.Text
                    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                Host.Clipboard.SaveSettings();
                RenderState();
                Window.ShowMessage("剪贴板历史", "排除应用列表已保存。", true);
            });
        }
    }

    private void RenderState()
    {
        _readFailedRow.Visible = Host.Clipboard.SettingsReadFailed;
        _syncingPause = true;
        try { _pauseToggle.IsOn = Host.Clipboard.IsPaused; }
        finally { _syncingPause = false; }

        _excludedSummary.Text = Host.Clipboard.Settings.ExcludedProcesses.Count == 0
            ? "未设置" : $"{Host.Clipboard.Settings.ExcludedProcesses.Count} 项";

        var stats = Host.Clipboard.GetStats();
        if (stats.UnpinnedCount == 0) _historySummary.Text = "暂无";
        else if (stats.UnpinnedImageCount > 0)
        {
            string imgSize = stats.UnpinnedImageBytes >= 1024 * 1024
                ? $"{stats.UnpinnedImageBytes / 1048576.0:0.#} MB"
                : $"{Math.Max(1, stats.UnpinnedImageBytes / 1024)} KB";
            _historySummary.Text = $"{stats.UnpinnedCount} 条（含 {stats.UnpinnedImageCount} 张图 · {imgSize}）";
        }
        else _historySummary.Text = $"{stats.UnpinnedCount} 条";

        _pinnedList.Clear();
        var pinned = Host.Clipboard.Query(pinnedOnly: true);
        _pinnedCount.Text = pinned.Count == 0 ? "暂无" : $"{pinned.Count} 条";
        if (pinned.Count == 0)
        {
            _pinnedList.Add(new UiEmptyRow("暂无固定短语，可点击上方「添加…」创建，或在剪贴板窗口中按 Ctrl+P 固定。"));
        }
        else
        {
            foreach (var item in pinned)
            {
                var cur = item;
                var copy = new UiButton("复制", () => Save(() => { Host.Clipboard.ActivateEntry(cur); Window.ShowMessage("已复制", cur.Preview, true); }));
                var edit = Command("编辑", () => EditPinnedAsync(cur));
                var remove = new UiButton("移除", () => { Host.Clipboard.Remove(cur.Id); RenderState(); });
                _pinnedList.Add(new UiRow(
                    cur.Label.Length > 0 ? cur.Label : cur.Preview,
                    cur.Label.Length > 0 ? cur.Preview : (cur.IsImage ? cur.FormattedImageSize : ""),
                    new UiInline(copy, edit, remove),
                    showSubtext: cur.Label.Length > 0 || cur.IsImage));
            }
        }
        Window.Repaint();
    }
}
