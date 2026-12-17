using System.Diagnostics;
using System.Drawing;
using SinE.Icons;
using SinE.Typography;
using STools.Ai;
using STools.Desktop.NativeUi;
using STools.Platform.Windows;

namespace STools.Desktop;

internal sealed partial class SearchWindow
{
    private bool AiPanelOpen { get; set; }
    private CancellationTokenSource? _aiRequest;
    private CancellationTokenSource? _aiRenderPending;
    internal Action<string> WriteAiClipboard { private get; set; } = static value => WindowsClipboard.SetText(value);
    private bool? _aiCopySucceeded;
    private bool _aiFailed;
    private int _aiSelectedCopyIdx;
    internal string _aiTitle = "";
    private string _aiSubtitle = "";
    private string _aiBodyText = "";
    private bool _aiStreaming;
    private bool _aiShowSources;
    internal AiAnswer? _aiAnswer;
    private IReadOnlyList<AiHistoryEntry>? _aiHistory;
    private readonly SmoothScroll _aiScroll = new();
    private readonly List<(RectangleF Rect, Action OnClick, string Label)> _aiHits = [];
    private int _aiHoverBtn = -1;

    private void CloseAiPanelState()
    {
        _aiRequest?.Cancel();
        _aiRequest?.Dispose();
        _aiRequest = null;
        _aiRenderPending = null;
        _aiCopySucceeded = null;
        _aiFailed = false;
        _aiSelectedCopyIdx = 0;
        _aiHoverBtn = -1;
        AiPanelOpen = false;
        _aiStreaming = false;
        _aiAnswer = null;
        _aiHistory = null;
        _aiTitle = "";
        _aiSubtitle = "";
        _aiBodyText = "";
        _aiScroll.Reset();
        _aiShowSources = false;
        _aiHits.Clear();
    }

    private void ReturnToResults()
    {
        CloseAiPanelState();
        QueueQuery(immediate: true);
        Render();
    }

    private string? SelectedAiCopyText()
    {
        if (_aiAnswer == null) return null;
        if (_aiAnswer.CopyItems.Count > 0)
        {
            int idx = Math.Clamp(_aiSelectedCopyIdx, 0, _aiAnswer.CopyItems.Count - 1);
            return _aiAnswer.CopyItems[idx].Text;
        }
        return string.IsNullOrWhiteSpace(_aiAnswer.Text) ? null : _aiAnswer.Text;
    }

    private void CopyAi(string text, bool close = true)
    {
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            WriteAiClipboard(text);
        }
        catch (Exception)
        {
            // The AI panel hides the search status line. Keep the answer and show the failure on the button.
            _aiCopySucceeded = false;
            Render();
            return;
        }

        _aiCopySucceeded = true;
        if (close) HideSearch(true);
        else Render();
    }

    private bool HandleAiKeyDown(int vk, bool ctrl, bool shift, bool alt)
    {
        if (alt && vk is >= '1' and <= '9')
        {
            int idx = vk - '1';
            if (_aiAnswer is { CopyItems.Count: > 0 } && idx < _aiAnswer.CopyItems.Count)
            {
                CopyAi(_aiAnswer.CopyItems[idx].Text);
                return true;
            }
            return false;
        }

        if (ctrl && vk == 'C')
        {
            if (SelectedAiCopyText() is { Length: > 0 } copy)
            {
                CopyAi(copy);
                return true;
            }
            return false;
        }

        if (vk == 0x0D && !alt) // Enter -> one-shot copy & close, or retry on error
        {
            if (SelectedAiCopyText() is { Length: > 0 } copy)
            {
                CopyAi(copy);
                return true;
            }
            if (_aiFailed && !_aiStreaming && _aiTitle.Length > 0 && _host.AiServices.Current(AiUse.Search) != null)
            {
                _ = SubmitAiAsync(_aiTitle);
                return true;
            }
            return true;
        }

        if (vk == 0x09 && !ctrl && !shift && !alt) // Tab -> fill selected short answer back into search box
        {
            if (SelectedAiCopyText() is { Length: > 0 } fill)
            {
                string single = fill.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim() ?? fill.Trim();
                CloseAiPanelState();
                _editor.Text = single;
                _editor.MoveCaretToEnd();
                Render();
                return true;
            }
            return true;
        }

        if (vk is 0x26 or 0x28) // Up / Down
        {
            if (_aiAnswer is { CopyItems.Count: > 1 } && _aiScroll.Current < 1f)
            {
                int next = _aiSelectedCopyIdx + (vk == 0x28 ? 1 : -1);
                if (next >= 0 && next < _aiAnswer.CopyItems.Count)
                {
                    _aiSelectedCopyIdx = next;
                    Render();
                    return true;
                }
            }
            HandleAiWheel(vk == 0x26 ? 120 : -120);
            return true;
        }

        if (vk is 0x21 or 0x22) // PgUp / PgDn
        {
            HandleAiWheel(vk == 0x21 ? 360 : -360);
            return true;
        }

        return false;
    }

    private async Task SubmitAiAsync(string question)
    {
        if (!_visible || _editor.IsComposing) return;
        question = question.Trim();
        if (question.Length is 0 or > 8192)
        {
            _status = "请输入有效问题";
            Render();
            return;
        }

        CloseAiPanelState();
        _queryCancel?.Cancel();
        _generation++;
        AiPanelOpen = true;
        _aiTitle = question;
        _aiScroll.Reset();
        var request = new CancellationTokenSource();
        _aiRequest = request;
        var token = request.Token;

        if (_host.AiServices.Current(AiUse.Search) is not { } profile)
        {
            _aiSubtitle = "随手搜";
            _aiBodyText = _host.AiServices.OfflineMode
                ? "已开启纯离线模式，随手搜已暂停。"
                : _host.AiServices.Selection(AiUse.Search) == Guid.Empty
                    ? "随手搜已停用。"
                    : "尚未配置随手搜使用的 AI 连接，可前往「设置 → AI 服务」添加。";
            Render();
            return;
        }

        _aiSubtitle = $"{profile.Name} · {profile.ModelFor(AiUse.Search)}";
        string pendingText = profile.Provider == AiProvider.Compatible ? "正在生成回答…" : "正在联网搜索…";
        _aiBodyText = pendingText;
        _aiStreaming = true;
        Render();

        var progress = new Progress<string>(text =>
        {
            if (_aiStreaming && ReferenceEquals(_aiRequest, request) && !token.IsCancellationRequested)
            {
                _aiBodyText = text;
                if (!ReferenceEquals(_aiRenderPending, request))
                {
                    _aiRenderPending = request;
                    _ = RenderAiProgressAsync(request);
                }
            }
        });

        try
        {
            var result = await _host.Ai.SearchAsync(question, progress, token);
            if (!ReferenceEquals(_aiRequest, request) || token.IsCancellationRequested || !_visible) return;
            _aiRenderPending = null;
            _aiStreaming = false;
            _aiFailed = false;
            _aiSelectedCopyIdx = 0;
            _aiAnswer = result;
            _aiBodyText = result.Text;
            _host.Dispatcher.BeginInvoke(Render);

            if (_host.Search.Settings.SaveAiHistory)
            {
                try { await Task.Run(() => _host.SearchHistory.Add(question, result, token), token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception)
                {
                    if (ReferenceEquals(_aiRequest, request) && _visible)
                    {
                        _aiSubtitle = "本次问答未能保存到本机历史";
                        _host.Dispatcher.BeginInvoke(Render);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (ReferenceEquals(_aiRequest, request) && _visible)
            {
                _aiRenderPending = null;
                _aiStreaming = false;
                if (_aiBodyText == pendingText) _aiBodyText = "已停止生成。";
                _host.Dispatcher.BeginInvoke(Render);
            }
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_aiRequest, request) && _visible)
            {
                _aiRenderPending = null;
                _aiStreaming = false;
                _aiFailed = true;
                _aiBodyText = AiClient.Describe(ex);
                _host.Dispatcher.BeginInvoke(Render);
            }
        }
    }

    private async Task RenderAiProgressAsync(CancellationTokenSource request)
    {
        await Task.Delay(50);
        if (!ReferenceEquals(_aiRenderPending, request)) return;
        _aiRenderPending = null;
        if (_visible && AiPanelOpen && _aiStreaming && ReferenceEquals(_aiRequest, request))
            Render();
    }

    private async Task OpenHistoryAsync()
    {
        if (!_visible || _editor.IsComposing) return;
        CloseAiPanelState();
        _queryCancel?.Cancel();
        AiPanelOpen = true;
        _aiTitle = "问答历史";
        _aiSubtitle = "本机保存的随手搜记录";
        _aiBodyText = "正在读取…";
        var request = new CancellationTokenSource();
        _aiRequest = request;
        Render();

        try
        {
            var entries = await Task.Run(_host.SearchHistory.Read, request.Token);
            if (!ReferenceEquals(_aiRequest, request) || !_visible) return;
            _aiHistory = entries;
            _aiBodyText = entries.Count == 0 ? "暂无本机问答记录。" : "";
            _host.Dispatcher.BeginInvoke(Render);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (ReferenceEquals(_aiRequest, request) && _visible)
            {
                _aiBodyText = ex.Message;
                _host.Dispatcher.BeginInvoke(Render);
            }
        }
    }

    private void PaintAiPanel(Graphics g, RectangleF area, float s, NativeTheme t)
    {
        _aiHits.Clear();
        float padX = 22f * s;
        float topBarH = 38f * s;

        // Top mini strip: < 返回结果 | right actions (0px SinE-Win)
        var backR = new RectangleF(MathF.Round(area.X + padX - 6f * s), MathF.Round(area.Y + 6f * s), MathF.Round(92f * s), MathF.Round(26f * s));
        int backIdx = _aiHits.Count;
        _aiHits.Add((backR, ReturnToResults, "返回结果"));
        if (_aiHoverBtn == backIdx)
            NativeDraw.FillRect(g, backR, t.BgSubtle);
        Color backFg = _aiHoverBtn == backIdx ? t.InkPrimary : t.InkSecondary;
        NativeDraw.DrawSineIcon(g, SineIconId.ChevronLeft, new RectangleF(backR.X + 4f * s, backR.Y, 16f * s, backR.Height), 12f, s, backFg);
        NativeDraw.DrawRoleText(g, "返回结果", new RectangleF(backR.X + 22f * s, backR.Y, backR.Width - 24f * s, backR.Height),
            SineTextRole.Caption, s, backFg, strong: _aiHoverBtn == backIdx, dark: t.Dark);

        float rx = area.Right - padX;
        if (_aiStreaming)
        {
            var stopR = new RectangleF(MathF.Round(rx - 76f * s), MathF.Round(area.Y + 6f * s), MathF.Round(76f * s), MathF.Round(26f * s));
            int sIdx = _aiHits.Count;
            _aiHits.Add((stopR, () => _aiRequest?.Cancel(), "停止生成"));
            NativeDraw.FillRect(g, stopR, _aiHoverBtn == sIdx ? t.BgSubtle : t.BgSurface);
            NativeDraw.StrokeInsetBox(g, stopR, 1, _aiHoverBtn == sIdx ? t.BorderStrong : t.BorderControl);
            NativeDraw.DrawRoleText(g, "停止生成", stopR, SineTextRole.Caption, s, t.InkPrimary, dark: t.Dark, hAlign: StringAlignment.Center);
        }
        else if (_aiAnswer != null || (_aiBodyText.Length > 0 && _aiHistory == null))
        {
            var histR = new RectangleF(MathF.Round(rx - 68f * s), MathF.Round(area.Y + 6f * s), MathF.Round(68f * s), MathF.Round(26f * s));
            int hIdx = _aiHits.Count;
            _aiHits.Add((histR, () => _ = OpenHistoryAsync(), "历史"));
            if (_aiHoverBtn == hIdx)
                NativeDraw.FillRect(g, histR, t.BgSubtle);
            NativeDraw.DrawRoleText(g, "问答历史", histR, SineTextRole.Caption, s, _aiHoverBtn == hIdx ? t.InkPrimary : t.InkSecondary, dark: t.Dark, hAlign: StringAlignment.Center);
            rx -= 76f * s;

            if (_aiAnswer != null)
            {
                bool hasChips = _aiAnswer.CopyItems.Count > 0;
                float copyW = MathF.Round((hasChips ? 76f : 92f) * s);
                var copyR = new RectangleF(MathF.Round(rx - copyW), MathF.Round(area.Y + 6f * s), copyW, MathF.Round(26f * s));
                int cIdx = _aiHits.Count;
                _aiHits.Add((copyR, () =>
                {
                    if (_aiAnswer != null) CopyAi(_aiAnswer.Text, close: false);
                }, "复制全文"));
                string label = _aiCopySucceeded switch
                {
                    true => "已复制",
                    false => "复制失败",
                    null => hasChips ? "复制全文" : "↵ 复制全文"
                };
                if (hasChips)
                {
                    if (_aiHoverBtn == cIdx)
                        NativeDraw.FillRect(g, copyR, t.BgSubtle);
                    NativeDraw.DrawRoleText(g, label, copyR, SineTextRole.Caption, s,
                        _aiCopySucceeded.HasValue || _aiHoverBtn == cIdx ? t.InkPrimary : t.InkSecondary, strong: _aiCopySucceeded.HasValue, dark: t.Dark, hAlign: StringAlignment.Center);
                }
                else
                {
                    NativeDraw.FillRect(g, copyR, _aiHoverBtn == cIdx ? t.BgSubtle : t.BgSurface);
                    NativeDraw.StrokeInsetBox(g, copyR, 1, _aiHoverBtn == cIdx ? t.BorderStrong : t.BorderControl);
                    NativeDraw.DrawRoleText(g, label, copyR, SineTextRole.Caption, s, t.InkPrimary, strong: _aiCopySucceeded.HasValue, dark: t.Dark, hAlign: StringAlignment.Center);
                }
            }
            else if (_aiFailed && _host.AiServices.Current(AiUse.Search) != null)
            {
                var retryR = new RectangleF(MathF.Round(rx - 68f * s), MathF.Round(area.Y + 6f * s), MathF.Round(68f * s), MathF.Round(26f * s));
                int rIdx = _aiHits.Count;
                string q = _aiTitle;
                _aiHits.Add((retryR, () => _ = SubmitAiAsync(q), "重试"));
                NativeDraw.FillRect(g, retryR, _aiHoverBtn == rIdx ? t.BgSubtle : t.BgSurface);
                NativeDraw.StrokeInsetBox(g, retryR, 1, _aiHoverBtn == rIdx ? t.BorderStrong : t.BorderControl);
                NativeDraw.DrawRoleText(g, "↵ 重试", retryR, SineTextRole.Caption, s, t.InkPrimary, dark: t.Dark, hAlign: StringAlignment.Center);
            }
            else if (_host.AiServices.Current(AiUse.Search) == null)
            {
                var cfgR = new RectangleF(MathF.Round(rx - 82f * s), MathF.Round(area.Y + 6f * s), MathF.Round(82f * s), MathF.Round(26f * s));
                int cfgIdx = _aiHits.Count;
                _aiHits.Add((cfgR, () => { HideSearch(false); _host.ShowMain("AiServices"); }, "AI 设置"));
                NativeDraw.FillRect(g, cfgR, _aiHoverBtn == cfgIdx ? t.BgSubtle : t.BgSurface);
                NativeDraw.StrokeInsetBox(g, cfgR, 1, _aiHoverBtn == cfgIdx ? t.BorderStrong : t.BorderControl);
                NativeDraw.DrawRoleText(g, "AI 设置", cfgR, SineTextRole.Caption, s, t.InkPrimary, dark: t.Dark, hAlign: StringAlignment.Center);
            }
        }

        // Scrollable content body
        var vp = new RectangleF(area.X + padX, area.Y + topBarH + 4f * s, area.Width - padX * 2f, area.Height - topBarH - 14f * s);

        void AddBodyHit(RectangleF bounds, Action onClick, string label)
        {
            var clipped = RectangleF.Intersect(vp, bounds);
            if (clipped.Width > 0 && clipped.Height > 0) _aiHits.Add((clipped, onClick, label));
        }

        float scrollPx = _aiScroll.Current * s;
        float totalContentH = 0f;
        NativeDraw.WithClip(g, vp, () =>
        {
            float y = vp.Y - scrollPx;
            NativeDraw.DrawText(g, _aiTitle, new RectangleF(vp.X, y, vp.Width, 24f * s), 15.5f * s, t.Ink, UiFontWeight.SemiBold);
            y += 24f * s;
            if (_aiSubtitle.Length > 0)
            {
                NativeDraw.DrawText(g, _aiSubtitle, new RectangleF(vp.X, y, vp.Width, 18f * s), 11.5f * s, t.Faint, UiFontWeight.Regular);
                y += 24f * s;
            }

            if (_aiHistory != null && _aiHistory.Count > 0)
            {
                foreach (var entry in _aiHistory)
                {
                    var cap = entry;
                    var rr = new RectangleF(vp.X, y, vp.Width, 40f * s);
                    if (rr.Bottom >= vp.Y && rr.Y <= vp.Bottom)
                    {
                        int idx = _aiHits.Count;
                        AddBodyHit(rr, () =>
                        {
                            _aiCopySucceeded = null;
                            _aiFailed = false;
                            _aiSelectedCopyIdx = 0;
                            _aiHistory = null;
                            _aiTitle = cap.Question;
                            _aiSubtitle = cap.CompletedAt.ToLocalTime().ToString("g");
                            _aiAnswer = cap.Answer;
                            _aiBodyText = cap.Answer.Text;
                            _aiScroll.Reset();
                            Render();
                        }, cap.Question);
                        if (_aiHoverBtn == idx) NativeDraw.FillRect(g, rr, t.BgSubtle);
                        NativeDraw.DrawRoleText(g, cap.Question, new RectangleF(rr.X + 6f * s, rr.Y, rr.Width - 130f * s, rr.Height), SineTextRole.Control, s, t.InkPrimary, dark: t.Dark);
                        NativeDraw.DrawRoleText(g, cap.CompletedAt.ToLocalTime().ToString("MM-dd HH:mm"), new RectangleF(rr.Right - 120f * s, rr.Y, 114f * s, rr.Height),
                            SineTextRole.Micro, s, t.InkTertiary, dark: t.Dark, hAlign: StringAlignment.Far);
                        NativeDraw.DrawHairlineH(g, rr.X, rr.Bottom - 1f, rr.Width, t.BorderSubtle);
                    }
                    y += 40f * s;
                }
            }
            else if (_aiBodyText.Length > 0)
            {
                // One-shot copyable answer items right at the top: press Enter or click to copy & close immediately.
                if (_aiAnswer is { CopyItems.Count: > 0 })
                {
                    int selCopy = Math.Clamp(_aiSelectedCopyIdx, 0, _aiAnswer.CopyItems.Count - 1);
                    bool multi = _aiAnswer.CopyItems.Count > 1;
                    float rowH = 38f * s;
                    for (int i = 0; i < _aiAnswer.CopyItems.Count; i++)
                    {
                        var item = _aiAnswer.CopyItems[i];
                        var rr = new RectangleF(vp.X, y, vp.Width, rowH);
                        if (rr.Bottom >= vp.Y && rr.Y <= vp.Bottom)
                        {
                            int hitIdx = _aiHits.Count;
                            string copyVal = item.Text;
                            AddBodyHit(rr, () => CopyAi(copyVal), item.Text);

                            bool sel = i == selCopy;
                            bool hov = _aiHoverBtn == hitIdx;
                            if (sel)
                            {
                                NativeDraw.FillRect(g, rr, t.BgSubtle);
                                NativeDraw.FillRect(g, new RectangleF(rr.X, rr.Y + 6f * s, MathF.Max(2f, MathF.Round(3f * s)), rowH - 12f * s), t.AccentFill);
                            }
                            else if (hov)
                            {
                                NativeDraw.FillRect(g, rr, t.BgSubtle);
                            }

                            float tx = rr.X + 14f * s;
                            if (multi && i < 9)
                            {
                                NativeDraw.DrawText(g, (i + 1).ToString(), new RectangleF(tx, rr.Y, 16f * s, rowH),
                                    11f * s, sel ? t.Muted : t.Faint, UiFontWeight.Medium, hAlign: StringAlignment.Center, mono: true);
                                tx += 22f * s;
                            }

                            float actionW = sel ? 56f * s : 46f * s;
                            float contentW = Math.Max(1f, rr.Right - tx - actionW - 14f * s);
                            bool hasLabel = item.Label.Length > 0 && !item.Label.Equals(item.Text, StringComparison.OrdinalIgnoreCase);
                            float valueW = hasLabel ? contentW * 0.68f : contentW;

                            NativeDraw.DrawText(g, item.Text, new RectangleF(tx, rr.Y, valueW, rowH),
                                14f * s, sel ? t.Ink : t.InkSoft, sel ? UiFontWeight.SemiBold : UiFontWeight.Regular);
                            if (hasLabel)
                            {
                                NativeDraw.DrawText(g, item.Label, new RectangleF(tx + valueW + 8f * s, rr.Y, contentW - valueW - 8f * s, rowH),
                                    12f * s, t.Muted, UiFontWeight.Regular);
                            }

                            NativeDraw.DrawText(g, sel ? "↵ 复制" : "复制", new RectangleF(rr.Right - actionW - 10f * s, rr.Y, actionW, rowH),
                                11.5f * s, sel ? t.Ink : t.Faint, sel ? UiFontWeight.SemiBold : UiFontWeight.Regular, hAlign: StringAlignment.Far);
                        }
                        y += rowH + 2f * s;
                    }
                    y += 6f * s;
                    NativeDraw.DrawLine(g, vp.X, y, vp.Right, y, t.Divider, 1f);
                    y += 12f * s;
                }

                string displayBody = FormatDisplayBody(_aiBodyText);
                var bodySz = NativeDraw.MeasureText(g, displayBody, 13.5f * s, UiFontWeight.Regular, maxWidth: vp.Width, singleLine: false, lineHeightFactor: 1.54f);
                float bh = Math.Max(24f * s, bodySz.Height + 6f * s);
                NativeDraw.DrawText(g, displayBody, new RectangleF(vp.X, y, vp.Width, bh), 13.5f * s, t.InkSoft, UiFontWeight.Regular,
                    vAlign: StringAlignment.Near, singleLine: false, ellipsis: false, lineHeightFactor: 1.54f);
                y += bh + 12f * s;

                if (_aiAnswer is { Sources.Count: > 0 })
                {
                    var validSources = _aiAnswer.Sources.Where(src => AiSource.WebAddress(src.Url) != null).ToList();
                    if (validSources.Count > 0)
                    {
                        var srcToggleR = new RectangleF(vp.X, y, 168f * s, 26f * s);
                        int srcIdx = _aiHits.Count;
                        AddBodyHit(srcToggleR, () => { _aiShowSources = !_aiShowSources; Render(); }, "来源");
                        NativeDraw.DrawText(g, _aiShowSources ? $"收起网页来源（{validSources.Count}）" : $"查看网页来源（{validSources.Count}）",
                            srcToggleR, 12f * s, _aiHoverBtn == srcIdx ? t.Ink : t.Muted, UiFontWeight.Medium);
                        y += 28f * s;

                        if (_aiShowSources)
                        {
                            foreach (var src in validSources)
                            {
                                var url = AiSource.WebAddress(src.Url)!;
                                var lr = new RectangleF(vp.X, y, vp.Width, 24f * s);
                                AddBodyHit(lr, () =>
                                {
                                    try { Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }); } catch { }
                                }, src.Title);
                                NativeDraw.DrawText(g, src.Title, lr, 12f * s, t.Muted, UiFontWeight.Regular);
                                y += 24f * s;
                            }
                        }
                    }
                }
            }

            totalContentH = y - (vp.Y - scrollPx);
        });

        float maxLogScroll = Math.Max(0f, (totalContentH - vp.Height + 8f * s) / s);
        float prevScroll = _aiScroll.Current;
        _aiScroll.Clamp(maxLogScroll);
        if (prevScroll - _aiScroll.Current > 0.5f)
        {
            PaintAiPanel(g, area, s, t);
            return;
        }

        if (_aiScroll.Max > 1f)
        {
            float maxPx = _aiScroll.Max * s;
            float ratio = vp.Height / (vp.Height + maxPx);
            float th = Math.Max(24f * s, vp.Height * ratio);
            float ty = vp.Y + (_aiScroll.Current / _aiScroll.Max) * (vp.Height - th);
            NativeDraw.FillRect(g, new RectangleF(MathF.Round(area.Right - 5.5f * s), MathF.Round(ty), MathF.Max(2f, MathF.Round(3f * s)), MathF.Round(th)), t.BorderStrong);
        }
    }

    private static string FormatDisplayBody(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('`') < 0 || text.Contains("```", StringComparison.Ordinal))
            return text;
        return System.Text.RegularExpressions.Regex.Replace(text, @"`([^`\r\n]{1,120})`", "$1");
    }

    private void HandleAiMouseMove(int mx, int my)
    {
        int found = -1;
        for (int i = 0; i < _aiHits.Count; i++)
            if (_aiHits[i].Rect.Contains(mx, my)) { found = i; break; }
        if (found != _aiHoverBtn) { _aiHoverBtn = found; Render(); }
    }

    private void HandleAiClick(int mx, int my)
    {
        for (int i = 0; i < _aiHits.Count; i++)
        {
            if (_aiHits[i].Rect.Contains(mx, my))
            {
                _aiHits[i].OnClick();
                return;
            }
        }
    }

    private void HandleAiWheel(int delta)
    {
        if (_aiScroll.Max <= 0.5f) return;
        if (_aiScroll.AddWheelDelta(delta, 72f))
        {
            _aiScroll.Step(Stopwatch.GetTimestamp());
            Render();
            if (_aiScroll.IsAnimating) StartAnimTimer();
        }
    }
}
