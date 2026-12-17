using System.Drawing;
using STools.Platform.Windows;

namespace STools.Desktop.NativeUi;

/// <summary>
/// Full-featured custom-drawn text input engine with Win32 IME (Microsoft Pinyin / Sogou / Rime) composition,
/// candidate window positioning, clipboard copy/paste, selection, single-line & multi-line editing, and password masking.
/// </summary>
internal sealed class ImeTextInput
{
    private readonly record struct UndoSnapshot(string Text, int Caret, int SelAnchor);
    private readonly Action<string> _writeClipboard;

    public ImeTextInput() : this(static value => WindowsClipboard.SetText(value)) { }
    internal ImeTextInput(Action<string> writeClipboard) => _writeClipboard = writeClipboard;

    private string _text = "";
    private int _caret;
    private int _selAnchor;
    private string _composition = "";
    private bool _composing;
    private float _scrollX;
    private float _scrollY;
    private bool _dragging;
    private long _lastDoubleClickTick;
    private PointF _lastDoubleClickPt;
    private long _lastTypingUndoTick;
    private readonly List<UndoSnapshot> _undo = [];
    private readonly List<UndoSnapshot> _redo = [];
    private RectangleF _lastDrawRect;
    private float _lastFontPx = 14f;
    private bool _lastMono;

    public bool MultiLine { get; set; }
    public bool Password { get; set; }
    public bool ReadOnly { get; set; }
    public string Placeholder { get; set; } = "";
    public bool IsComposing => _composing;
    public string CompositionText => DisplayString(_composition);
    /// <summary>Committed text plus the in-progress IME composition, for live search.</summary>
    public string LiveText => _composing && _composition.Length > 0
        ? _text.Insert(Math.Clamp(_caret, 0, _text.Length), _composition)
        : _text;
    public int Caret => _caret;
    public bool HasSelection => _caret != _selAnchor;
    public bool CanUndo => !ReadOnly && _undo.Count > 0;
    public bool CanRedo => !ReadOnly && _redo.Count > 0;

    public event Action? TextChanged;

    public string Text
    {
        get => _text;
        set
        {
            string norm = Normalize(value ?? "");
            if (_text == norm) return;
            if (!ReadOnly && _text.Length > 0) PushUndoSnapshot(coalesce: false);
            _text = norm;
            _caret = _text.Length;
            _selAnchor = _caret;
            _scrollX = 0;
            _scrollY = 0;
            TextChanged?.Invoke();
        }
    }

    public void SetTextSilent(string value)
    {
        // A popup can destroy its HWND before WM_IME_ENDCOMPOSITION reaches this editor.
        SetComposition("");
        _text = Normalize(value ?? "");
        _caret = _text.Length;
        _selAnchor = _caret;
        _undo.Clear();
        _redo.Clear();
        _lastTypingUndoTick = 0;
    }

    private void PushUndoSnapshot(bool coalesce)
    {
        _redo.Clear();
        long now = Environment.TickCount64;
        if (coalesce && _undo.Count > 0 && now - _lastTypingUndoTick <= 420)
        {
            _lastTypingUndoTick = now;
            return;
        }
        if (_undo.Count >= 64) _undo.RemoveAt(0);
        _undo.Add(new UndoSnapshot(_text, _caret, _selAnchor));
        _lastTypingUndoTick = coalesce ? now : 0;
    }

    public bool Undo()
    {
        if (!CanUndo) return false;
        var snap = _undo[^1];
        _undo.RemoveAt(_undo.Count - 1);
        if (_redo.Count >= 64) _redo.RemoveAt(0);
        _redo.Add(new UndoSnapshot(_text, _caret, _selAnchor));
        _lastTypingUndoTick = 0;
        _text = snap.Text;
        _caret = Math.Clamp(snap.Caret, 0, _text.Length);
        _selAnchor = Math.Clamp(snap.SelAnchor, 0, _text.Length);
        TextChanged?.Invoke();
        return true;
    }

    public bool Redo()
    {
        if (!CanRedo) return false;
        var snap = _redo[^1];
        _redo.RemoveAt(_redo.Count - 1);
        if (_undo.Count >= 64) _undo.RemoveAt(0);
        _undo.Add(new UndoSnapshot(_text, _caret, _selAnchor));
        _lastTypingUndoTick = 0;
        _text = snap.Text;
        _caret = Math.Clamp(snap.Caret, 0, _text.Length);
        _selAnchor = Math.Clamp(snap.SelAnchor, 0, _text.Length);
        TextChanged?.Invoke();
        return true;
    }

    public void SelectAll()
    {
        _selAnchor = 0;
        _caret = _text.Length;
    }

    public void MoveCaretToEnd()
    {
        _caret = _text.Length;
        _selAnchor = _caret;
    }

    private string Normalize(string s)
    {
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');
        return MultiLine ? s : s.Replace('\n', ' ');
    }

    private string DisplayString(string raw) => Password ? new string('●', raw.Length) : raw;

    private (int Start, int End) SelectionRange() => _selAnchor <= _caret ? (_selAnchor, _caret) : (_caret, _selAnchor);

    private void DeleteSelectionInternal()
    {
        if (!HasSelection) return;
        var (a, b) = SelectionRange();
        _text = _text.Remove(a, b - a);
        _caret = a;
        _selAnchor = a;
    }

    private bool TryCopySelection()
    {
        if (Password || !HasSelection) return false;
        var (a, b) = SelectionRange();
        try { _writeClipboard(_text[a..b]); }
        catch { return false; }
        return true;
    }

    private bool TryCutSelection()
    {
        if (ReadOnly || !TryCopySelection()) return false;
        PushUndoSnapshot(coalesce: false);
        DeleteSelectionInternal();
        TextChanged?.Invoke();
        return true;
    }

    private void InsertInternal(string insert, bool coalesceUndo = false)
    {
        if (ReadOnly || string.IsNullOrEmpty(insert)) return;
        string clean = Normalize(insert);
        PushUndoSnapshot(coalesce: coalesceUndo && !HasSelection && clean.Length == 1 && !char.IsWhiteSpace(clean[0]));
        DeleteSelectionInternal();
        _text = _text.Insert(_caret, clean);
        _caret += clean.Length;
        _selAnchor = _caret;
        TextChanged?.Invoke();
    }

    internal void SetComposition(string value)
    {
        _composition = value;
        _composing = value.Length > 0;
    }

    public bool HandleImeMessage(nint hwnd, int msg, nint wParam, nint lParam)
    {
        if (ReadOnly) return false;
        if (msg == Win32.WM_IME_STARTCOMPOSITION)
        {
            _composing = true;
            _composition = "";
            UpdateImeWindowPosition(hwnd);
            return true;
        }
        if (msg == Win32.WM_IME_COMPOSITION)
        {
            long lp = lParam;
            nint himc = Win32.ImmGetContext(hwnd);
            if (himc != 0)
            {
                try
                {
                    if ((lp & Win32.GCS_RESULTSTR) != 0)
                    {
                        string committed = Win32.GetImeString(himc, Win32.GCS_RESULTSTR);
                        _composition = "";
                        if (committed.Length > 0) InsertInternal(committed);
                    }
                    if ((lp & Win32.GCS_COMPSTR) != 0)
                    {
                        SetComposition(Win32.GetImeString(himc, Win32.GCS_COMPSTR));
                    }
                }
                finally { Win32.ImmReleaseContext(hwnd, himc); }
            }
            UpdateImeWindowPosition(hwnd);
            return true;
        }
        if (msg == Win32.WM_IME_ENDCOMPOSITION)
        {
            SetComposition("");
            return true;
        }
        return false;
    }

    public bool HandleChar(char ch)
    {
        if (ReadOnly || _composing) return false;
        if (ch == '\r')
        {
            if (MultiLine) { InsertInternal("\n"); return true; }
            return false;
        }
        if (char.IsControl(ch)) return false;
        InsertInternal(ch.ToString(), coalesceUndo: true);
        return true;
    }

    public bool HandleKeyDown(int vk, bool ctrl, bool shift)
    {
        if (_composing) return false;

        if (ctrl && !shift && vk == 'Z') return Undo();
        if ((ctrl && vk == 'Y') || (ctrl && shift && vk == 'Z')) return Redo();
        if (ctrl && vk == 'A') { SelectAll(); return true; }
        if (ctrl && vk == 'C')
        {
            TryCopySelection();
            return true;
        }
        if (ctrl && vk == 'X')
        {
            TryCutSelection();
            return true;
        }
        if (ctrl && vk == 'V')
        {
            if (!ReadOnly)
            {
                string clip = WindowsClipboard.GetText();
                if (!string.IsNullOrEmpty(clip)) InsertInternal(clip);
            }
            return true;
        }

        switch (vk)
        {
            case 0x08: // Backspace
                if (ReadOnly) return true;
                if (HasSelection) { PushUndoSnapshot(coalesce: false); DeleteSelectionInternal(); TextChanged?.Invoke(); }
                else if (_caret > 0)
                {
                    PushUndoSnapshot(coalesce: !ctrl);
                    int target = ctrl ? PrevWordBoundary(_caret) : PreviousScalar(_text, _caret);
                    _text = _text.Remove(target, _caret - target);
                    _caret = target;
                    _selAnchor = _caret;
                    TextChanged?.Invoke();
                }
                return true;

            case 0x2E: // Delete
                if (ReadOnly) return true;
                if (HasSelection) { PushUndoSnapshot(coalesce: false); DeleteSelectionInternal(); TextChanged?.Invoke(); }
                else if (_caret < _text.Length)
                {
                    PushUndoSnapshot(coalesce: !ctrl);
                    int target = ctrl ? NextWordBoundary(_caret) : NextScalar(_text, _caret);
                    _text = _text.Remove(_caret, target - _caret);
                    _selAnchor = _caret;
                    TextChanged?.Invoke();
                }
                return true;

            case 0x25: // Left
                if (!shift && HasSelection) _caret = SelectionRange().Start;
                else if (_caret > 0) _caret = ctrl ? PrevWordBoundary(_caret) : PreviousScalar(_text, _caret);
                if (!shift) _selAnchor = _caret;
                return true;

            case 0x27: // Right
                if (!shift && HasSelection) _caret = SelectionRange().End;
                else if (_caret < _text.Length) _caret = ctrl ? NextWordBoundary(_caret) : NextScalar(_text, _caret);
                if (!shift) _selAnchor = _caret;
                return true;

            case 0x24: // Home
                if (MultiLine && !ctrl)
                {
                    int nl = _text.LastIndexOf('\n', Math.Max(0, _caret - 1));
                    _caret = nl < 0 ? 0 : nl + 1;
                }
                else _caret = 0;
                if (!shift) _selAnchor = _caret;
                return true;

            case 0x23: // End
                if (MultiLine && !ctrl)
                {
                    int nl = _text.IndexOf('\n', _caret);
                    _caret = nl < 0 ? _text.Length : nl;
                }
                else _caret = _text.Length;
                if (!shift) _selAnchor = _caret;
                return true;

            case 0x26 when MultiLine: // Up
                MoveVertical(-1, shift);
                return true;

            case 0x28 when MultiLine: // Down
                MoveVertical(1, shift);
                return true;
        }
        return false;
    }

    private void MoveVertical(int delta, bool shift)
    {
        var lines = GetLineStarts();
        int curLine = FindLineIndex(lines, _caret);
        int col = _caret - lines[curLine];
        int nextLine = Math.Clamp(curLine + delta, 0, lines.Count - 1);
        int nextLen = (nextLine + 1 < lines.Count ? lines[nextLine + 1] - 1 : _text.Length) - lines[nextLine];
        _caret = ScalarBoundary(lines[nextLine] + Math.Min(col, nextLen));
        if (!shift) _selAnchor = _caret;
    }

    private int ScalarBoundary(int index) =>
        index > 0 && index < _text.Length && char.IsSurrogatePair(_text, index - 1) ? index + 1 : index;

    private static int PreviousScalar(string text, int index)
    {
        if (index <= 1) return 0;
        if (char.IsLowSurrogate(text[index - 1]) && char.IsHighSurrogate(text[index - 2]))
            return index - 2;
        return index - 1;
    }

    private static int NextScalar(string text, int index)
    {
        if (index >= text.Length) return text.Length;
        if (index + 1 < text.Length && char.IsHighSurrogate(text[index]) && char.IsLowSurrogate(text[index + 1]))
            return index + 2;
        return index + 1;
    }

    private int PrevWordBoundary(int pos)
    {
        int i = Math.Max(0, pos - 1);
        while (i > 0 && char.IsWhiteSpace(_text[i])) i--;
        while (i > 0 && !char.IsWhiteSpace(_text[i - 1]) && _text[i - 1] != '\\' && _text[i - 1] != '/') i--;
        if (i > 0 && char.IsLowSurrogate(_text[i]) && char.IsHighSurrogate(_text[i - 1])) i--;
        return i;
    }

    private int NextWordBoundary(int pos)
    {
        int i = pos;
        while (i < _text.Length && !char.IsWhiteSpace(_text[i]) && _text[i] != '\\' && _text[i] != '/') i++;
        while (i < _text.Length && char.IsWhiteSpace(_text[i])) i++;
        if (i > 0 && i < _text.Length && char.IsLowSurrogate(_text[i]) && char.IsHighSurrogate(_text[i - 1])) i++;
        return i;
    }

    private static int CharTokenClass(char c)
    {
        if (char.IsWhiteSpace(c)) return 0;
        if (c is (>= '\u4E00' and <= '\u9FFF') or (>= '\u3400' and <= '\u4DBF')) return 2;
        if (char.IsLetterOrDigit(c) || c == '_') return 1;
        return 3;
    }

    private void SelectWordAt(int pos)
    {
        if (_text.Length == 0 || Password) { SelectAll(); return; }
        int p = Math.Clamp(pos, 0, _text.Length - 1);
        if (pos >= _text.Length && _text.Length > 0) p = _text.Length - 1;
        int cls = CharTokenClass(_text[p]);
        int a = p, b = p + 1;
        while (a > 0 && CharTokenClass(_text[a - 1]) == cls && _text[a - 1] != '\n') a--;
        while (b < _text.Length && CharTokenClass(_text[b]) == cls && _text[b] != '\n') b++;
        _selAnchor = a;
        _caret = b;
    }

    private void SelectLineAt(int pos)
    {
        if (!MultiLine || _text.Length == 0) { SelectAll(); return; }
        int p = Math.Clamp(pos, 0, _text.Length);
        int a = p > 0 ? _text.LastIndexOf('\n', p - 1) + 1 : 0;
        int b = _text.IndexOf('\n', p);
        if (b < 0) b = _text.Length;
        _selAnchor = a;
        _caret = b;
    }

    public void OnMouseDown(Graphics g, PointF pt, bool doubleClick)
    {
        long now = Environment.TickCount64;
        if (!doubleClick && _lastDoubleClickTick > 0 && now - _lastDoubleClickTick <= 480 &&
            MathF.Abs(pt.X - _lastDoubleClickPt.X) < 8f && MathF.Abs(pt.Y - _lastDoubleClickPt.Y) < 8f)
        {
            _lastDoubleClickTick = 0;
            _dragging = false;
            SelectLineAt(HitTestIndex(g, pt));
            return;
        }
        if (doubleClick)
        {
            _lastDoubleClickTick = now;
            _lastDoubleClickPt = pt;
            _dragging = false;
            SelectWordAt(HitTestIndex(g, pt));
            return;
        }
        _lastDoubleClickTick = 0;
        int idx = HitTestIndex(g, pt);
        _caret = idx;
        if (!Win32.IsShiftDown()) _selAnchor = idx;
        _dragging = true;
    }

    public void OnMouseMove(Graphics g, PointF pt)
    {
        if (!_dragging) return;
        if (!MultiLine && _lastDrawRect.Width > 1f)
        {
            if (pt.X < _lastDrawRect.X)
            {
                _scrollX = Math.Max(0f, _scrollX - Math.Min(36f, (_lastDrawRect.X - pt.X) * 0.55f));
            }
            else if (pt.X > _lastDrawRect.Right)
            {
                float maxScroll = Math.Max(0f, NativeDraw.MeasureText(g, DisplayString(_text), _lastFontPx, mono: _lastMono).Width - _lastDrawRect.Width + 24f);
                _scrollX = Math.Min(maxScroll, _scrollX + Math.Min(36f, (pt.X - _lastDrawRect.Right) * 0.55f));
            }
        }
        else if (MultiLine && _lastDrawRect.Height > 1f)
        {
            float lineH = _lastFontPx * 1.45f;
            float maxScroll = Math.Max(0f, GetLineStarts().Count * lineH - _lastDrawRect.Height + 6f);
            if (pt.Y < _lastDrawRect.Y)
                _scrollY = Math.Max(0f, _scrollY - Math.Min(lineH * 1.5f, (_lastDrawRect.Y - pt.Y) * 0.45f));
            else if (pt.Y > _lastDrawRect.Bottom)
                _scrollY = Math.Min(maxScroll, _scrollY + Math.Min(lineH * 1.5f, (pt.Y - _lastDrawRect.Bottom) * 0.45f));
        }
        _caret = HitTestIndex(g, pt);
    }

    public void ShowContextMenu(int screenX, int screenY, Action onChanged, Action? onClosed = null)
    {
        var items = new List<DropdownItem>();
        if (!ReadOnly)
        {
            items.Add(new DropdownItem("撤销", () => { if (Undo()) onChanged(); }, Enabled: CanUndo, Hint: "Ctrl+Z"));
            items.Add(new DropdownItem("", null, Separator: true));
            items.Add(new DropdownItem("剪切", () =>
            {
                if (TryCutSelection()) onChanged();
            }, Enabled: HasSelection && !Password, Hint: "Ctrl+X"));
        }
        items.Add(new DropdownItem("复制", () => TryCopySelection(), Enabled: HasSelection && !Password, Hint: "Ctrl+C"));
        if (!ReadOnly)
        {
            bool canPaste = !string.IsNullOrEmpty(WindowsClipboard.GetText());
            items.Add(new DropdownItem("粘贴", () =>
            {
                string clip = WindowsClipboard.GetText();
                if (!string.IsNullOrEmpty(clip))
                {
                    InsertInternal(clip);
                    onChanged();
                }
            }, Enabled: canPaste, Hint: "Ctrl+V"));
        }
        items.Add(new DropdownItem("", null, Separator: true));
        items.Add(new DropdownItem("全选", () => { SelectAll(); onChanged(); }, Enabled: _text.Length > 0, Hint: "Ctrl+A"));
        NativeDropdownMenu.Show(screenX, screenY, items, minWidthLogical: 152, onClosed: onClosed);
    }

    public void OnMouseUp() => _dragging = false;

    public void OnMouseWheel(int delta)
    {
        if (!MultiLine) return;
        float lineH = _lastFontPx * 1.45f;
        _scrollY = Math.Max(0f, _scrollY - (delta / 120f) * lineH * 2f);
    }

    private List<int> GetLineStarts()
    {
        var starts = new List<int> { 0 };
        if (MultiLine)
        {
            for (int i = 0; i < _text.Length; i++)
                if (_text[i] == '\n') starts.Add(i + 1);
        }
        return starts;
    }

    private static int FindLineIndex(List<int> starts, int index)
    {
        int line = 0;
        for (int i = 1; i < starts.Count; i++)
        {
            if (starts[i] <= index) line = i;
            else break;
        }
        return line;
    }

    private int HitTestIndex(Graphics g, PointF pt)
    {
        if (_lastDrawRect.Width <= 1f) return _text.Length;
        string disp = DisplayString(_text);
        if (!MultiLine)
        {
            float localX = pt.X - _lastDrawRect.X + _scrollX;
            return ScalarBoundary(FindCharIndexInLine(g, disp, localX));
        }
        var starts = GetLineStarts();
        float lineH = _lastFontPx * 1.45f;
        int lineIdx = Math.Clamp((int)((pt.Y - _lastDrawRect.Y + _scrollY) / lineH), 0, starts.Count - 1);
        int start = starts[lineIdx];
        int end = lineIdx + 1 < starts.Count ? starts[lineIdx + 1] - 1 : disp.Length;
        string lineText = disp.Substring(start, end - start);
        int col = FindCharIndexInLine(g, lineText, pt.X - _lastDrawRect.X);
        return ScalarBoundary(start + col);
    }

    private int FindCharIndexInLine(Graphics g, string line, float localX)
    {
        if (localX <= 0f || line.Length == 0) return 0;
        int lo = 0, hi = line.Length;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            float w = NativeDraw.MeasureText(g, line[..mid], _lastFontPx, mono: _lastMono).Width;
            if (w < localX) lo = mid + 1;
            else hi = mid;
        }
        if (lo > 0)
        {
            float wPrev = NativeDraw.MeasureText(g, line[..(lo - 1)], _lastFontPx, mono: _lastMono).Width;
            float wCur = NativeDraw.MeasureText(g, line[..lo], _lastFontPx, mono: _lastMono).Width;
            if (Math.Abs(localX - wPrev) < Math.Abs(wCur - localX)) return lo - 1;
        }
        return lo;
    }

    public PointF CaretPoint { get; private set; }

    public void UpdateImeWindowPosition(nint hwnd)
    {
        if (hwnd == 0) return;
        Win32.PositionIme(hwnd, (int)MathF.Round(CaretPoint.X), (int)MathF.Round(CaretPoint.Y + _lastFontPx + 6f));
    }

    public void Paint(Graphics g, RectangleF rect, float fontPx, NativeTheme theme, bool focused, bool showCaret = true, bool mono = false, Color? textOverride = null)
    {
        _lastDrawRect = rect;
        _lastFontPx = fontPx;
        _lastMono = mono;

        NativeDraw.WithClip(g, rect, () =>
        {
            string before = DisplayString(_text[.._caret]);
            string comp = _composing ? CompositionText : "";
            string after = DisplayString(_text[_caret..]);
            string full = before + comp + after;

            if (!MultiLine)
            {
                float caretX = MathF.Round(NativeDraw.MeasureText(g, before + comp, fontPx, mono: mono).Width);
                // Dead zone: caret blink remeasures a pixel or two and must not shove the whole string.
                const float edge = 24f;
                float viewRight = _scrollX + rect.Width - edge;
                float viewLeft = _scrollX + edge;
                if (full.Length == 0) _scrollX = 0f;
                else if (caretX > viewRight) _scrollX = MathF.Max(0f, caretX - rect.Width + edge);
                else if (caretX < viewLeft) _scrollX = MathF.Max(0f, caretX - edge);
                _scrollX = MathF.Round(_scrollX);

                float drawX = rect.X - _scrollX;
                if (full.Length == 0)
                {
                    float phShift = focused && !ReadOnly ? 5f : 0f;
                    NativeDraw.DrawText(g, Placeholder, new RectangleF(rect.X + phShift, rect.Y, Math.Max(1f, rect.Width - phShift), rect.Height),
                        fontPx, theme.Faint, mono: mono);
                }
                else
                {
                    if (focused && HasSelection && !_composing)
                    {
                        var (sa, sb) = SelectionRange();
                        float sx1 = drawX + NativeDraw.MeasureText(g, DisplayString(_text[..sa]), fontPx, mono: mono).Width;
                        float sx2 = drawX + NativeDraw.MeasureText(g, DisplayString(_text[..sb]), fontPx, mono: mono).Width;
                        float selH = fontPx + 6f;
                        NativeDraw.FillRoundRect(g, new RectangleF(sx1, rect.Y + (rect.Height - selH) * 0.5f, Math.Max(2f, sx2 - sx1), selH), 3f,
                            Color.FromArgb(theme.Dark ? 68 : 92, theme.BrandYellow));
                    }

                    NativeDraw.DrawText(g, full, new RectangleF(drawX, rect.Y, Math.Max(rect.Width + _scrollX + 60f, 2000f), rect.Height),
                        fontPx, textOverride ?? theme.Ink, mono: mono, ellipsis: false);

                    if (comp.Length > 0)
                    {
                        float cx1 = drawX + NativeDraw.MeasureText(g, before, fontPx, mono: mono).Width;
                        float cx2 = drawX + caretX;
                        float ulY = rect.Y + (rect.Height + fontPx) * 0.5f + 2f;
                        NativeDraw.DrawLine(g, cx1, ulY, cx2, ulY, theme.Ink, 1.5f);
                    }
                }

                float caretPxX = drawX + caretX + 1f;
                float caretH = Math.Min(rect.Height - 6f, fontPx + 5f);
                float caretY = rect.Y + (rect.Height - caretH) * 0.5f;
                CaretPoint = new PointF(Math.Clamp(caretPxX, rect.X, rect.Right - 2f), caretY);
                if (focused && showCaret && !ReadOnly)
                    NativeDraw.FillRoundRect(g, new RectangleF(CaretPoint.X, caretY, 1.5f, caretH), 0f, theme.Ink);
            }
            else
            {
                float lineH = fontPx * 1.45f;
                var starts = GetLineStarts();
                int caretLine = FindLineIndex(starts, _caret);
                float caretTop = caretLine * lineH;
                if (caretTop - _scrollY > rect.Height - lineH) _scrollY = caretTop - rect.Height + lineH + 4f;
                if (caretTop - _scrollY < 0f) _scrollY = Math.Max(0f, caretTop);
                float maxScroll = Math.Max(0f, starts.Count * lineH - rect.Height + 6f);
                _scrollY = Math.Clamp(_scrollY, 0f, maxScroll);

                if (full.Length == 0)
                {
                    NativeDraw.DrawText(g, Placeholder, new RectangleF(rect.X + (focused ? 4f : 0f), rect.Y, rect.Width, lineH),
                        fontPx, theme.Faint, vAlign: StringAlignment.Near, mono: mono);
                    CaretPoint = new PointF(rect.X + 1f, rect.Y + 2f);
                }
                else
                {
                    var (sa, sb) = SelectionRange();
                    for (int li = 0; li < starts.Count; li++)
                    {
                        float y = rect.Y + li * lineH - _scrollY;
                        if (y + lineH < rect.Y || y > rect.Bottom) continue;
                        int s = starts[li];
                        int e = li + 1 < starts.Count ? starts[li + 1] - 1 : _text.Length;
                        string rawLine = _text.Substring(s, e - s);
                        string lineDisp = DisplayString(rawLine);

                        if (focused && HasSelection && !_composing && sb > s && sa < e)
                        {
                            int ls = Math.Max(sa, s) - s;
                            int le = Math.Min(sb, e) - s;
                            float x1 = rect.X + NativeDraw.MeasureText(g, lineDisp[..ls], fontPx, mono: mono).Width;
                            float x2 = rect.X + NativeDraw.MeasureText(g, lineDisp[..le], fontPx, mono: mono).Width;
                            NativeDraw.FillRoundRect(g, new RectangleF(x1, y + 1f, Math.Max(4f, x2 - x1), lineH - 2f), 3f,
                                Color.FromArgb(theme.Dark ? 68 : 92, theme.BrandYellow));
                        }

                        if (li == caretLine && comp.Length > 0)
                        {
                            int col = _caret - s;
                            string lb = lineDisp[..col];
                            string la = lineDisp[col..];
                            NativeDraw.DrawText(g, lb + comp + la, new RectangleF(rect.X, y, rect.Width, lineH),
                                fontPx, textOverride ?? theme.Ink, vAlign: StringAlignment.Near, mono: mono, ellipsis: false);
                            float cx1 = rect.X + NativeDraw.MeasureText(g, lb, fontPx, mono: mono).Width;
                            float cx2 = cx1 + NativeDraw.MeasureText(g, comp, fontPx, mono: mono).Width;
                            NativeDraw.DrawLine(g, cx1, y + fontPx + 2f, cx2, y + fontPx + 2f, theme.Ink, 1.5f);
                        }
                        else
                        {
                            NativeDraw.DrawText(g, lineDisp, new RectangleF(rect.X, y, rect.Width, lineH),
                                fontPx, textOverride ?? theme.Ink, vAlign: StringAlignment.Near, mono: mono, ellipsis: false);
                        }
                    }

                    int curCol = _caret - starts[caretLine];
                    string curBefore = DisplayString(_text.Substring(starts[caretLine], curCol)) + comp;
                    float cx = rect.X + NativeDraw.MeasureText(g, curBefore, fontPx, mono: mono).Width;
                    float cy = rect.Y + caretLine * lineH - _scrollY + 1f;
                    CaretPoint = new PointF(cx, cy);
                }

                if (focused && showCaret && !ReadOnly)
                    NativeDraw.FillRoundRect(g, new RectangleF(CaretPoint.X, CaretPoint.Y, 1.5f, fontPx + 3f), 0f, theme.Ink);
            }
        });
    }
}
