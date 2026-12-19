using System.Drawing;
using STools.Desktop.NativeUi;
using STools.Features.ClipboardHistory;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>
/// Checks text metrics, native window DPI messages and off-screen rendering in both themes.
/// </summary>
internal static class RenderCheckRunner
{
    private static readonly float[] TextScales = [1f, 1.25f, 1.5f, 1.75f, 2f, 2.25f, 2.5f, 3f];

    public static int Run(string outDir)
    {
        Directory.CreateDirectory(outDir);
        VerifyEditorState();
        VerifyTextRendering();
        var dispatcher = NativeDispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new NativeSynchronizationContext(dispatcher));

        var fixture = Directory.CreateDirectory(Path.Combine(outDir, "_render_search")).FullName;
        Environment.SetEnvironmentVariable("STOOLS_TEST_SEARCH_ROOT", fixture);
        using var host = new AppHost(hotkeys: HotkeyRegistry.CreateForPreview());
        host.Search.Settings.EnableNtfsFastIndex = false;
        VerifyOverlayCleanup();
        SearchWindow.VerifyAiCopy(host);
        VerifyShortcutFocusLoss(host);
        VerifyMainDpiChanges(host);
        VerifyFluidLayout(host);
        const float scale = 1.5f;

        void RenderPopup(string name, int w, int h, Action<Graphics> draw, bool dark)
        {
            NativeTheme.IsDark = dark;
            using var bmp = new Bitmap(w, h);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(dark ? Color.FromArgb(255, 24, 23, 22) : Color.FromArgb(255, 238, 235, 229));
                draw(g);
            }
            bmp.SavePng(Path.Combine(outDir, name));
        }

        void RenderLayeredPopup(string name, int w, int h, Action<Graphics, LayeredDib> draw, bool dark)
        {
            NativeTheme.IsDark = dark;
            using var surface = new LayeredDib(w, h);
            surface.ClearTransparent();
            using (var g = Graphics.FromImage(surface.Canvas))
                draw(g, surface);
            RenderPopup(name, w, h, g => g.DrawImageUnscaled(surface.Canvas, 0, 0), dark);
        }

        // 1. 「一线」SearchWindow: Empty Bar (Light & Dark)
        using var search = new SearchWindow(host);
        foreach (bool dark in new[] { false, true })
        {
            var (w, h) = search.ConfigureForRenderCheck("", 0, [], "", 0, scale);
            RenderLayeredPopup(dark ? "search_empty_dark.png" : "search_empty_light.png", w, h, (g, surface) => search.RenderToGraphics(g, scale, surface), dark);
        }

        // 2. 「一线」SearchWindow: Typed Results + Weight Highlight + Inline Math (Light & Dark)
        var sampleRows = new[]
        {
            new SearchRow { Id = "1", Title = "Visual Studio Code", Detail = @"C:\Program Files\Microsoft VS Code\Code.exe", SubtitleOverride = @"C:\Program Files\Microsoft VS Code", Kind = "应用" },
            new SearchRow { Id = "2", Title = "STools.Desktop.csproj", Detail = @"C:\Example\STools\src\STools.Desktop\STools.Desktop.csproj", SubtitleOverride = @"C:\Example\STools\src\STools.Desktop", Kind = "文件" },
            new SearchRow { Id = "3", Title = "框选翻译", Detail = "Alt+W", SubtitleOverride = "截图识别并覆写译文", Kind = "操作" },
            new SearchRow { Id = "4", Title = "AI 随手搜：Visual Studio Code 常用快捷键", Detail = "Visual Studio Code 常用快捷键", SubtitleOverride = "回车联网或调用模型回答", Kind = "AI", IsAi = true },
        };
        foreach (bool dark in new[] { false, true })
        {
            var (w, h) = search.ConfigureForRenderCheck("code", 0, sampleRows, "= 4608", 0, scale);
            RenderLayeredPopup(dark ? "search_results_dark.png" : "search_results_light.png", w, h, (g, surface) => search.RenderToGraphics(g, scale, surface), dark);
        }

        // 3. 「一线」SearchWindow: Tab Silent Category Filter
        {
            var (w, h) = search.ConfigureForRenderCheck("code", 1, [sampleRows[0]], "", 0, scale);
            RenderLayeredPopup("search_tab_filter_light.png", w, h, (g, surface) => search.RenderToGraphics(g, scale, surface), false);
        }

        // 4. 「一线」ClipboardWindow (Light & Dark)
        using var clip = new ClipboardWindow(host);
        var now = DateTime.UtcNow;
        var clipEntries = new List<ClipboardEntry>
        {
            new("c1", "#FFC72C", "SinE 品牌黄", "Figma", true, now.AddMinutes(-2)),
            new("c2", "dotnet test tests/STools.Rebuild.Tests/STools.Rebuild.Tests.csproj -c Release -nologo", "", "WindowsTerminal", false, now.AddMinutes(-8)),
            new("c3", "STools v0.6.0 采用纯原生自绘「一线」界面，常驻内存大幅下降，弹窗关闭即刻释放全部显存与位图。", "", "Notes", false, now.AddMinutes(-19)),
            new("c4", "", "", "Explorer", false, now.AddHours(-1), ClipboardEntryKind.Files, FilePaths: [@"D:\Releases\STools-0.6.0-Setup-win-x64.exe", @"D:\Releases\SHA256SUMS.txt"]),
        };
        foreach (bool dark in new[] { false, true })
        {
            var (w, h) = clip.ConfigureForRenderCheck(clipEntries, 2, 0, scale);
            RenderLayeredPopup(dark ? "clipboard_dark.png" : "clipboard_light.png", w, h, (g, surface) => clip.RenderToGraphics(g, scale, surface), dark);
        }
        {
            var (w, h) = clip.ConfigureForRenderCheck(clipEntries, 0, 0, scale);
            RenderLayeredPopup("clipboard_color_light.png", w, h, (g, surface) => clip.RenderToGraphics(g, scale, surface), false);
        }

        // 5. Brightness OSD (Light & Dark, top-left vertical bar)
        using var osd = new BrightnessOsd();
        foreach (bool dark in new[] { false, true })
        {
            var (w, h) = BrightnessOsd.SurfaceSize(scale);
            RenderLayeredPopup(dark ? "osd_dark.png" : "osd_light.png", w, h, (g, surface) => osd.RenderToGraphics(g, scale, 68, surface), dark);
        }

        // 6. MainWindow pages (Home Light/Dark with realistic enabled tools, Search, Devices, ContextMenu, Settings)
        foreach (var key in new[] { host.Search.Key, host.Translation.Key, host.Clipboard.Key, host.Brightness.Key })
            if (!host.Tools.SetEnabled(key, true))
                throw new InvalidOperationException($"Could not enable {key} for rendering: {host.Tools.Get(key).Error}");
        void RenderMain(string file, string pageKey, bool dark, int width = 1000, int height = 630,
            float dpiScale = scale, int selectRowIndex = -1) =>
            RenderMainPixels(file, pageKey, dark, (int)MathF.Round(width * dpiScale), (int)MathF.Round(height * dpiScale), dpiScale, selectRowIndex);

        void RenderMainPixels(string file, string pageKey, bool dark, int mw, int mh, float dpiScale, int selectRowIndex)
        {
            host.Tools.Settings.Theme = dark ? "Dark" : "Light";
            NativeTheme.IsDark = dark;
            using var main = new MainWindow(host, pageKey);
            using var dib = new LayeredDib(mw, mh);
            main.RenderToDib(dib, mw, mh, dpiScale);
            if (selectRowIndex >= 0)
            {
                main.SelectRowForRenderCheck(selectRowIndex);
                main.RenderToDib(dib, mw, mh, dpiScale);
            }
            if (pageKey == "Search")
                VerifySearchPageLabels(main, dib.Canvas, dpiScale);
            dib.Canvas.SavePng(Path.Combine(outDir, file));
            main.Close();
        }

        RenderMain("main_home_light.png", "Home", false);
        RenderMain("main_home_dark.png", "Home", true);
        RenderMain("main_home_selected_light.png", "Home", false, selectRowIndex: 0);
        RenderMain("main_home_selected_dark.png", "Home", true, selectRowIndex: 0);
        RenderMain("main_search_light.png", "Search", false);
        RenderMain("main_search_dark.png", "Search", true);
        RenderMain("main_search_selected_light.png", "Search", false, selectRowIndex: 2);
        RenderMain("main_translation_light.png", "Translation", false, selectRowIndex: 1);
        RenderMain("main_clipboard_light.png", "ClipboardHistory", false);
        RenderMain("main_brightness_light.png", "Brightness", false);
        RenderMain("main_qrscan_light.png", "QrScan", false);
        RenderMain("main_devices_light.png", "Devices", false);
        RenderMain("main_keymouse_light.png", "KeyMouse", false);
        RenderMain("main_contextmenu_light.png", "ContextMenu", false);
        RenderMain("main_aiservices_light.png", "AiServices", false);
        RenderMain("main_shortcuts_light.png", "Shortcuts", false);
        RenderMain("main_settings_light.png", "Settings", false);
        RenderMain("main_settings_wide_light.png", "Settings", false, 1600, 900, 1.0f);
        RenderMain("main_contextmenu_wide_light.png", "ContextMenu", false, 1600, 900, 1.0f);
        RenderMain("main_settings_compact_dark.png", "Settings", true, 640, 460);
        RenderMain("main_aiservices_compact_light.png", "AiServices", false, 640, 460);

        // Multi-DPI sharpness and geometry matrix
        RenderMain("dpi_100_home_light.png", "Home", false, 1000, 630, 1.0f, selectRowIndex: 0);
        RenderMain("dpi_125_home_light.png", "Home", false, 1000, 630, 1.25f, selectRowIndex: 0);
        RenderMain("dpi_150_home_light.png", "Home", false, 1000, 630, 1.5f, selectRowIndex: 0);
        RenderMain("dpi_175_home_light.png", "Home", false, 1000, 630, 1.75f, selectRowIndex: 0);
        RenderMain("dpi_200_home_light.png", "Home", false, 1000, 630, 2.0f, selectRowIndex: 0);
        RenderMain("dpi_100_search_light.png", "Search", false, 1000, 630, 1.0f, selectRowIndex: 1);
        RenderMain("dpi_125_search_light.png", "Search", false, 1000, 630, 1.25f, selectRowIndex: 1);

        // Use each display's physical work area for sizing and its DPI for drawing.
        (int Width, int Height, int Percent)[] displays =
        [
            (1366, 768, 100), (1366, 768, 125), (1366, 768, 150),
            (1920, 1080, 100), (1920, 1080, 125), (1920, 1080, 150), (1920, 1080, 200),
            (2560, 1440, 125), (2560, 1440, 150), (3440, 1440, 125),
            (3840, 2160, 150), (3840, 2160, 175), (3840, 2160, 200),
            (3840, 2160, 225), (3840, 2160, 250), (3840, 2160, 300)
        ];
        // Settings remain editable with the tool off. Exercise that state explicitly,
        // including when the default global search hotkey was available during setup.
        if (!host.Tools.SetEnabled(host.Search.Key, false))
            throw new InvalidOperationException("Could not disable Search for the settings render check.");
        Directory.CreateDirectory(Path.Combine(outDir, "display-matrix"));
        foreach (var (width, height, percent) in displays)
        {
            float displayScale = percent / 100f;
            var work = new Rectangle(0, 0, width, height - (int)MathF.Round(48f * displayScale));
            var mainBounds = MainWindow.InitialBounds(work, displayScale, 1000f, 630f);
            var searchSize = search.ConfigureForRenderCheck("code", 0, sampleRows, "= 4608", 0, displayScale, work.Size);
            var clipboardSize = clip.ConfigureForRenderCheck(clipEntries, 2, 0, displayScale, work.Size);
            if (!work.Contains(mainBounds) || searchSize.Width > work.Width || searchSize.Height > work.Height ||
                clipboardSize.Width > work.Width || clipboardSize.Height > work.Height)
                throw new InvalidOperationException($"Window exceeds the work area at {width}x{height}, {percent}%.");

            foreach (bool dark in new[] { false, true })
            {
                string theme = dark ? "dark" : "light";
                string prefix = Path.Combine("display-matrix", $"{width}x{height}_{percent}_{theme}");
                RenderMainPixels(prefix + "_main.png", "Home", dark, mainBounds.Width, mainBounds.Height, displayScale, 0);
                RenderMainPixels(prefix + "_search_settings_off.png", "Search", dark, mainBounds.Width, mainBounds.Height, displayScale, -1);
                if ((width, percent) is (1366, 150) or (1920, 100) or (2560, 125) or (3440, 125) or (3840, 200))
                    RenderMainPixels(prefix + "_main_maximized.png", "Home", dark, work.Width, work.Height, displayScale, 0);
                RenderLayeredPopup(prefix + "_search.png", searchSize.Width, searchSize.Height,
                    (g, surface) => search.RenderToGraphics(g, displayScale, surface), dark);
                RenderLayeredPopup(prefix + "_clipboard.png", clipboardSize.Width, clipboardSize.Height,
                    (g, surface) => clip.RenderToGraphics(g, displayScale, surface), dark);
            }
        }

        NativeDraw.DisposeCachedFonts();
        dispatcher.Dispose();
        return 0;
    }

    private static void VerifySearchPageLabels(MainWindow main, Bitmap bitmap, float scale)
    {
        var children = main.CurrentPage!.Root.Children;
        var row = children.OfType<UiRow>().Single(r => r.Title == "即时计算");
        var section = children.OfType<UiSection>().Single(s => s.Title == "内联工具");
        CheckLabel(row.Bounds, row.InsetH, row.Title);
        CheckLabel(section.Bounds, section.InsetH, section.Title);

        void CheckLabel(RectangleF bounds, float inset, string title)
        {
            // Sample only the first four glyphs, away from controls and the divider.
            int x0 = (int)MathF.Round((bounds.X + inset) * scale);
            int x1 = x0 + (int)MathF.Ceiling(56f * scale);
            int y0 = (int)MathF.Ceiling(bounds.Top * scale) + 1;
            int y1 = (int)MathF.Floor(bounds.Bottom * scale) - 2;
            var ink = NativeTheme.Current.Ink;
            int solid = 0;
            for (int y = y0; y < y1; y++)
            for (int x = x0; x < x1; x++)
            {
                var pixel = bitmap.GetPixel(x, y);
                if (Math.Abs(pixel.R - ink.R) <= 8 && Math.Abs(pixel.G - ink.G) <= 8 && Math.Abs(pixel.B - ink.B) <= 8)
                    solid++;
            }
            if (solid < 12 * scale * scale)
                throw new InvalidOperationException($"Missing primary text strokes in '{title}' at {scale:P0}, dark={NativeTheme.IsDark}.");
        }
    }

    private static void VerifyEditorState()
    {
        bool busy = true;
        string? copied = null;
        var editor = new ImeTextInput(value =>
        {
            if (busy) throw new InvalidOperationException("Synthetic clipboard contention");
            copied = value;
        });
        editor.SetTextSilent("剪切");
        editor.SelectAll();
        editor.HandleKeyDown('X', ctrl: true, shift: false);
        if (editor.Text != "剪切" || !editor.HasSelection || editor.CanUndo)
            throw new InvalidOperationException("Failed cut modified the selection or undo history.");
        busy = false;
        editor.HandleKeyDown('X', ctrl: true, shift: false);
        if (copied != "剪切" || editor.Text != "" || !editor.Undo() || editor.Text != "剪切")
            throw new InvalidOperationException("Successful cut must be undoable.");

        editor.HandleImeMessage(0, Win32.WM_IME_STARTCOMPOSITION, 0, 0);
        editor.SetComposition("pin");
        editor.Password = true;
        if (editor.CompositionText != "●●●")
            throw new InvalidOperationException("Password editor leaked preedit text.");
        editor.Password = false;
        editor.SetTextSilent("saved");
        if (editor.IsComposing || !editor.HandleChar('A') || editor.LiveText != "savedA")
            throw new InvalidOperationException("A reopened popup retained stale IME composition.");

        editor.MultiLine = true;
        editor.SetTextSilent("a\n😀");
        editor.HandleKeyDown(0x26, false, false); // Up to column 1
        editor.HandleKeyDown(0x28, false, false); // Down onto a surrogate pair
        editor.HandleKeyDown(0x08, false, false);
        if (editor.Text != "a\n")
            throw new InvalidOperationException("Vertical navigation split a surrogate pair.");
    }

    private sealed class HiddenOverlay() : NativeOverlayWindowBase(new Rectangle(0, 0, 8, 8), 0, noActivate: true)
    {
        public int CloseCount { get; private set; }
        public bool SurfaceReleased => Surface.Canvas.IsDisposed;
        protected override void OnDisposed() => CloseCount++;
    }

    private static void VerifyOverlayCleanup()
    {
        // Exercise the real window proc without capturing the desktop or activating a window.
        foreach (bool directDestroy in new[] { false, true })
        {
            using var pin = new HiddenOverlay();
            using var strip = new NativeActionStrip(pin.Handle, _ => { }, () => { }, () => { }, pin.Close, () => { }, () => { });
            if (directDestroy) Win32.DestroyWindow(pin.Handle);
            else Win32.SendMessageW(pin.Handle, Win32.WM_CLOSE, 0, 0);
            if (!pin.IsClosed || pin.Handle != 0 || !pin.SurfaceReleased || !strip.IsClosed)
                throw new InvalidOperationException($"Capture overlay cleanup failed (direct destroy={directDestroy}).");
            pin.Close();
            if (pin.CloseCount != 1) throw new InvalidOperationException("Capture overlay cleanup must run exactly once.");
        }
    }

    private static void VerifyShortcutFocusLoss(AppHost host)
    {
        using var main = new MainWindow(host);
        // Exercise the hidden window's real message handler without registering any system hotkeys.
        int suspends = 0, resumes = 0;
        var field = new UiShortcutBox("Ctrl+J", _ => throw new InvalidOperationException("Unexpected shortcut edit."),
            onFocus: () => suspends++, onBlur: () => resumes++, getCommitted: () => "Ctrl+J");
        main.FocusForRenderCheck(field);
        field.Text = "";
        Win32.SendMessageW(main.Handle, Win32.WM_KILLFOCUS, 0, 0);
        Win32.SendMessageW(main.Handle, Win32.WM_KILLFOCUS, 0, 0);
        if (suspends != 1 || resumes != 1 || field.Text != "Ctrl+J")
            throw new InvalidOperationException("Focus loss did not cancel shortcut recording exactly once.");
    }

    private static unsafe void VerifyMainDpiChanges(AppHost host)
    {
        using var main = new MainWindow(host);
        double savedWidth = host.Tools.Settings.WindowWidth;
        double savedHeight = host.Tools.Settings.WindowHeight;
        var work = DesktopCapture.WorkAreaForWindow(main.Handle);
        foreach (float scale in new[] { 1f, 1.25f, 2f, 1.5f })
        {
            var bounds = MainWindow.InitialBounds(work, scale, 850f, 500f);
            var suggested = new Win32.RECT
            {
                Left = bounds.Left, Top = bounds.Top, Right = bounds.Right, Bottom = bounds.Bottom
            };
            int dpi = (int)(96f * scale);
            Win32.SendMessageW(main.Handle, Win32.WM_DPICHANGED, (dpi << 16) | dpi, (nint)(&suggested));
            if (main.Scale != scale || main.Surface is not { } surface ||
                !Win32.GetClientRect(main.Handle, out var client) ||
                client.Width != main.ClientWidth || client.Height != main.ClientHeight ||
                surface.Width != client.Width || surface.Height != client.Height ||
                host.Tools.Settings.WindowWidth != savedWidth || host.Tools.Settings.WindowHeight != savedHeight)
                throw new InvalidOperationException($"Main window did not rebind to the new client size at {scale:P0}.");
        }
    }

    private static void VerifyFluidLayout(AppHost host)
    {
        static void AssertClose(float actual, float expected, float tolerance, string label)
        {
            if (MathF.Abs(actual - expected) > tolerance)
                throw new InvalidOperationException($"Fluid layout check failed ({label}): expected {expected}, got {actual}.");
        }

        // 1. Unit-check UiCardGrid.ResolveColumnCount math
        (float AvailW, int Items, int MaxCols, int Expected)[] colCases =
        [
            (400f, 5, 0, 1),
            (544f, 5, 0, 2),
            (708f, 5, 0, 3),
            (1074f, 5, 0, 4),
            (1244f, 5, 0, 5),
            (2460f, 5, 0, 5),
            (1600f, 5, 3, 3),
            (1600f, 1, 0, 1),
        ];
        foreach (var (availW, items, maxCols, expected) in colCases)
        {
            int actual = UiCardGrid.ResolveColumnCount(availW, items, maxCols, 220f, 12f);
            if (actual != expected)
                throw new InvalidOperationException($"ResolveColumnCount({availW}, {items}, {maxCols}) expected {expected}, got {actual}.");
        }

        NativeTheme.IsDark = false;

        // 2. Verify full-width fluid container across tabbed pages at 1920x900 (no 840/920/960 cap)
        foreach (string pageKey in new[] { "Settings", "Devices", "ContextMenu" })
        {
            using var main = new MainWindow(host, pageKey);
            using var dib = new LayeredDib(1920, 900);
            main.RenderToDib(dib, 1920, 900, 1.0f);
            var root = main.CurrentPage!.Root;
            AssertClose(root.Bounds.Width, 1700f, 1f, $"{pageKey}.Root.Width");
            AssertClose(root.EdgeInsetH, 36f, 0.5f, $"{pageKey}.Root.EdgeInsetH");

            var header = root.Children.OfType<UiHeader>().Single();
            AssertClose(header.Bounds.Width, 1700f, 1f, $"{pageKey}.Header.Width");
            AssertClose(header.InsetH, 36f, 0.5f, $"{pageKey}.Header.InsetH");

            var tabs = root.Children.OfType<UiTabs>().Single();
            AssertClose(tabs.Bounds.Width, 1700f, 1f, $"{pageKey}.Tabs.Width");
            AssertClose(tabs.InsetH, 36f, 0.5f, $"{pageKey}.Tabs.InsetH");
            main.Close();
        }

        // 3. Verify Home adaptive multi-column grid from compact (640) to ultrawide (2752)
        (int WinW, float SideW, float Pad, int ExpectedCols)[] homeCases =
        [
            (640, 48f, 24f, 2),
            (1000, 220f, 36f, 3),
            (1366, 220f, 36f, 4),
            (1920, 220f, 36f, 6),
            (2752, 220f, 36f, 6),
        ];
        foreach (var (winW, sideW, pad, expectedCols) in homeCases)
        {
            using var main = new MainWindow(host, "Home");
            using var dib = new LayeredDib(winW, 720);
            main.RenderToDib(dib, winW, 720, 1.0f);

            var grid = main.CurrentPage!.Root.Children.OfType<UiCardGrid>().Single();
            var cards = grid.Children.Where(c => c.Visible).ToArray();
            if (cards.Length != 6)
                throw new InvalidOperationException($"Home card count at {winW} expected 6, got {cards.Length}.");

            AssertClose(grid.Bounds.Left, sideW + pad, 1.5f, $"Home({winW}).Grid.Left");
            AssertClose(grid.Bounds.Right, winW - pad, 1.5f, $"Home({winW}).Grid.Right");

            int distinctCols = cards.Select(c => (int)MathF.Round(c.Bounds.X)).Distinct().Count();
            if (distinctCols != expectedCols)
                throw new InvalidOperationException($"Home({winW}) expected {expectedCols} columns, got {distinctCols}.");

            if (expectedCols == cards.Length)
            {
                int distinctRows = cards.Select(c => (int)MathF.Round(c.Bounds.Y)).Distinct().Count();
                if (distinctRows != 1)
                    throw new InvalidOperationException($"Home({winW}) expected single row for {cards.Length} cards, got {distinctRows} rows.");
                AssertClose(cards.Max(c => c.Bounds.Right), grid.Bounds.Right, 1.5f, $"Home({winW}).LastCard.Right");
            }
            main.Close();
        }
    }

    private static void VerifyTextRendering()
    {
        const string sample = "屏幕亮度 STools 123";
        const string paragraph = "按 Alt+Space 搜索应用与文件，或者使用搜索框输入路径 C:\\Example\\STools。";
        var referenceLine = DirectWriteText.MeasureText(sample, NativeDraw.BodySizeDip);
        var referenceParagraph = DirectWriteText.MeasureText(paragraph, 14f, maxWidth: 215f, singleLine: false);
        if (referenceLine.IsEmpty || referenceParagraph.Height <= referenceLine.Height)
            throw new InvalidOperationException("DirectWrite returned invalid reference text metrics.");

        foreach (float scale in TextScales)
        {
            float size = NativeDraw.BodySizeDip * scale;
            var measured = DirectWriteText.MeasureText(sample, size);
            var paragraphSize = DirectWriteText.MeasureText(paragraph, 14f * scale, maxWidth: 215f * scale, singleLine: false);
            VerifyScaledMetrics(referenceLine, measured, scale, "single line");
            VerifyScaledMetrics(referenceParagraph, paragraphSize, scale, "wrapped paragraph");
            using var dib = new LayeredDib((int)MathF.Ceiling(300f * scale), (int)MathF.Ceiling(72f * scale));
            using var graphics = Graphics.FromImage(dib.Canvas);
            var bounds = new RectangleF(10.5f * scale, 7.25f * scale, 280f * scale, 57f * scale);
            foreach (bool dark in new[] { false, true })
            {
                var foreground = dark ? Color.White : Color.Black;
                var background = dark ? Color.Black : Color.White;
                if (!DirectWriteText.BeginFrame(dib.MemoryDc, dib.Width, dib.Height))
                    throw new InvalidOperationException("Cannot start the Direct2D text check.");
                try
                {
                    DirectWriteText.FrameClear(background);
                    if (DirectWriteText.MeasureText(sample, size) != measured ||
                        !DirectWriteText.DrawText(graphics, sample, bounds, size, foreground))
                        throw new InvalidOperationException($"Inconsistent frame text layout at {scale:P0}.");
                }
                finally
                {
                    DirectWriteText.EndFrame();
                }
                dib.ForceOpaqueAlpha();
                VerifyNeutralGlyphPixels(dib.Canvas, background, $"opaque, {scale:P0}, dark={dark}");

                graphics.Clear(background);
                if (!DirectWriteText.DrawText(graphics, sample, bounds, size, foreground))
                    throw new InvalidOperationException($"Cannot draw scratch text at {scale:P0}.");
                graphics.Flush();
                VerifyNeutralGlyphPixels(dib.Canvas, background, $"scratch, {scale:P0}, dark={dark}");
            }
        }
    }

    private static void VerifyScaledMetrics(SizeF reference, SizeF measured, float scale, string textKind)
    {
        const float toleranceDip = 0.15f;
        if (MathF.Abs(measured.Width / scale - reference.Width) > toleranceDip ||
            MathF.Abs(measured.Height / scale - reference.Height) > toleranceDip)
            throw new InvalidOperationException($"DPI-dependent {textKind} metrics at {scale:P0}: {reference} vs {measured}.");
    }

    private static void VerifyNeutralGlyphPixels(Bitmap bitmap, Color background, string target)
    {
        bool hasSolidStrokes = false;
        for (int y = 0; y < bitmap.Height; y++)
        for (int x = 0; x < bitmap.Width; x++)
        {
            var pixel = bitmap.GetPixel(x, y);
            if (pixel.R != pixel.G || pixel.G != pixel.B)
                throw new InvalidOperationException($"Unexpected text color fringe ({target}) at {x}, {y}.");
            hasSolidStrokes |= Math.Abs(pixel.R - background.R) >= 200;
        }
        if (!hasSolidStrokes)
            throw new InvalidOperationException($"No high-coverage text strokes found ({target}).");
    }
}

internal sealed partial class SearchWindow
{
    internal static void VerifyAiCopy(AppHost host)
    {
        bool busy = true;
        string? copied = null;
        using var search = new SearchWindow(host)
        {
            AiPanelOpen = true,
            _aiAnswer = new("sample answer", [], []),
            WriteAiClipboard = value =>
            {
                if (busy) throw new InvalidOperationException("Clipboard busy");
                copied = value;
            }
        };
        var (w, h) = search.ConfigureForRenderCheck("sample", 0, []);
        using var surface = new LayeredDib(w, h);
        using (var g = Graphics.FromImage(surface.Canvas))
            search.RenderToGraphics(g, search.LastScale, surface);
        var button = search._aiHits.Single(hit => hit.Label == "复制全文").Rect;
        void ClickCopy() => search.HandleAiClick((int)(button.X + button.Width / 2), (int)(button.Y + button.Height / 2));

        ClickCopy();
        if (search._aiCopySucceeded != false || copied != null || !search.AiPanelOpen)
            throw new InvalidOperationException("A busy clipboard must leave the answer available for retry.");
        busy = false;
        ClickCopy();
        if (search._aiCopySucceeded != true || copied != "sample answer")
            throw new InvalidOperationException("Retrying the AI copy button did not copy the answer.");
        busy = true;
        search.HandleAiKeyDown('C', ctrl: true, shift: false, alt: false);
        if (search._aiCopySucceeded != false || !search.AiPanelOpen)
            throw new InvalidOperationException("A failed keyboard copy must clear stale success feedback.");
    }
}
