using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using SinE.Icons;
using SinE.Typography;
using STools.Ai;
using STools.Desktop.NativeUi;
using STools.Features.Search;
using STools.Platform.Windows;

namespace STools.Desktop;

internal sealed class SearchRow
{
    public string Id { get; init; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public string? SubtitleOverride { get; set; }
    public string Subtitle => SubtitleOverride ?? (IsAi ? Detail :
        Result?.Kind is ResultKind.File or ResultKind.Folder ? Path.GetDirectoryName(Detail) ?? Detail : "");
    public string Kind { get; set; } = "";
    public SearchResult? Result { get; init; }
    public string? ToolKey { get; init; }
    public string? ActionId { get; init; }
    public bool IsAi { get; set; }
    public string? CopyText { get; set; }
    public string? TabFillText { get; set; }
    public string? PendingTranslateSource { get; init; }
    public string? TargetLanguage { get; init; }
    public string? DirectOpenTarget { get; init; }
}

/// <summary>
/// 「一线」极简原生自绘搜索弹窗：
/// 空态仅一条 54px 素净横条，打字顺轴展开纯文字结果流（纯字重高亮、无图标方框与多余装饰），
/// Tab 隐式切换分类仅右端淡显当前分类名；关闭即彻底销毁窗口与缓冲（0 MB 残留）。
/// </summary>
internal sealed partial class SearchWindow : IDisposable
{
    private const string ClassName = "SinE.STools.SearchLine.v6";
    private const nuint CaretTimerId = 1;
    private const nuint AnimTimerId = 2;
    private const long StaleQueryResetMs = 20_000;
    private static bool _registered;
    private static SearchWindow? _active;

    // Preserved lightly across short close/reopen (< 20s) without keeping any HWND or bitmap alive!
    private static string _savedQuery = "";
    private static int _savedFilterIdx;
    private static long _lastClosedTick;

    private static readonly string[] FilterIds = ["all", "apps", "files", "folders", "settings", "tools"];
    private static readonly string[] FilterLabels = ["全部", "应用", "文件", "目录", "设置", "工具"];

    private readonly AppHost _host;
    internal readonly ImeTextInput _editor = new() { Placeholder = "搜索应用、文件、算式，或翻译与提问" };
    internal readonly List<SearchRow> _rows = [];
    private CancellationTokenSource? _queryCancel;

    private nint _hwnd;
    internal LayeredDib? _dib;
    private float _scale = 1f;
    private int _screenX, _screenY, _winW;
    private int _maxSurfaceHeight = int.MaxValue;
    private float _barWidth = BarWidth;
    private float _aiBodyHeight = DefaultAiBodyHeight;
    private int _visibleRows = MaxVisibleRows;
    private RectangleF _editorRect, _filterRect, _filterClearRect, _askRect;
    private bool _filterHovered;
    private int _selected;
    private int _hover = -1;
    private readonly SmoothScroll _listScroll = new();
    private readonly SmoothValue _animBodyHeight = new(HeaderH, 0.35f);
    private readonly SmoothValue _selTrackY = new(0f, 0.25f);
    private readonly SmoothValue _enterProgress = new(1f, 0.005f);
    private bool _animTimerRunning;
    private int _filterIdx;
    private int _generation;
    internal string _displayedQuery = "";
    internal string _displayedFilter = "";
    private string _status = "";
    private string _inlineMathText = "";
    private bool _navigated;
    private bool _finalResults;
    private bool _opening;
    private Task? _translationInFlight;
    private SearchIntent _intent = new("", "all");
    private bool _menuOpen;
    private bool _visible;
    private bool _activating;
    private bool _tracking;
    private bool _caretOn = true;
    private nint _previousFg;
    private PopupOutsideClickMonitor? _outsideClickMonitor;

    private const float ShadowPad = 24f;
    private const float BarWidth = 640f;
    private const float HeaderH = 54f;
    private const float RowH = 44f;
    private const int MaxVisibleRows = 8;
    private const float DefaultAiBodyHeight = 340f;

    public bool IsVisible => _visible;
    internal nint Handle => _hwnd;
    internal string CurrentQueryText => _editor.Text;
    internal string CurrentInlineMath => _inlineMathText;
    internal int CurrentFilterIndex => _filterIdx;
    internal int RowCount => _rows.Count;
    internal bool IsAiPanelOpen => AiPanelOpen;
    internal float LastScale => _scale;
    internal int LogicalBarWidth => (int)_barWidth;
    internal int LogicalShadowPad => (int)ShadowPad;
    internal float CurrentBodyHeightLogical => ComputeBodyHeightLogical();
    internal RectangleF FilterChipBoundsLogical => _filterRect.IsEmpty
        ? RectangleF.Empty
        : new RectangleF(_filterRect.X / _scale, _filterRect.Y / _scale, _filterRect.Width / _scale, _filterRect.Height / _scale);
    private string SelectedFilter => FilterIds[Math.Clamp(_filterIdx, 0, FilterIds.Length - 1)];
    private bool ResultsAreCurrent => _displayedQuery == _editor.LiveText && _displayedFilter == SelectedFilter;

    public SearchWindow(AppHost host)
    {
        _host = host;
        _editor.TextChanged += OnQueryTextChanged;
    }

    public void ShowSearch()
    {
        if (_visible)
        {
            HideSearch(true);
            return;
        }

        EnsureClass();
        _previousFg = DesktopCapture.Foreground();
        _host.SyncThemeState();
        _visible = true;
        _navigated = false;
        _menuOpen = false;
        _hover = -1;
        _filterHovered = false;
        _listScroll.Reset();
        _selected = 0;
        _displayedQuery = "";
        _displayedFilter = "";
        _status = "";
        CloseAiPanelState();

        bool stale = _lastClosedTick > 0 && Environment.TickCount64 - _lastClosedTick >= StaleQueryResetMs;
        if (stale)
        {
            _savedQuery = "";
            _savedFilterIdx = 0;
        }
        _filterIdx = Math.Clamp(_savedFilterIdx, 0, FilterIds.Length - 1);
        _editor.SetTextSilent(_savedQuery);
        if (_savedQuery.Length > 0) _editor.SelectAll();
        _intent = SearchIntent.Parse(_editor.LiveText, SelectedFilter);
        UpdateInlineMath();

        _scale = DesktopCapture.GetDpiForMonitorOfWindow(_previousFg) / 96f;
        LayoutForWorkArea(DesktopCapture.WorkAreaForWindow(_previousFg));
        int initialHeight = SurfaceHeight();

        _hwnd = Win32.CreateWindowExW(
            Win32.WS_EX_LAYERED | Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW,
            ClassName, "STools 搜索",
            Win32.WS_POPUP,
            _screenX, _screenY, _winW, initialHeight,
            0, 0, Win32.GetModuleHandleW(null), 0);
        if (_hwnd == 0)
        {
            _visible = false;
            return;
        }

        _active = this;
        uint windowDpi = Win32.GetDpiForWindow(_hwnd);
        if (windowDpi > 0 && windowDpi / 96f != _scale)
        {
            _scale = windowDpi / 96f;
            LayoutForWorkArea(DesktopCapture.WorkAreaForWindow(_hwnd));
            initialHeight = SurfaceHeight();
        }
        _animBodyHeight.JumpTo(ComputeBodyHeightLogical());
        _selTrackY.JumpTo(0f);
        _enterProgress.JumpTo(0.05f);
        _enterProgress.AnimateTo(1f, stiffness: 34f);
        _dib = new LayeredDib(_winW, initialHeight);
        _caretOn = true;
        Win32.SetTimer(_hwnd, CaretTimerId, 520, 0);

        if (_editor.Text.Length > 0 || _filterIdx != 0)
            QueueQuery(immediate: true);
        else
            _rows.Clear();

        Render();
        StartAnimTimer();
        _activating = true;
        try
        {
            Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
            Win32.ForceForeground(_hwnd);
        }
        finally
        {
            _activating = false;
        }
        _editor.UpdateImeWindowPosition(_hwnd);
        _outsideClickMonitor?.Dispose();
        _outsideClickMonitor = new PopupOutsideClickMonitor(_host.Dispatcher, HandleOutsideMouseDown);
    }

    internal RectangleF CardClientBoundsPx()
    {
        float s = _scale;
        float bodyH = Math.Max(HeaderH, Math.Max(_animBodyHeight.Current, ComputeBodyHeightLogical()));
        return new RectangleF(ShadowPad * s, ShadowPad * s, _barWidth * s, bodyH * s);
    }

    internal bool ContainsCardScreenPoint(Point screenPt)
    {
        if (!_visible || _hwnd == 0 || !Win32.GetWindowRect(_hwnd, out var wr)) return false;
        return CardClientBoundsPx().Contains(screenPt.X - wr.Left, screenPt.Y - wr.Top);
    }

    internal void HandleOutsideMouseDown(Point screenPt)
    {
        if (!_visible || _hwnd == 0) return;
        if (NativeDropdownMenu.ActiveMenu is { } menu)
        {
            if (menu.ContainsScreenPoint(screenPt)) return;
            if (ContainsCardScreenPoint(screenPt))
            {
                NativeDropdownMenu.CloseActive();
                return;
            }
            NativeDropdownMenu.CloseActive();
            HideSearch(false);
            return;
        }
        if (ContainsCardScreenPoint(screenPt)) return;
        if (_editor.IsComposing && Win32.IsImeWindowAtPoint(screenPt)) return;
        HideSearch(false);
    }

    private void RefocusAfterMenuClose()
    {
        if (!_visible || _hwnd == 0) return;
        _activating = true;
        try { Win32.ForceForeground(_hwnd); }
        finally { _activating = false; }
    }

    public bool HideSearch(bool restoreFocus)
    {
        if (!_visible) return false;
        _visible = false;
        _outsideClickMonitor?.Dispose();
        _outsideClickMonitor = null;
        _savedQuery = _editor.Text;
        _savedFilterIdx = _filterIdx;
        _lastClosedTick = Environment.TickCount64;

        NativeDropdownMenu.CloseActive();
        CloseAiPanelState();
        _menuOpen = false;
        _tracking = false;
        _editor.OnMouseUp();
        _queryCancel?.Cancel();
        _queryCancel?.Dispose();
        _queryCancel = null;
        _generation++;
        _rows.Clear();

        if (_hwnd != 0)
        {
            Win32.KillTimer(_hwnd, CaretTimerId);
            StopAnimTimer();
            nint h = _hwnd;
            _hwnd = 0;
            if (ReferenceEquals(_active, this)) _active = null;
            NativeModalDialog.CloseOwnedBy(h);
            Win32.DestroyWindow(h);
        }
        _dib?.Dispose();
        _dib = null;

        _host.Tools.Hub.RecordPopupHidden();
        if (restoreFocus && _previousFg != 0 && !DesktopCapture.IsCurrentProcessWindow(_previousFg))
            DesktopCapture.RestoreForeground(_previousFg);

        _host.ScheduleIdleTrim();
        return true;
    }

    public void Close() => HideSearch(false);
    public void Dispose() => Close();

    private void OnQueryTextChanged()
    {
        _navigated = false;
        _translationInFlight = null;
        _finalResults = false;
        _intent = SearchIntent.Parse(_editor.LiveText, SelectedFilter, _editor.IsComposing);
        // A keystroke updates the question. It does not evict the answer already on screen.
        _displayedQuery = "";
        _displayedFilter = "";
        _status = "";
        UpdateInlineMath();
        if (AiPanelOpen) CloseAiPanelState();

        if (_editor.LiveText.Length == 0 && _filterIdx == 0)
        {
            _queryCancel?.Cancel();
            _generation++;
            _rows.Clear();
            _listScroll.Reset();
            _selected = 0;
            _hover = -1;
            _displayedQuery = "";
            _displayedFilter = "all";
            _status = "";
            Render();
            return;
        }

        // Pre-populate inline calculation row synchronously (0ms) so fast Enter/Tab never races debounce
        if (TryEvaluateIntentCalc(out var calc))
        {
            _rows.Clear();
            _rows.Insert(0, CalcRow(calc!));
            _finalResults = true;
            _displayedQuery = _editor.Text;
            _displayedFilter = SelectedFilter;
            _selected = 0;
        }

        QueueQuery();
        Render();
    }

    private bool TryEvaluateIntentCalc(out CalculatorResult? calc)
    {
        calc = null;
        if (_editor.IsComposing || !_host.Search.Settings.EnableInlineCalculator) return false;
        if (_intent.Action == InputAction.Calculate)
            return InlineCalculator.TryEvaluate("=" + _intent.Subject, out calc);
        if (_filterIdx == 0 && _intent.Action == InputAction.Local)
            return InlineCalculator.TryEvaluate(_editor.Text, out calc);
        return false;
    }

    private static SearchRow CalcRow(CalculatorResult calc) => new()
    {
        Id = "inline:calc",
        Title = calc.DisplayValue,
        Detail = calc.Expression,
        SubtitleOverride = calc.Subtitle,
        Kind = "计算",
        CopyText = calc.CopyValue,
        TabFillText = calc.CopyValue
    };

    private void UpdateInlineMath()
    {
        _inlineMathText = TryEvaluateIntentCalc(out var calc) ? "= " + calc!.DisplayValue : "";
    }

    private void QueueQuery(bool immediate = false, bool preserve = false)
    {
        _queryCancel?.Cancel();
        _queryCancel?.Dispose();
        var cts = new CancellationTokenSource();
        _queryCancel = cts;
        _ = QueryAsync(++_generation, cts.Token, immediate, preserve);
    }

    private TextTranslateMode CurrentTranslateMode() => _host.Search.Settings.InlineTranslateProvider switch
    {
        "ai" => TextTranslateMode.Ai,
        "off" => TextTranslateMode.Off,
        _ => TextTranslateMode.Bing
    };

    private async Task QueryAsync(int generation, CancellationToken ct, bool immediate, bool preserve, bool forActivation = false)
    {
        try
        {
            if (!immediate) await Task.Delay(32, ct);
            if (ct.IsCancellationRequested || generation != _generation || !_visible) return;

            string text = _editor.LiveText;
            string selectedFilter = SelectedFilter;
            var intent = _intent;
            string filter = intent.Filter;
            string subject = intent.Subject;
            bool composing = _editor.IsComposing;
            DirectTargetMatch? direct = null;
            if (!composing && filter == "all" && intent.Action == InputAction.Local)
            {
                if (QuickSearchRouting.IsLocalAddress(subject) || subject.StartsWith('%') || subject.StartsWith('~'))
                    direct = await Task.Run(() => DirectTargetRouting.TryResolve(subject, out var target) ? target : null, ct);
                else if (DirectTargetRouting.TryResolve(subject, out var address)) direct = address;
            }
            bool infer = !composing && filter == "all" && !intent.Literal && !intent.LocalRequest;

            void Apply(List<SearchResult> items, bool complete)
            {
                if (ct.IsCancellationRequested || generation != _generation || !_visible || AiPanelOpen) return;

                bool hasStrongLocal = false;
                var rows = intent.Action == InputAction.Local ? BuildUnifiedRows(subject, filter, items, out hasStrongLocal) : [];

                if (complete && direct != null &&
                    (direct.IsUrl || _host.Search.CanShowPath(direct.Target, direct.IsDirectory)))
                {
                    int insertAt = direct.PreferTop || !hasStrongLocal ? 0 : Math.Min(rows.Count, 1);
                    if (!direct.IsUrl)
                    {
                        var resultKind = direct.IsDirectory ? ResultKind.Folder : ResultKind.File;
                        rows.Insert(insertAt, new SearchRow
                        {
                            Id = SearchResult.CreateId(resultKind, direct.Target),
                            Title = direct.DisplayTitle,
                            Detail = direct.Target,
                            SubtitleOverride = direct.Subtitle,
                            Kind = direct.IsDirectory ? "目录" : "文件",
                            Result = new SearchResult
                            {
                                Id = SearchResult.CreateId(resultKind, direct.Target),
                                Name = direct.DisplayTitle,
                                Path = direct.Target,
                                Kind = resultKind
                            }
                        });
                    }
                    else
                    {
                        rows.Insert(insertAt, new SearchRow
                        {
                            Id = "direct:url:" + direct.Target,
                            Title = direct.DisplayTitle,
                            Detail = direct.Target,
                            SubtitleOverride = direct.Subtitle,
                            Kind = "网页",
                            DirectOpenTarget = direct.Target
                        });
                    }
                }

                if (infer && intent.Action == InputAction.Local && _host.Search.Settings.EnableInlineCalculator && InlineCalculator.TryEvaluate(subject, out var calc))
                    rows.Insert(0, CalcRow(calc));

                SearchRow? autoTranslateRow = null;
                if (intent.Action != InputAction.Local)
                {
                    rows.Clear();
                    if (subject.Length > 0)
                    {
                        if (intent.Action == InputAction.Calculate)
                        {
                            if (InlineCalculator.TryEvaluate("=" + subject, out var forcedCalc))
                                rows.Add(CalcRow(forcedCalc));
                        }
                        else if (intent.Action == InputAction.Ask)
                        {
                            rows.Add(AiRow(subject));
                        }
                        else
                        {
                            var trRow = TranslationRow(subject, intent.TargetLanguage);
                            rows.Add(trRow);
                            if (complete && !composing && !forActivation &&
                                trRow.CopyText == null && trRow.PendingTranslateSource != null &&
                                _host.TextTranslator.IsAvailable(CurrentTranslateMode()))
                            {
                                autoTranslateRow = trRow;
                            }
                        }
                    }
                }
                else if (complete && infer && !rows.Any(r => r.Id == "inline:calc" || r.DirectOpenTarget != null))
                {
                    int localCount = rows.Count;
                    bool aiReady = _host.AiServices.Current(AiUse.Search) != null;
                    bool trReady = _host.TextTranslator.IsAvailable(CurrentTranslateMode());
                    bool exactLocal = rows.Any(r => r.Title.Equals(subject, StringComparison.OrdinalIgnoreCase))
                        || items.Any(item => QuickSearchRouting.IsStrongLocal(item, subject));
                    bool isQuestion = QuickSearchRouting.IsNaturalQuestion(subject);
                    bool canFallback = QuickSearchRouting.CanFallbackWhenEmpty(subject);
                    bool canTranslateFallback = trReady && InlineTranslationRouting.CanOfferSecondaryTranslation(subject);

                    bool hasCleanStrongLocal = rows.Any(r =>
                        r.ActionId != null || r.ToolKey != null ||
                        r.Result is { Kind: ResultKind.App or ResultKind.Setting } ||
                        (r.Result is { IsNoise: false, IsDemoted: false } f &&
                            (f.UsageCount > 0 || SearchRanking.Rank(f, subject, allowPinyin: true) <= 1)));
                    bool allLocalAreJunk = localCount > 0 && rows.All(r =>
                        r.Result is { UsageCount: 0 } f && (f.IsDemoted || f.IsNoise));
                    bool onlyFewWeakLocal = localCount is > 0 and <= 2 && !hasCleanStrongLocal && !allLocalAreJunk;

                    int effectiveLocalCount = allLocalAreJunk ? 0 : localCount;
                    bool isNaturalForeign = InlineTranslationRouting.TryMatch(subject, hasCleanStrongLocal, effectiveLocalCount, out var translation);

                    if (localCount == 0 || (allLocalAreJunk && !exactLocal))
                    {
                        var topRows = new List<SearchRow>(2);
                        if (isNaturalForeign)
                        {
                            bool preferAiFirst = aiReady && InlineTranslationRouting.IsTechEntityOrAcronym(subject);
                            if (preferAiFirst)
                            {
                                topRows.Add(AiRow(subject));
                                if (trReady) topRows.Add(TranslationRow(translation.SourceText, translation.TargetLanguage));
                            }
                            else
                            {
                                if (trReady) topRows.Add(TranslationRow(translation.SourceText, translation.TargetLanguage));
                                if (aiReady && canFallback) topRows.Add(AiRow(subject));
                            }
                        }
                        else if (isQuestion || canFallback)
                        {
                            if (aiReady) topRows.Add(AiRow(subject));
                            if (canTranslateFallback) topRows.Add(TranslationRow(subject, null));
                        }
                        if (topRows.Count > 0) rows.InsertRange(0, topRows);
                    }
                    else if (isQuestion)
                    {
                        if (aiReady)
                            rows.Insert(exactLocal ? Math.Min(1, rows.Count) : 0, AiRow(subject));
                    }
                    else if (isNaturalForeign)
                    {
                        if (trReady)
                            rows.Insert(Math.Clamp(translation.InsertIndex, 0, rows.Count),
                                TranslationRow(translation.SourceText, translation.TargetLanguage));
                        if (!hasCleanStrongLocal && aiReady && canFallback)
                            rows.Insert(Math.Min(1, rows.Count), AiRow(subject));
                    }
                    else if ((onlyFewWeakLocal || allLocalAreJunk) && canFallback)
                    {
                        if (aiReady) rows.Insert(Math.Min(1, rows.Count), AiRow(subject));
                        else if (canTranslateFallback) rows.Insert(Math.Min(1, rows.Count), TranslationRow(subject, null));
                    }
                }

                var seen = new HashSet<string>(StringComparer.Ordinal);
                var deduped = new List<SearchRow>(rows.Count);
                foreach (var r in rows)
                    if (seen.Add(r.Id)) deduped.Add(r);

                // A syllable that matches nothing is not an answer yet. Don't blank the list for it.
                if (composing && deduped.Count == 0 && _rows.Count > 0) return;

                string? prevSelId = _selected >= 0 && _selected < _rows.Count ? _rows[_selected].Id : null;
                _rows.Clear();
                _rows.AddRange(deduped);

                if ((_navigated || preserve) && prevSelId != null)
                {
                    int found = _rows.FindIndex(r => r.Id == prevSelId);
                    _selected = found >= 0 ? found : 0;
                }
                else
                {
                    _selected = 0;
                }

                EnsureSelectionInView();
                _finalResults = complete;
                _displayedQuery = text;
                _displayedFilter = selectedFilter;
                _status = complete && !composing && _rows.Count == 0 && text.Length > 0
                    ? intent.Date.Active && intent.Date.Modified && subject.Length == 0 ? "再输入一个文件名关键词，例如「昨天修改的报告」" : _host.Search.EmptyResultHint
                    : "";
                Render();
                if (autoTranslateRow != null)
                    _ = AutoTranslateExplicitAsync(generation, autoTranslateRow, ct);
            }

            bool completedFinal = false;
            var matches = intent.Action != InputAction.Local || filter == "tools" || direct?.PreferTop == true
                ? new List<SearchResult>()
                : await _host.Search.QueryAsync(subject, filter, composing, ct, items =>
                {
                    if (items.Count == 0) return;
                    _host.Dispatcher.BeginInvoke(() =>
                    {
                        if (!completedFinal && !ct.IsCancellationRequested && generation == _generation && _visible && !_navigated && !preserve)
                            Apply(items, false);
                    });
                }, intent.Date, forActivation);
            completedFinal = true;
            Apply(matches, true);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (generation == _generation && _visible)
            {
                _status = ex.Message;
                _host.Dispatcher.BeginInvoke(Render);
            }
        }
    }

    private List<SearchRow> BuildUnifiedRows(string query, string filter, List<SearchResult> items, out bool hasStrongLocal)
    {
        hasStrongLocal = false;
        string trimmed = query.Trim();

        if (trimmed.Length == 0)
        {
            var emptyRows = items.Select(ToResultRow).ToList();
            if (!_editor.IsComposing && filter == "tools")
            {
                foreach (var cmd in EnumerableLauncherActions())
                    emptyRows.Add(new SearchRow { Id = cmd.Id, Title = cmd.Title, Detail = cmd.Detail, SubtitleOverride = cmd.Detail, Kind = "操作", ActionId = cmd.ActionId, IsAi = cmd.IsAi });
                foreach (var page in EnumerableToolPages())
                    emptyRows.Add(new SearchRow { Id = page.Id, Title = page.Title, Detail = page.Detail, Kind = "设置", ToolKey = page.ToolKey });
            }
            return emptyRows;
        }

        string appQuery = InteractionPolicy.ApplicationQuery(query, _editor.IsComposing);
        bool reqAux = ApplicationPolicy.RequestsAuxiliary(query);
        var scored = new List<(SearchRow Row, (int Tier, int CategoryOrder, int SubRank, long NegUsage, long NegLastOpen, int DemoteRank, int NameLen, int PathDepth, int PathLen) Key)>(items.Count + 16);

        foreach (var x in items)
        {
            bool allowPy = x.Kind is ResultKind.App or ResultKind.Setting || !_editor.IsComposing || x.UsageCount > 0;
            string effectiveQ = x.Kind == ResultKind.App ? appQuery : query;
            int rank = SearchRanking.Rank(x, effectiveQ, allowPy);
            if (rank <= 4) hasStrongLocal = true;
            var oKind = x.Kind switch
            {
                ResultKind.App => OmniboxItemKind.App,
                ResultKind.Setting => OmniboxItemKind.Setting,
                _ => OmniboxItemKind.FileOrFolder
            };
            bool isAux = x.Kind == ResultKind.App && !reqAux && ApplicationPolicy.IsAuxiliary(x.Name);
            scored.Add((ToResultRow(x), OmniboxRanker.ScoreKey(oKind, x.Name, rank, x.UsageCount, x.LastOpen, isAux, x.IsNoise, x.ExactStem, x.IsDemoted, x.Path)));
        }

        if (!_editor.IsComposing && filter is "all" or "tools")
        {
            foreach (var cmd in EnumerableLauncherActions())
            {
                if (!OmniboxRanker.MatchesCommand(cmd, query, out int rank)) continue;
                if (rank <= 4) hasStrongLocal = true;
                scored.Add((new SearchRow { Id = cmd.Id, Title = cmd.Title, Detail = cmd.Detail, SubtitleOverride = cmd.Detail, Kind = "操作", ActionId = cmd.ActionId, IsAi = cmd.IsAi },
                    OmniboxRanker.ScoreKey(OmniboxItemKind.Action, cmd.Title, rank, 0, 0)));
            }
            foreach (var page in EnumerableToolPages())
            {
                if (!OmniboxRanker.MatchesCommand(page, query, out int rank)) continue;
                scored.Add((new SearchRow { Id = page.Id, Title = page.Title, Detail = page.Detail, Kind = "设置", ToolKey = page.ToolKey },
                    OmniboxRanker.ScoreKey(OmniboxItemKind.ToolPage, page.Title, rank, 0, 0)));
            }
        }

        return scored
            .OrderBy(x => x.Key)
            .ThenBy(x => x.Row.Title, StringComparer.OrdinalIgnoreCase)
            .Take(60)
            .Select(x => x.Row)
            .ToList();
    }

    private static SearchRow ToResultRow(SearchResult x) => new()
    {
        Id = x.Id,
        Title = x.Name,
        Detail = x.Path,
        Kind = x.Kind switch { ResultKind.App => "应用", ResultKind.Folder => "目录", ResultKind.Setting => "设置", _ => "文件" },
        Result = x
    };

    private IEnumerable<LauncherCommandCandidate> EnumerableLauncherActions()
    {
        foreach (var action in _host.Actions.Commands)
        {
            if (!action.InSearch) continue;
            var state = _host.Tools.TryGet(action.ToolKey);
            if (state == null || (!state.Enabled && !action.AllowAutoEnable)) continue;
            yield return new LauncherCommandCandidate
            {
                Id = "action:" + action.Id,
                Title = action.Label,
                Detail = state.Service.DisplayName,
                ActionId = action.Id,
                IsAi = action.IsAi,
                Keywords = action.Keywords
            };
        }
    }

    private IEnumerable<LauncherCommandCandidate> EnumerableToolPages()
    {
        foreach (var x in _host.Tools.Tools)
            yield return new LauncherCommandCandidate
            {
                Id = "tool:" + x.Service.Key, Title = x.Service.DisplayName, Detail = x.Service.Description, ToolKey = x.Service.Key,
                Keywords = x.Service.Key == "Brightness" ? ["亮度", "显示器", "屏幕", "brightness"] : null
            };
    }

    private SearchRow AiRow(string question) => new()
    {
        Id = "ai:search", Title = (_host.AiServices.Current(AiUse.Search)?.Provider == AiProvider.Compatible ? "问 AI · " : "随手搜 · ") + question,
        Detail = question, Kind = "AI", IsAi = true,
        SubtitleOverride = _host.AiServices.Current(AiUse.Search) == null ? "回车查看 AI 服务状态" : "回车提问"
    };

    private SearchRow TranslationRow(string source, string? target)
    {
        var mode = CurrentTranslateMode();
        if (_host.TextTranslator.TryGetCached(source, mode, out var cached, target) && cached != null)
            return new SearchRow { Id = "inline:translate", Title = cached.TranslatedText, Kind = "翻译", Detail = source,
                SubtitleOverride = source + " · " + cached.ProviderLabel, IsAi = cached.UsedAi,
                CopyText = cached.TranslatedText, TabFillText = cached.TranslatedText };
        string hint = _host.AiServices.OfflineMode ? "已开启纯离线模式"
            : !_host.TextTranslator.IsAvailable(mode) ? "请在设置中启用输入翻译" : "回车翻译";
        return new SearchRow { Id = "inline:translate", Title = "翻译 · " + source, Detail = source, Kind = "翻译",
            SubtitleOverride = hint, PendingTranslateSource = source, TargetLanguage = target, IsAi = mode == TextTranslateMode.Ai };
    }

    private async Task AutoTranslateExplicitAsync(int generation, SearchRow row, CancellationToken ct)
    {
        try
        {
            await Task.Delay(250, ct);
            if (ct.IsCancellationRequested || generation != _generation || !_visible || AiPanelOpen || _editor.IsComposing) return;
            if (!_rows.Contains(row) || row.CopyText != null || row.PendingTranslateSource == null) return;
            if (_translationInFlight?.IsCompleted == false) return;
            _translationInFlight = TranslateSelectionAsync(row);
            await _translationInFlight;
        }
        catch (OperationCanceledException) { }
    }

    private async Task TranslateSelectionAsync(SearchRow row)
    {
        var token = _queryCancel?.Token ?? CancellationToken.None;
        int generation = _generation;
        var mode = CurrentTranslateMode();
        row.SubtitleOverride = "正在翻译…";
        Render();
        try
        {
            var result = await _host.TextTranslator.TranslateAsync(row.PendingTranslateSource!, mode, token, row.TargetLanguage);
            if (token.IsCancellationRequested || generation != _generation || !_visible) return;
            row.Title = result.TranslatedText;
            row.SubtitleOverride = row.Detail + " · " + result.ProviderLabel + " · 回车复制";
            row.CopyText = row.TabFillText = result.TranslatedText;
            Render();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (generation != _generation || !_visible) return;
            row.SubtitleOverride = TextTranslator.DescribeError(mode, ex);
            Render();
        }
    }

    private void StartAnimTimer()
    {
        if (_animTimerRunning || _hwnd == 0 || !_visible) return;
        _animTimerRunning = true;
        Win32.SetTimer(_hwnd, AnimTimerId, 8, 0);
    }

    private void StopAnimTimer()
    {
        if (!_animTimerRunning || _hwnd == 0) return;
        _animTimerRunning = false;
        Win32.KillTimer(_hwnd, AnimTimerId);
    }

    private void ResetCaretBlink()
    {
        _caretOn = true;
        if (_hwnd != 0 && _visible)
            Win32.SetTimer(_hwnd, CaretTimerId, 520, 0);
    }

    private bool HasActiveAnimation =>
        _enterProgress.IsAnimating
        || _animBodyHeight.IsAnimating
        || _selTrackY.IsAnimating
        || (AiPanelOpen ? _aiScroll.IsAnimating : _listScroll.IsAnimating);

    private void EnsureSelectionInView(bool animate = false)
    {
        if (_rows.Count == 0) { _selected = 0; _listScroll.Reset(); _selTrackY.JumpTo(0f); return; }
        _selected = Math.Clamp(_selected, 0, _rows.Count - 1);
        float maxScroll = Math.Max(0f, (_rows.Count - _visibleRows) * RowH);
        _listScroll.Clamp(maxScroll);
        float viewH = _visibleRows * RowH;
        float rowTop = _selected * RowH;
        float rowBottom = rowTop + RowH;
        float target = _listScroll.Target;
        if (rowTop < target) target = rowTop;
        else if (rowBottom > target + viewH) target = rowBottom - viewH;
        target = Math.Clamp(target, 0f, maxScroll);
        if (animate)
        {
            if (_listScroll.AnimateTo(target, stiffness: 28f)) StartAnimTimer();
            if (_selTrackY.AnimateTo(_selected * RowH, stiffness: 42f)) StartAnimTimer();
        }
        else
        {
            _listScroll.JumpTo(target);
            _selTrackY.JumpTo(_selected * RowH);
        }
    }

    private bool ShowEmptyAnswer =>
        !AiPanelOpen
        && _rows.Count == 0
        && ResultsAreCurrent
        && !_editor.IsComposing
        && (_editor.LiveText.Length > 0 || _filterIdx != 0);

    private float ComputeBodyHeightLogical()
    {
        if (AiPanelOpen) return HeaderH + _aiBodyHeight;
        // The well opens for an answer, not for a keystroke. In-flight text does not reserve a status line.
        if (_rows.Count == 0 && !ShowEmptyAnswer) return HeaderH;
        int vis = Math.Min(_rows.Count, _visibleRows);
        float listH = vis > 0 ? vis * RowH + 12f : 44f;
        bool showDetails = _host.Search.Settings.DetailsVisible && _rows.Count > 0 && _selected < _rows.Count && _rows[_selected].Detail.Length > 0;
        return HeaderH + listH + (showDetails ? 28f : 0f);
    }

    private void LayoutForWorkArea(Rectangle work)
    {
        _barWidth = Math.Min(BarWidth, Math.Max(1f, work.Width / _scale - 2f * ShadowPad));
        float maxHeight = work.Height / _scale - 2f * ShadowPad;
        _visibleRows = Math.Clamp((int)((maxHeight - HeaderH - 40f) / RowH), 1, MaxVisibleRows);
        _aiBodyHeight = Math.Clamp(maxHeight - HeaderH, 80f, DefaultAiBodyHeight);
        float maxCardHeight = HeaderH + Math.Max(_aiBodyHeight, _visibleRows * RowH + 40f);
        _winW = Math.Min(work.Width, (int)MathF.Ceiling((_barWidth + ShadowPad * 2f) * _scale));
        _maxSurfaceHeight = work.Height;
        int maxWindowHeight = (int)MathF.Ceiling((maxCardHeight + ShadowPad * 2f) * _scale);
        _screenX = work.Left + (work.Width - _winW) / 2;
        _screenY = work.Top + Math.Max(0, Math.Min(work.Height / 5, work.Height - maxWindowHeight));
    }

    internal void Render()
    {
        if (!_visible || _dib == null || _hwnd == 0) return;
        float targetH = ComputeBodyHeightLogical();
        if (MathF.Abs(_animBodyHeight.Target - targetH) > 0.35f)
        {
            if (_animBodyHeight.AnimateTo(targetH, stiffness: 30f))
                StartAnimTimer();
        }
        _dib.EnsureSize(_winW, SurfaceHeight());
        _dib.ClearTransparent();
        using (var g = Graphics.FromImage(_dib.Canvas))
            RenderToGraphics(g, _scale, _dib);
        byte alpha = (byte)Math.Clamp((int)MathF.Round(_enterProgress.Current * 255f), 20, 255);
        int yOff = (int)MathF.Round((1f - _enterProgress.Current) * 6f * _scale);
        _dib.PresentLayered(_hwnd, _screenX, _screenY + yOff, alpha);
    }

    private int SurfaceHeight()
    {
        float h = Math.Max(ComputeBodyHeightLogical(), _animBodyHeight.Current);
        return Math.Min(_maxSurfaceHeight, (int)MathF.Ceiling((h + ShadowPad * 2f) * _scale));
    }

    internal (int Width, int Height) ConfigureForRenderCheck(string query, int filterIdx, IEnumerable<SearchRow> rows, string inlineMath = "", int selected = 0, float scale = 1.5f, Size? workArea = null)
    {
        _scale = scale;
        if (workArea is { } area)
            LayoutForWorkArea(new Rectangle(Point.Empty, area));
        else
        {
            _barWidth = BarWidth;
            _visibleRows = MaxVisibleRows;
            _aiBodyHeight = DefaultAiBodyHeight;
            _winW = (int)MathF.Ceiling((BarWidth + ShadowPad * 2f) * scale);
            _maxSurfaceHeight = int.MaxValue;
        }
        _editor.SetTextSilent(query);
        _editor.MoveCaretToEnd();
        _filterIdx = Math.Clamp(filterIdx, 0, FilterIds.Length - 1);
        _rows.Clear();
        _rows.AddRange(rows);
        _inlineMathText = inlineMath;
        _selected = selected;
        _hover = -1;
        _listScroll.Reset();
        _animBodyHeight.JumpTo(ComputeBodyHeightLogical());
        _selTrackY.JumpTo(Math.Max(0, selected) * RowH);
        _enterProgress.JumpTo(1f);
        _caretOn = true;
        return (_winW, SurfaceHeight());
    }

    internal void RenderToGraphics(Graphics g, float s, LayeredDib? dibTarget = null)
    {
        NativeDraw.ConfigureGraphics(g);
        var t = NativeTheme.Current;

        float bx = MathF.Round(ShadowPad * s);
        float by = MathF.Round(ShadowPad * s);
        float bw = MathF.Round(_barWidth * s);
        float hh = MathF.Round(HeaderH * s);
        float bodyH = _visible ? Math.Max(HeaderH, _animBodyHeight.Current) : ComputeBodyHeightLogical();
        float totalH = MathF.Round(bodyH * s);
        var frame = new RectangleF(bx, by, bw, totalH);

        if (dibTarget != null)
        {
            dibTarget.PaintPopupCard(g, frame, s, t, cg => PaintSearchContent(cg, bx, by, bw, hh, totalH, s, t), cornerRadius: 0f, shadowOffset: 3.5f, monitorHwnd: _hwnd);
        }
        else
        {
            NativeDraw.DrawContactShadow(g, t, frame, s, offsetDip: 3.5f);
            NativeDraw.FillRect(g, frame, t.BgElevated);
            NativeDraw.WithClip(g, frame, () => PaintSearchContent(g, bx, by, bw, hh, totalH, s, t));
            NativeDraw.StrokeInsetBox(g, frame, 1, t.HighContrast ? t.BorderStrong : t.BorderControl);
        }
    }

    private void PaintSearchContent(Graphics g, float bx, float by, float bw, float hh, float totalH, float s, NativeTheme t)
    {
        // ─── S1 Single Quiet Input Line: Zero "全部 ▾" box in default mode; 0px Scope chip when filtered ───
        bool isAiPrompt = AiPanelOpen || _intent.Action == InputAction.Ask;
        Color iconColor = isAiPrompt ? t.AccentText : (_editor.LiveText.Length > 0 ? t.IconSelected : t.IconSupporting);
        NativeDraw.DrawSineIcon(g, SineIconId.Search, new RectangleF(bx + 12f * s, by, 22f * s, hh), 16f, s, iconColor);

        _filterRect = RectangleF.Empty;
        _filterClearRect = RectangleF.Empty;
        float inputLeft = bx + 42f * s;
        if (!AiPanelOpen && _filterIdx != 0)
        {
            string label = FilterLabels[_filterIdx];
            float labelW = MathF.Ceiling(NativeDraw.MeasureRoleText(label, SineTextRole.Caption, s, strong: true, dark: t.Dark).Width * s);
            float chipH = MathF.Round(26f * s);
            float chipW = MathF.Round(labelW + 30f * s);
            _filterRect = new RectangleF(MathF.Round(bx + 40f * s), MathF.Round(by + (hh - chipH) * 0.5f), chipW, chipH);
            _filterClearRect = new RectangleF(_filterRect.Right - MathF.Round(20f * s), _filterRect.Y, MathF.Round(20f * s), chipH);

            NativeDraw.FillRect(g, _filterRect, _filterHovered ? t.BgMuted : t.BgSubtle);
            NativeDraw.StrokeInsetBox(g, _filterRect, 1, _filterHovered ? t.BorderStrong : t.BorderControl);
            float barW = MathF.Max(2f, MathF.Round(3f * s));
            NativeDraw.FillRect(g, new RectangleF(_filterRect.X, _filterRect.Y, barW, chipH), t.AccentFill);
            NativeDraw.DrawRoleText(g, label, new RectangleF(_filterRect.X + 9f * s, _filterRect.Y, labelW + 4f * s, chipH),
                SineTextRole.Caption, s, t.InkPrimary, strong: true, dark: t.Dark);
            NativeDraw.DrawSineIcon(g, SineIconId.Close, _filterClearRect, 12f, s, _filterHovered ? t.IconSelected : t.IconSupporting);
            inputLeft = _filterRect.Right + 10f * s;
        }

        string hint = AiPanelOpen ? "" : _inlineMathText.Length > 0 ? _inlineMathText :
            _editor.Text.Length > 1 && char.IsWhiteSpace(_editor.Text[^1]) && !_editor.IsComposing ? "ai 随手搜 · fy 翻译" : _status;
        bool showResult = !AiPanelOpen && _inlineMathText.Length > 0;
        _askRect = !AiPanelOpen && isAiPrompt && _intent.Subject.Length > 0
            ? new RectangleF(MathF.Round(bx + bw - 74f * s), MathF.Round(by + (hh - 26f * s) * 0.5f), MathF.Round(58f * s), MathF.Round(26f * s))
            : RectangleF.Empty;
        float textRight = AiPanelOpen ? bx + bw - 20f * s : _askRect.IsEmpty ? bx + bw - 18f * s : _askRect.Left - 10f * s;
        // Fixed slot. Measuring the live status into the editor width makes the caret blink shove the text.
        float hintWidth = AiPanelOpen || hint.Length == 0 ? 0f : Math.Min(bw * 0.26f, 168f * s);
        _editorRect = new RectangleF(inputLeft, by, Math.Max(1f, textRight - hintWidth - inputLeft), hh);
        _editor.Paint(g, _editorRect, 17.5f * s, t, focused: !AiPanelOpen, showCaret: _caretOn);

        if (hint.Length > 0)
        {
            if (showResult)
            {
                NativeDraw.DrawRoleText(g, hint, new RectangleF(textRight - hintWidth, by, hintWidth, hh),
                    SineTextRole.Control, s, t.AccentText, strong: true, dark: t.Dark, hAlign: StringAlignment.Far);
            }
            else
            {
                NativeDraw.DrawRoleText(g, hint, new RectangleF(textRight - hintWidth, by, hintWidth, hh),
                    SineTextRole.Micro, s, t.InkSecondary, dark: t.Dark, hAlign: StringAlignment.Far);
            }
        }
        if (!_askRect.IsEmpty)
        {
            NativeDraw.FillRect(g, _askRect, t.AccentFill);
            bool darkSurf = (0.2126f * t.AccentFill.R + 0.7152f * t.AccentFill.G + 0.0722f * t.AccentFill.B) < 128f;
            NativeDraw.DrawRoleText(g, "随手搜", _askRect, SineTextRole.Caption, s, t.AccentInk, strong: true, dark: darkSurf, hAlign: StringAlignment.Center);
        }

        if (AiPanelOpen)
        {
            NativeDraw.DrawHairlineH(g, bx + 16f * s, by + hh, bw - 32f * s, t.BorderSubtle);
            PaintAiPanel(g, new RectangleF(bx, by + hh, bw, Math.Max(1f, totalH - hh)), s, t);
            return;
        }

        // No status sentence in the result well. Pinyin is already in the input line.
        if (_rows.Count == 0 && !ShowEmptyAnswer)
            return;

        NativeDraw.DrawHairlineH(g, bx + 16f * s, by + hh, bw - 32f * s, t.BorderSubtle);

        if (_rows.Count == 0)
        {
            string emptyMsg = _filterIdx > 0 ? $"「{FilterLabels[_filterIdx]}」下暂无匹配，按 Tab 切换或退格返回" : _host.Search.EmptyResultHint;
            NativeDraw.DrawRoleText(g, emptyMsg, new RectangleF(bx + 22f * s, by + hh, bw - 44f * s, 44f * s),
                SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark);
        }
        else
        {
            int vis = Math.Min(_rows.Count, _visibleRows);
            float rh = RowH * s;
            float startY = by + hh + 6f * s;
            float listVpH = Math.Max(1f, Math.Min(vis * rh, totalH - hh - 6f * s));
            var listVp = new RectangleF(bx, startY, bw, listVpH);
            _listScroll.Clamp(Math.Max(0f, (_rows.Count - _visibleRows) * RowH));
            float scrollPx = _listScroll.Current * s;
            float scrollReserve = _listScroll.Max > 1f ? 6f * s : 0f;
            string q = _editor.LiveText;

            NativeDraw.WithClip(g, listVp, () =>
            {
                // 0px sharp selection backdrop + 3 DIP SinE Brand Yellow left bar
                if (_selected >= 0 && _selected < _rows.Count)
                {
                    float trackY = MathF.Round(startY + _selTrackY.Current * s - scrollPx);
                    var selRect = new RectangleF(bx + MathF.Round(6f * s), trackY, bw - MathF.Round(12f * s) - scrollReserve, MathF.Round(rh));
                    NativeDraw.FillRect(g, selRect, t.BgSubtle);
                    if (t.HighContrast) NativeDraw.StrokeInsetBox(g, selRect, 1, t.FocusRing);
                    float barW = MathF.Max(2f, MathF.Round(3f * s));
                    float barInset = MathF.Round(6f * s);
                    NativeDraw.FillRect(g, new RectangleF(selRect.X, selRect.Y + barInset, barW, Math.Max(8f, selRect.Height - barInset * 2f)),
                        t.AccentFill);
                }

                int first = Math.Max(0, (int)MathF.Floor(_listScroll.Current / RowH));
                int last = Math.Min(_rows.Count - 1, (int)MathF.Ceiling((_listScroll.Current + vis * RowH) / RowH));
                for (int idx = first; idx <= last; idx++)
                {
                    var row = _rows[idx];
                    float ry = MathF.Round(startY + idx * rh - scrollPx);
                    var rrRect = new RectangleF(bx + MathF.Round(6f * s), ry, bw - MathF.Round(12f * s) - scrollReserve, MathF.Round(rh));
                    bool sel = idx == _selected;
                    bool hov = idx == _hover;

                    if (hov && !sel)
                    {
                        NativeDraw.FillRect(g, rrRect, t.BgSubtle);
                    }

                    float titleX = bx + 22f * s;
                    float tagW = 48f * s;
                    string sub = row.Subtitle;
                    bool hasSub = sub.Length > 0;
                    float available = Math.Max(1f, bw - scrollReserve - (titleX - bx) - tagW - 28f * s);
                    float titleW = hasSub ? available * (bw / s < 520f ? 0.60f : 0.54f) : available;

                    var matchIdx = row.IsAi || row.CopyText != null ? (IReadOnlyList<int>)Array.Empty<int>() : NativeDraw.FindMatchIndices(row.Title, q);
                    Color normalInk = sel ? (matchIdx.Count > 0 ? t.InkSecondary : t.InkPrimary) : (matchIdx.Count > 0 ? t.InkSecondary : t.InkPrimary);
                    Color hiInk = row.IsAi ? t.AccentText : t.InkPrimary;
                    if (matchIdx.Count > 0)
                    {
                        NativeDraw.DrawHighlightedText(g, row.Title, matchIdx, new RectangleF(titleX, ry, titleW, rh), 14f * s, normalInk, hiInk);
                    }
                    else
                    {
                        NativeDraw.DrawRoleText(g, row.Title, new RectangleF(titleX, ry, titleW, rh), SineTextRole.Control, s,
                            sel ? (row.IsAi ? t.AccentText : t.InkPrimary) : normalInk, strong: sel, dark: t.Dark);
                    }

                    if (hasSub)
                    {
                        NativeDraw.DrawRoleText(g, sub, new RectangleF(titleX + titleW + 10f * s, ry, bw - scrollReserve - (titleX - bx) - titleW - tagW - 36f * s, rh),
                            SineTextRole.Caption, s, t.InkSecondary, dark: t.Dark);
                    }

                    bool accentTag = row.IsAi || row.Kind is "翻译" or "计算";
                    NativeDraw.DrawRoleText(g, row.Kind, new RectangleF(bx + bw - scrollReserve - tagW - 20f * s, ry, tagW, rh),
                        SineTextRole.Micro, s, accentTag ? t.AccentText : (sel ? t.InkSecondary : t.InkTertiary),
                        strong: accentTag, dark: t.Dark, hAlign: StringAlignment.Far);
                }
            });

            if (_listScroll.Max > 1f && listVpH > 24f)
            {
                float ratio = (vis * RowH) / (_rows.Count * RowH);
                float thumbH = Math.Max(22f * s, listVpH * ratio);
                float thumbY = startY + (_listScroll.Current / _listScroll.Max) * (listVpH - thumbH);
                NativeDraw.FillRect(g, new RectangleF(MathF.Round(bx + bw - 5.5f * s), MathF.Round(thumbY), MathF.Max(2f, MathF.Round(3f * s)), MathF.Round(thumbH)), t.BorderStrong);
            }

            // Optional Ctrl+D full path footer line
            if (_host.Search.Settings.DetailsVisible && _selected >= 0 && _selected < _rows.Count && _rows[_selected].Detail.Length > 0 && totalH >= ComputeBodyHeightLogical() * s - 4f * s)
            {
                float fy = by + totalH - MathF.Round(28f * s);
                NativeDraw.FillRect(g, new RectangleF(bx, fy, bw, MathF.Round(28f * s)), t.BgCanvas);
                NativeDraw.DrawHairlineH(g, bx, fy, bw, t.BorderSubtle);
                NativeDraw.DrawRoleText(g, _rows[_selected].Detail, new RectangleF(bx + 22f * s, fy, bw - 44f * s, MathF.Round(28f * s)),
                    SineTextRole.Micro, s, t.InkSecondary, dark: t.Dark);
            }
        }
    }

    private void SelectFilter(int index)
    {
        if (AiPanelOpen) CloseAiPanelState();
        _filterIdx = index;
        OnQueryTextChanged();
    }

    private void ShowFilterMenu()
    {
        if (_editor.IsComposing || _menuOpen) return;
        var point = new Win32.POINT { X = (int)_filterRect.Left, Y = (int)_filterRect.Bottom + 4 };
        Win32.ClientToScreen(_hwnd, ref point);
        var items = FilterLabels.Select((label, index) => new DropdownItem(label, () => SelectFilter(index),
            Selected: index == _filterIdx, Hint: $"Alt+{index + 1}")).ToArray();
        _menuOpen = true;
        NativeDropdownMenu.Show(point.X, point.Y, items, onClosed: () =>
        {
            _menuOpen = false;
            RefocusAfterMenuClose();
        });
    }

    private int HitTestRow(int clientX, int clientY)
    {
        if (!ResultsAreCurrent || _editor.IsComposing || AiPanelOpen || _rows.Count == 0) return -1;
        float s = _scale;
        float bx = ShadowPad * s;
        float by = ShadowPad * s;
        float bw = _barWidth * s;
        float startY = by + (HeaderH + 6f) * s;
        int vis = Math.Min(_rows.Count, _visibleRows);
        float listVpH = vis * RowH * s;
        if (clientX < bx || clientX > bx + bw || clientY < startY || clientY >= startY + listVpH) return -1;
        int idx = (int)MathF.Floor(((clientY - startY) / s + _listScroll.Current) / RowH);
        return idx >= 0 && idx < _rows.Count ? idx : -1;
    }

    private async Task OpenCurrentAsync(bool reveal, bool runAsAdmin = false)
    {
        if (_opening) return;
        _opening = true;
        try
        {
            string req = _editor.Text;
            string flt = SelectedFilter;
            bool exact = _selected >= 0 && _selected < _rows.Count && _rows[_selected].Result is { } hit &&
                (hit.Name.Equals(_intent.Subject, StringComparison.OrdinalIgnoreCase) ||
                 hit.Kind == ResultKind.App && AppNameMatcher.IsLocalizedAlias(hit.Name, _intent.Subject));
            if ((!ResultsAreCurrent || (!_finalResults && !_navigated && !exact)) && (req.Length > 0 || _filterIdx != 0))
            {
                _queryCancel?.Cancel();
                _queryCancel?.Dispose();
                var cts = new CancellationTokenSource();
                _queryCancel = cts;
                await QueryAsync(++_generation, cts.Token, true, ResultsAreCurrent && _navigated, forActivation: true);
                if (!_visible || _editor.Text != req || SelectedFilter != flt) return;
            }
            if (ResultsAreCurrent && _selected >= 0 && _selected < _rows.Count)
                await ActivateRowAsync(_rows[_selected], reveal, runAsAdmin);
        }
        finally { _opening = false; }
    }

    private async Task ActivateRowAsync(SearchRow row, bool reveal, bool runAsAdmin = false, bool preferShortcutItself = false)
    {
        if (_editor.IsComposing || !ResultsAreCurrent || !_rows.Contains(row)) return;
        try
        {
            if (row.DirectOpenTarget is { Length: > 0 } targetUrl)
            {
                Process.Start(new ProcessStartInfo(targetUrl) { UseShellExecute = true });
                HideSearch(false);
                return;
            }
            if (row.CopyText != null)
            {
                WindowsClipboard.SetText(row.CopyText);
                HideSearch(true);
                return;
            }
            if (row.PendingTranslateSource != null)
            {
                if (_translationInFlight?.IsCompleted != false)
                    _translationInFlight = TranslateSelectionAsync(row);
                return;
            }
            if (row.Id == "ai:search")
            {
                if (!reveal && !runAsAdmin) await SubmitAiAsync(row.Detail);
                return;
            }
            if (row.ActionId is { } action)
            {
                HideSearch(true);
                await _host.Actions.ExecuteAsync(action);
                return;
            }
            if (row.ToolKey != null)
            {
                HideSearch(false);
                _host.ShowMain(row.ToolKey);
                return;
            }
            if (row.Result != null)
            {
                if (runAsAdmin)
                {
                    if (!NativeDesktop.CanRunAsAdministrator(row.Result))
                    {
                        _status = "不支持管理员运行";
                        Render();
                        return;
                    }
                    if (_host.Search.OpenElevated(row.Result)) HideSearch(false);
                    return;
                }
                _host.Search.Open(row.Result, reveal, preferShortcutItself);
                HideSearch(false);
            }
        }
        catch (Exception ex) { _status = ex.Message; Render(); }
    }

    private void ShowRowMenu(SearchRow row, int screenX, int screenY)
    {
        var items = new List<DropdownItem>();
        void Add(string label, Action act, string? hint = null) => items.Add(new DropdownItem(label, () =>
        {
            try { act(); }
            catch (Exception ex) { _status = ex.Message; Render(); }
        }, Hint: hint));

        if (row.DirectOpenTarget != null)
        {
            Add("在浏览器打开", () => _ = ActivateRowAsync(row, false));
            Add("复制网址", () => { WindowsClipboard.SetText(row.DirectOpenTarget); HideSearch(true); });
        }
        else if (row.CopyText != null)
        {
            Add("复制结果", () => { WindowsClipboard.SetText(row.CopyText); HideSearch(true); });
            if (row.TabFillText != null)
                Add(row.Id == "inline:calc" ? "填入继续计算" : "填入搜索框", () => { _editor.Text = row.TabFillText; _editor.MoveCaretToEnd(); }, "Tab");
        }
        else
        {
            Add(row.Id == "ai:search" ? "随手搜" : row.PendingTranslateSource != null ? "翻译" : row.ActionId != null ? "执行" : "打开", () => _ = ActivateRowAsync(row, false), "↵");
            if (row.Result != null && NativeDesktop.CanRunAsAdministrator(row.Result))
                Add("以管理员身份运行", () => _ = ActivateRowAsync(row, false, runAsAdmin: true), "Ctrl+Shift+↵");
        }

        if (row.Result != null)
        {
            bool canReveal = row.Result.Kind != ResultKind.Setting && !row.Result.Path.StartsWith("shell:", StringComparison.OrdinalIgnoreCase);
            if (canReveal)
            {
                if (row.Result.Kind == ResultKind.App && row.Result.Path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
                {
                    Add("打开程序所在目录", () => _ = ActivateRowAsync(row, true, preferShortcutItself: false));
                    Add("打开快捷方式位置", () => _ = ActivateRowAsync(row, true, preferShortcutItself: true));
                }
                else
                {
                    Add("显示文件位置", () => _ = ActivateRowAsync(row, true), "Ctrl+↵");
                }
            }
            Add("复制路径", () => WindowsClipboard.SetText(row.Result.Path));

            if (row.Result.Kind is ResultKind.File or ResultKind.Folder)
            {
                string path = row.Result.Path;
                foreach (var target in _host.Actions.FileTargets)
                {
                    if (!target.IsAvailable()) continue;
                    var subs = target.ResolveSubItems?.Invoke();
                    if (subs is { Count: > 0 })
                    {
                        items.Add(new DropdownItem("", null, Separator: true));
                        foreach (var sub in subs)
                        {
                            var cap = sub;
                            Add($"{target.Label} → {cap.Label}", () => { HideSearch(false); _ = cap.ExecuteFiles([path], default); });
                        }
                    }
                    else if (target.ResolveSubItems == null)
                    {
                        Add(target.Label, () => { HideSearch(false); _ = target.ExecuteFiles([path], default); });
                    }
                }
            }

            items.Add(new DropdownItem("", null, Separator: true));
            Add("隐藏此结果", () => { _host.Search.HideResult(row.Result, false); QueueQuery(immediate: true); });
            if (row.Result.Kind == ResultKind.Folder && !IsDriveRoot(row.Result.Path))
                Add("隐藏此目录及子项", () => { _host.Search.HideResult(row.Result, true); QueueQuery(immediate: true); });
        }

        items.Add(new DropdownItem("", null, Separator: true));
        Add("搜索设置…", () => { HideSearch(false); _host.ShowMain("Search"); });

        _menuOpen = true;
        NativeDropdownMenu.Show(screenX, screenY, items, 196, onClosed: () =>
        {
            _menuOpen = false;
            RefocusAfterMenuClose();
        });
    }

    private static bool IsDriveRoot(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string? root = Path.GetPathRoot(full);
            return !string.IsNullOrEmpty(root) && string.Equals(full.TrimEnd('\\', '/'), root.TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam)
    {
        switch (msg)
        {
            case Win32.WM_SYSCOMMAND:
                if (((int)wParam & 0xFFF0) == 0xF100) return 0; // Block Alt keymenu beep
                break;

            case Win32.WM_DPICHANGED:
            {
                uint dpi = (uint)(wParam & 0xFFFF);
                if (dpi == 0) return 0;

                var suggested = Marshal.PtrToStructure<Win32.RECT>(lParam);
                var bounds = Rectangle.FromLTRB(suggested.Left, suggested.Top, suggested.Right, suggested.Bottom);
                // Layered presentation can send WM_DPICHANGED before returning. Defer DIB reallocation.
                _host.Dispatcher.BeginInvoke(() =>
                {
                    if (!_visible || _hwnd != hwnd || dpi / 96f == _scale) return;
                    _scale = dpi / 96f;
                    LayoutForWorkArea(DesktopCapture.WorkArea(bounds));
                    _hover = -1;
                    EnsureSelectionInView();
                    _animBodyHeight.JumpTo(ComputeBodyHeightLogical());
                    Render();
                    _editor.UpdateImeWindowPosition(hwnd);
                });
                return 0;
            }

            case Win32.WM_ACTIVATE:
                if (((int)wParam & 0xFFFF) == 0 && !_activating && !_menuOpen && !E2eCheckRunner.IsRunning)
                    HideSearch(false);
                return 0;

            case Win32.WM_TIMER:
                if ((nuint)wParam == CaretTimerId)
                {
                    if (AiPanelOpen || _menuOpen) return 0;
                    _caretOn = !_caretOn;
                    Render();
                }
                else if ((nuint)wParam == AnimTimerId)
                {
                    long now = Stopwatch.GetTimestamp();
                    bool moved = _enterProgress.Step(now)
                        | _animBodyHeight.Step(now)
                        | _selTrackY.Step(now)
                        | (AiPanelOpen ? _aiScroll.Step(now) : _listScroll.Step(now));
                    if (moved) Render();
                    if (!HasActiveAnimation)
                        StopAnimTimer();
                }
                return 0;

            case Win32.WM_MOUSEMOVE:
            {
                if (!_tracking)
                {
                    var tme = new Win32.TRACKMOUSEEVENT { cbSize = (uint)Marshal.SizeOf<Win32.TRACKMOUSEEVENT>(), dwFlags = 2, hwndTrack = hwnd };
                    Win32.TrackMouseEvent(ref tme);
                    _tracking = true;
                }
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                if (Win32.GetCapture() == hwnd && _dib != null)
                {
                    using var g = Graphics.FromImage(_dib.Canvas);
                    _editor.OnMouseMove(g, new PointF(mx, my));
                    Render();
                    return 0;
                }
                if (AiPanelOpen) { HandleAiMouseMove(mx, my); return 0; }
                int h = HitTestRow(mx, my);
                bool header = _filterRect.Contains(mx, my);
                if (h != _hover || header != _filterHovered)
                {
                    _hover = h;
                    _filterHovered = header;
                    Render();
                }
                return 0;
            }

            case Win32.WM_MOUSELEAVE:
                _tracking = false;
                if (_hover != -1 || _aiHoverBtn != -1 || _filterHovered)
                {
                    _hover = _aiHoverBtn = -1;
                    _filterHovered = false;
                    Render();
                }
                return 0;

            case Win32.WM_SETCURSOR:
                if (((int)lParam & 0xFFFF) == Win32.HTCLIENT && Win32.GetCursorPos(out var sp))
                {
                    Win32.ScreenToClient(hwnd, ref sp);
                    int cid = _editorRect.Contains(sp.X, sp.Y) ? Win32.IDC_IBEAM
                        : _filterRect.Contains(sp.X, sp.Y) || _askRect.Contains(sp.X, sp.Y) ||
                            HitTestRow(sp.X, sp.Y) >= 0 || (AiPanelOpen && _aiHits.Any(a => a.Rect.Contains(sp.X, sp.Y)))
                            ? Win32.IDC_HAND : Win32.IDC_ARROW;
                    Win32.SetCursor(Win32.LoadCursorW(0, cid));
                    return 1;
                }
                break;

            case Win32.WM_LBUTTONDOWN:
            case Win32.WM_LBUTTONDBLCLK:
            {
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                if (!CardClientBoundsPx().Contains(mx, my))
                {
                    HideSearch(false);
                    return 0;
                }
                if (!_filterClearRect.IsEmpty && _filterClearRect.Contains(mx, my)) { SelectFilter(0); return 0; }
                if (!_filterRect.IsEmpty && _filterRect.Contains(mx, my)) { ShowFilterMenu(); return 0; }
                if (_askRect.Contains(mx, my))
                {
                    _ = SubmitAiAsync(_intent.Subject);
                    return 0;
                }
                if (AiPanelOpen && my > (ShadowPad + HeaderH) * _scale) { HandleAiClick(mx, my); return 0; }
                int h = HitTestRow(mx, my);
                if (h >= 0)
                {
                    _selected = h;
                    Render();
                    _ = ActivateRowAsync(_rows[h], reveal: Win32.IsCtrlDown() && !Win32.IsShiftDown(), runAsAdmin: Win32.IsCtrlDown() && Win32.IsShiftDown());
                    return 0;
                }
                if (_dib != null && _editorRect.Contains(mx, my))
                {
                    if (AiPanelOpen) ReturnToResults();
                    using var g = Graphics.FromImage(_dib.Canvas);
                    _editor.OnMouseDown(g, new PointF(mx, my), msg == Win32.WM_LBUTTONDBLCLK);
                    if (msg != Win32.WM_LBUTTONDBLCLK) Win32.SetCapture(hwnd);
                    _editor.UpdateImeWindowPosition(hwnd);
                    Render();
                }
                return 0;
            }

            case Win32.WM_RBUTTONDOWN:
            case Win32.WM_MBUTTONDOWN:
            {
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                if (!CardClientBoundsPx().Contains(mx, my))
                    HideSearch(false);
                return 0;
            }

            case Win32.WM_CAPTURECHANGED:
                _editor.OnMouseUp();
                return 0;
            case Win32.WM_LBUTTONUP:
                _editor.OnMouseUp();
                if (Win32.GetCapture() == hwnd) Win32.ReleaseCapture();
                return 0;

            case Win32.WM_RBUTTONUP:
            {
                int mx = (short)(lParam & 0xFFFF);
                int my = (short)((lParam >> 16) & 0xFFFF);
                if (!CardClientBoundsPx().Contains(mx, my))
                {
                    HideSearch(false);
                    return 0;
                }
                if (_editorRect.Contains(mx, my))
                {
                    var pt = new Win32.POINT { X = mx, Y = my };
                    Win32.ClientToScreen(hwnd, ref pt);
                    _menuOpen = true;
                    _editor.ShowContextMenu(pt.X, pt.Y, onChanged: Render, onClosed: () =>
                    {
                        _menuOpen = false;
                        RefocusAfterMenuClose();
                        Render();
                    });
                    return 0;
                }
                int h = HitTestRow(mx, my);
                if (h >= 0)
                {
                    _selected = h;
                    Render();
                    var pt = new Win32.POINT { X = mx, Y = my };
                    Win32.ClientToScreen(hwnd, ref pt);
                    ShowRowMenu(_rows[h], pt.X, pt.Y);
                }
                return 0;
            }

            case Win32.WM_MOUSEWHEEL:
            {
                int delta = (short)((long)wParam >> 16);
                if (AiPanelOpen) { HandleAiWheel(delta); return 0; }
                if (_listScroll.Max > 0.5f && _listScroll.AddWheelDelta(delta, RowH * 2.2f))
                {
                    _listScroll.Step(Stopwatch.GetTimestamp());
                    if (Win32.GetCursorPos(out var cp))
                    {
                        Win32.ScreenToClient(hwnd, ref cp);
                        _hover = HitTestRow(cp.X, cp.Y);
                    }
                    Render();
                    if (_listScroll.IsAnimating) StartAnimTimer();
                }
                return 0;
            }

            case Win32.WM_IME_STARTCOMPOSITION:
            case Win32.WM_IME_COMPOSITION:
            case Win32.WM_IME_ENDCOMPOSITION:
                if (_editor.HandleImeMessage(hwnd, msg, wParam, lParam))
                {
                    OnQueryTextChanged();
                    // Paint updates CaretPoint; the candidate window follows that caret, not the window edge.
                    _editor.UpdateImeWindowPosition(hwnd);
                    return 0;
                }
                break;

            case Win32.WM_SYSCHAR when (int)wParam is 0x0D or (>= '1' and <= '9'):
                return 0;

            case Win32.WM_KEYDOWN:
            case Win32.WM_SYSKEYDOWN:
            {
                int vk = (int)wParam;
                bool ctrl = Win32.IsCtrlDown();
                bool shift = Win32.IsShiftDown();
                bool alt = Win32.IsAltDown() || (msg == Win32.WM_SYSKEYDOWN && (lParam & (1 << 29)) != 0);
                if (msg == Win32.WM_SYSKEYDOWN && (!alt || vk is not (0x0D or (>= '1' and <= '9'))))
                    break;

                if (_editor.IsComposing) return 0;

                if (vk == 0x1B) // Esc
                {
                    if (AiPanelOpen) { ReturnToResults(); return 0; }
                    HideSearch(true);
                    return 0;
                }
                if (alt && vk == 0x0D) // Alt+Enter -> AI QuickSearch
                {
                    _ = SubmitAiAsync(_intent.Subject);
                    return 0;
                }
                if (ctrl && vk == 'H')
                {
                    _ = OpenHistoryAsync();
                    return 0;
                }
                if (ctrl && vk == 'D' && !AiPanelOpen)
                {
                    _host.Search.Settings.DetailsVisible = !_host.Search.Settings.DetailsVisible;
                    try { _host.Search.SaveSettings(); }
                    catch (Exception ex) { _status = ex.Message; }
                    Render();
                    return 0;
                }
                if (ctrl && vk == 'L')
                {
                    if (AiPanelOpen) ReturnToResults();
                    _editor.SelectAll();
                    Render();
                    return 0;
                }
                if (AiPanelOpen)
                {
                    if (HandleAiKeyDown(vk, ctrl, shift, alt)) return 0;
                    if (alt && vk is >= '1' and <= '6')
                    {
                        SelectFilter(vk - '1');
                        return 0;
                    }
                    if (_editor.HandleKeyDown(vk, ctrl, shift))
                    {
                        CloseAiPanelState();
                        _caretOn = true;
                        Render();
                        _editor.UpdateImeWindowPosition(hwnd);
                    }
                    return 0;
                }
                if (alt && vk >= '1' && vk <= '6')
                {
                    SelectFilter(vk - '1');
                    return 0;
                }
                // Tab: chain math/translate if available; otherwise cycle quiet category filter (User Choice A2!)
                if (vk == 0x09 && !alt)
                {
                    if (!ctrl && !shift && ResultsAreCurrent && _selected >= 0 && _selected < _rows.Count && _rows[_selected].TabFillText is { Length: > 0 } fill)
                    {
                        _editor.Text = fill;
                        _editor.MoveCaretToEnd();
                        Render();
                        return 0;
                    }
                    SelectFilter((_filterIdx + (shift ? FilterIds.Length - 1 : 1)) % FilterIds.Length);
                    return 0;
                }

                if (vk == 0x26 || vk == 0x28) // Up / Down
                {
                    _navigated = true;
                    if (_rows.Count > 0)
                    {
                        _selected = Math.Clamp(_selected + (vk == 0x28 ? 1 : -1), 0, _rows.Count - 1);
                        EnsureSelectionInView(animate: true);
                        Render();
                    }
                    return 0;
                }
                if (vk == 0x0D) // Enter
                {
                    _ = OpenCurrentAsync(reveal: ctrl && !shift, runAsAdmin: ctrl && shift);
                    return 0;
                }
                if (vk == 0x08 && !ctrl && !alt && _filterIdx != 0 && _editor.Text.Length == 0)
                {
                    SelectFilter(0);
                    return 0;
                }
                string before = _editor.Text;
                ResetCaretBlink();
                if (_editor.HandleKeyDown(vk, ctrl, shift))
                {
                    if (_editor.Text == before) Render();
                    _editor.UpdateImeWindowPosition(hwnd);
                }
                return 0;
            }

            case Win32.WM_CHAR:
            {
                char ch = (char)wParam;
                if (AiPanelOpen && !char.IsControl(ch)) CloseAiPanelState();
                ResetCaretBlink();
                if (!AiPanelOpen && _editor.HandleChar(ch)) _editor.UpdateImeWindowPosition(hwnd);
                return 0;
            }
        }
        return Win32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void EnsureClass()
    {
        if (_registered) return;
        _registered = true;
        var wc = new Win32.WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEXW>(),
            style = Win32.CS_HREDRAW | Win32.CS_VREDRAW | Win32.CS_DBLCLKS,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticProc),
            hInstance = Win32.GetModuleHandleW(null),
            hCursor = Win32.LoadCursorW(0, Win32.IDC_ARROW),
            lpszClassName = ClassName
        };
        Win32.RegisterClassExW(ref wc);
    }

    private static readonly Win32.WndProc StaticProc = (h, m, w, l) =>
        _active != null && _active._hwnd == h ? _active.WndProc(h, m, w, l) : Win32.DefWindowProcW(h, m, w, l);
}
