using System.Diagnostics;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using STools.Ai;
using STools.Desktop.NativeUi;
using STools.Features.ClipboardHistory;
using STools.Features.Search;
using STools.Features.Translation;
using STools.Platform.Windows;

namespace STools.Desktop;

/// <summary>
/// Full real-window end-to-end verification suite (`--e2e-check <outDir>`):
/// Boots the genuine Win32 message loop (`NativeDispatcher.Run()`), creates genuine HWNDs,
/// drives real Win32 mouse/keyboard/menu/modal/scroll/resize messages, tests real indexed search,
/// clipboard editing, brightness OSD fadeout, all 14 MainWindow pages, and L2 destroy/trim.
/// </summary>
internal static class E2eCheckRunner
{
    internal static bool IsRunning { get; private set; }

    public static int Run(string outDir)
    {
        IsRunning = true;
        try
        {
            return RunCore(outDir);
        }
        finally
        {
            IsRunning = false;
        }
    }

    private static int RunCore(string outDir)
    {
        Directory.CreateDirectory(outDir);
        string fixtureDir = Path.Combine(outDir, "fixture-files");
        Directory.CreateDirectory(fixtureDir);
        File.WriteAllText(Path.Combine(fixtureDir, "SinE_v060_测试文档.txt"), "STools E2E");
        File.WriteAllText(Path.Combine(fixtureDir, "AlphaReport_2026.md"), "Alpha Report");

        // Point fallback search strictly to tiny fixtureDir so fallback indexing finishes in <200ms
        Environment.SetEnvironmentVariable("STOOLS_TEST_SEARCH_ROOT", fixtureDir);

        var dispatcher = NativeDispatcher.CurrentDispatcher;
        SynchronizationContext.SetSynchronizationContext(new NativeSynchronizationContext(dispatcher));

        using var handler = new TranslationFixture();
        using var http = new HttpClient(handler);
        int initialErrors = STools.Contracts.Logger.ErrorCount;
        using var host = new AppHost(http);
        host.Tools.Settings.CheckUpdates = false;
        host.Tools.Settings.CloseToTray = true;
        host.Tools.Settings.TrayHintShown = true;
        host.Tools.Settings.Theme = "Light";
        host.AiServices.SetOfflineMode(true);
        host.Search.Settings.Hotkey = "Ctrl+Alt+Shift+F9";
        host.Search.Settings.EnableNtfsFastIndex = false;
        host.Search.SaveSettings();
        host.Clipboard.Settings.Hotkey = "Ctrl+Alt+Shift+F10";
        host.Clipboard.SaveSettings();
        host.Brightness.Settings.HotkeysEnabled = false;
        host.Brightness.SaveSettings();

        host.Translation.UpdateSettings(s =>
        {
            s.FullScreenHotkey = "Ctrl+Alt+Shift+F7";
            s.RegionHotkey = "Ctrl+Alt+Shift+F8";
        });

        string reportPath = Path.Combine(outDir, "e2e-report.txt");
        foreach (var key in new[] { host.Search.Key, host.Clipboard.Key, host.Translation.Key })
        {
            if (host.Tools.SetEnabled(key, true)) continue;
            File.WriteAllText(reportPath, $"FAIL: {key}: {host.Tools.Get(key).Error}");
            return 1;
        }
        host.Start();

        int exitCode = 0;
        var report = new List<string>();

        _ = Task.Run(async () =>
        {
            try
            {
                await RunAllFlowsAsync(host, dispatcher, outDir, report, handler);
                File.WriteAllLines(Path.Combine(outDir, "e2e-report.txt"), report);
            }
            catch (Exception ex)
            {
                exitCode = 1;
                report.Add("FAIL: " + ex);
                File.WriteAllLines(Path.Combine(outDir, "e2e-report.txt"), report);
                Console.Error.WriteLine(ex);
            }
            finally
            {
                await RunOnUiAsync(dispatcher, host.Exit);
            }
        });

        NativeDispatcher.Run();
        int errors = STools.Contracts.Logger.ErrorCount - initialErrors;
        if (errors > 0)
        {
            File.AppendAllText(reportPath, $"FAIL: {errors} runtime error(s), see the isolated Logs directory.{Environment.NewLine}");
            return 1;
        }
        return exitCode;
    }

    private sealed class TranslationFixture : HttpMessageHandler
    {
        internal int Calls;
        internal int SearchCalls;
        internal string Body = "";
        internal string SearchBody = "";
        internal readonly TaskCompletionSource Reply = new(TaskCreationOptions.RunContinuationsAsynchronously);
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            string payload = await request.Content!.ReadAsStringAsync(token);
            if (request.RequestUri?.AbsolutePath.EndsWith("/responses", StringComparison.OrdinalIgnoreCase) == true)
            {
                SearchBody = payload;
                Interlocked.Increment(ref SearchCalls);
                string sse =
                    "data: {\"type\":\"response.output_text.delta\",\"delta\":\"美国首都是 `Washington, D.C.`（华盛顿哥伦比亚特区）。\"}\n\n" +
                    "data: {\"type\":\"response.completed\",\"response\":{\"status\":\"completed\",\"output\":[" +
                    "{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":\"美国首都是 `Washington, D.C.`（`华盛顿哥伦比亚特区`）。\",\"annotations\":[" +
                    "{\"type\":\"url_citation\",\"url\":\"https://example.org/dc\",\"title\":\"Washington, D.C. 简介\"}]}]}]}}\n\n";
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
                };
            }
            Body = payload;
            Interlocked.Increment(ref Calls);
            await Reply.Task.WaitAsync(token);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent("""{"choices":[{"message":{"content":"WeChat"}}]}""", Encoding.UTF8, "application/json")
            };
        }
    }

    private static async Task RunAllFlowsAsync(AppHost host, NativeDispatcher ui, string outDir, List<string> report, TranslationFixture http)
    {
        static void Assert(bool cond, string msg)
        {
            if (!cond) throw new InvalidOperationException("Assertion failed: " + msg);
        }

        Task Ui(Action a) => RunOnUiAsync(ui, a);
        async Task PumpAsync(int ms) => await Task.Delay(ms);

        static void SendKey(nint hwnd, int vk, bool wmChar = false)
        {
            if (wmChar) Win32.SendMessageW(hwnd, Win32.WM_CHAR, vk, 0);
            else Win32.SendMessageW(hwnd, Win32.WM_KEYDOWN, vk, 0);
        }

        static void SendAlt(nint hwnd, int key) =>
            Win32.SendMessageW(hwnd, Win32.WM_SYSKEYDOWN, key, 1 << 29);

        static void TypeText(nint hwnd, string text)
        {
            foreach (char ch in text)
                Win32.SendMessageW(hwnd, Win32.WM_CHAR, ch, 0);
        }

        static void SaveSurface(LayeredDib? dib, string path)
        {
            if (dib == null) throw new InvalidOperationException("Null LayeredDib for " + path);
            dib.Canvas.SavePng(path);
        }

        static void SaveHwndDib(LayeredDib? dib, string path, float cropBottom = -1f, float scale = 1f)
        {
            if (dib == null) throw new InvalidOperationException("Null LayeredDib for " + path);
            if (cropBottom > 0)
            {
                int ch = Math.Min(dib.Height, (int)MathF.Ceiling(cropBottom * scale));
                using var cropped = new Bitmap(dib.Width, ch);
                cropped.Clear(Color.FromArgb(255, 238, 235, 229));
                cropped.CompositeOverFrom(dib.Canvas, new Rectangle(0, 0, dib.Width, ch), 0, 0);
                cropped.SavePng(path);
            }
            else
            {
                dib.Canvas.SavePng(path);
            }
        }

        // Wait briefly for fixture SearchEngine indexing
        await WaitUntilAsync(() => host.Search.ItemCount >= 2 && host.Search.Status == "本地索引已就绪", 5000, "SearchEngine initial indexing");
        report.Add($"[OK] SearchEngine indexed {host.Search.ItemCount} real items from disk");

        // ═══ FLOW 1: REAL SEARCHWINDOW INTERACTION LIFECYCLE ═══
        await Ui(() => host.Actions.ExecuteAsync("search.open").GetAwaiter().GetResult());
        await PumpAsync(100);

        nint searchHwnd = 0;
        await Ui(() =>
        {
            var sw = host.ActiveSearchWindow!;
            Assert(sw is { IsVisible: true } && sw.Handle != 0, "SearchWindow opened with real HWND");
            Assert(Math.Abs(sw.CurrentBodyHeightLogical - 54f) < 1f, $"Empty bar height expected 54, got {sw.CurrentBodyHeightLogical}");
            searchHwnd = sw.Handle;
            SaveHwndDib(sw._dib, Path.Combine(outDir, "live_search_empty.png"), 54f + 48f, sw.LastScale);
        });

        await host.Search.QueryAsync("", "apps", false, CancellationToken.None);
        await GetSearchEngine(host.Search).ReplaceApplicationsAsync([
            new SearchResult { Name = "WeChat", Kind = ResultKind.App, Path = @"shell:AppsFolder\Fixture.WeChat" }]);
        await Ui(() => TypeText(searchHwnd, "微信"));
        async Task WaitForRow(Func<SearchRow, bool> match, string label)
        {
            await WaitUntilAsync(() =>
            {
                bool found = false;
                RunOnUiAsync(ui, () =>
                {
                    var sw = host.ActiveSearchWindow!;
                    found = sw._displayedQuery == sw.CurrentQueryText &&
                        sw._rows.FirstOrDefault() is { } row && match(row);
                }).GetAwaiter().GetResult();
                return found;
            }, 3000, label);
        }
        await WaitForRow(row => row.Result?.Kind == ResultKind.App && row.Title == "WeChat", "微信 selects the localized app");
        await Ui(() =>
        {
            TypeText(searchHwnd, " AI");
            SendKey(searchHwnd, 0x0D);
            var sw = host.ActiveSearchWindow!;
            Assert(sw.IsAiPanelOpen && sw._aiTitle == "微信", "Immediate Enter sends only the AI subject");
            sw._editor.Text = "";
            TypeText(searchHwnd, "微信 fy");
        });
        await WaitForRow(row => row.PendingTranslateSource == "微信", "fy selects translation");
        await Ui(() =>
        {
            var sw = host.ActiveSearchWindow!;
            Assert(!sw.IsAiPanelOpen, "Typing a translation exits the AI panel");
            SendKey(searchHwnd, 0x0D);
            var row = sw._rows[0];
            Assert(row.Subtitle.Contains("离线"), "Translation Enter reports offline state");
            sw._editor.Text = "微信 翻译";
        });
        await WaitForRow(row => row.PendingTranslateSource == "微信" && host.ActiveSearchWindow!.CurrentQueryText == "微信 翻译", "Chinese translation suffix");
        await Ui(() =>
        {
            host.AiServices.Save(AiProfile.Preset(AiProvider.DeepSeek), "fixture-key");
            host.AiServices.SetOfflineMode(false);
            host.Search.Settings.InlineTranslateProvider = "ai";
            host.ActiveSearchWindow!._editor.Text = "微信 fy";
        });
        await WaitForRow(row => row.PendingTranslateSource == "微信" && row.Subtitle == "回车翻译", "AI translation ready without an immediate request");
        Assert(http.Calls == 0, "No translation request immediately while typing");
        // Pressing Enter immediately triggers once without waiting for the 250ms debounce, and deduplicates repeat Enter + timer!
        await Ui(() => { SendKey(searchHwnd, 0x0D); SendKey(searchHwnd, 0x0D); });
        await WaitUntilAsync(() => Volatile.Read(ref http.Calls) == 1, 2500, "Single request on repeated Enter");
        using (var json = System.Text.Json.JsonDocument.Parse(http.Body))
            Assert(json.RootElement.GetProperty("messages").EnumerateArray().Last().GetProperty("content").GetString() == "微信", "AI translator receives only 微信");
        http.Reply.TrySetResult();
        await WaitForRow(row => row.CopyText == "WeChat", "Translation result becomes the copy action");
        await PumpAsync(320); // Ensure the 250ms auto-translate timer never sends a duplicate call!
        Assert(Volatile.Read(ref http.Calls) == 1, "Auto-translate timer does not duplicate already-completed translation");
        await Ui(() =>
        {
            var sw = host.ActiveSearchWindow!;
            SendKey(searchHwnd, 0x09);
            Assert(sw.CurrentQueryText == "WeChat" && http.Calls == 1, "Tab fills the translated result");
            // Natural zero-prefix checks while online (still zero network calls on passive fallback!)
            sw._editor.Text = "什么是 AI";
        });
        await WaitForRow(row => row.Id == "ai:search" && row.Detail == "什么是 AI", "什么是 AI preserves AI as part of the question");
        await Ui(() => host.ActiveSearchWindow!._editor.Text = "微信fy");
        await WaitForRow(row => row.Detail == "微信" && row.CopyText == "WeChat", "Direct CJK+fy suffix hits cached translation instantly without space");
        // Explicit uncached fy auto-translates after ~250ms pause WITHOUT needing Enter!
        await Ui(() => host.ActiveSearchWindow!._editor.Text = "回形针fy");
        await WaitForRow(row => row.Detail == "回形针" && row.CopyText == "WeChat", "Explicit fy auto-translates after pause without Enter");
        Assert(Volatile.Read(ref http.Calls) == 2, "Explicit fy sent exactly 1 auto-translate request");
        // Passive fallback queries ("美国总统？", "ephemeral", "阿斯巴甜") must NEVER send any network requests while typing!
        await Ui(() => host.ActiveSearchWindow!._editor.Text = "美国总统？");
        await WaitForRow(row => row.Id == "ai:search" && row.Detail == "美国总统？" && host.ActiveSearchWindow!._rows.Count >= 2 && host.ActiveSearchWindow!._rows[1].PendingTranslateSource == "美国总统？",
            "No local match pairs QuickSearch #1 and Translate #2 even with punctuation");
        await Ui(() => host.ActiveSearchWindow!._editor.Text = "ephemeral");
        await WaitForRow(row => row.PendingTranslateSource == "ephemeral" && host.ActiveSearchWindow!._rows.Count >= 2 && host.ActiveSearchWindow!._rows[1].Id == "ai:search",
            "Single unknown foreign word puts Translate #1 and QuickSearch #2 (at most Down+Enter)");
        await Ui(() => host.ActiveSearchWindow!._editor.Text = "阿斯巴甜");
        await WaitForRow(row => row.Id == "ai:search" && row.Detail == "阿斯巴甜" && host.ActiveSearchWindow!._rows.Count >= 2 && host.ActiveSearchWindow!._rows[1].PendingTranslateSource == "阿斯巴甜",
            "Zero-local Chinese term falls back to QuickSearch #1 and Translate #2");
        await PumpAsync(320);
        Assert(Volatile.Read(ref http.Calls) == 2 && Volatile.Read(ref http.SearchCalls) == 0, "Passive fallback rows send zero network requests even after pause");
        await Ui(() => host.ActiveSearchWindow!._editor.Text = "2026-11-27jq");
        await WaitForRow(row => row.Id == "inline:calc" && row.CopyText == "1988", "Direct jq suffix recalls inline calculator");

        // End-to-end one-shot QuickSearch ("美国首都" -> Enter -> structured copy items -> Enter copies & closes!)
        await Ui(() => host.ActiveSearchWindow!._editor.Text = "美国首都");
        await WaitForRow(row => row.Id == "ai:search" && row.Detail == "美国首都", "美国首都 naturally puts QuickSearch #1");
        await Ui(() => SendKey(searchHwnd, 0x0D));
        await WaitUntilAsync(() =>
        {
            bool ready = false;
            RunOnUiAsync(ui, () =>
            {
                var sw = host.ActiveSearchWindow!;
                ready = sw.IsAiPanelOpen && sw._aiAnswer is { CopyItems.Count: >= 2 };
            }).GetAwaiter().GetResult();
            return ready;
        }, 3000, "Mocked QuickSearch answer with CopyItems");
        Assert(Volatile.Read(ref http.SearchCalls) == 1, "QuickSearch sent once on Enter");
        using (var sjson = System.Text.Json.JsonDocument.Parse(http.SearchBody))
            Assert(sjson.RootElement.GetProperty("input").GetString() == "美国首都", "QuickSearch payload sends strictly the query text");
        await Ui(() =>
        {
            var sw = host.ActiveSearchWindow!;
            SaveHwndDib(sw._dib, Path.Combine(outDir, "live_search_ai_copyitems.png"), sw.CurrentBodyHeightLogical + 48f, sw.LastScale);
            // Observe the exact copy without replacing the user's Windows clipboard.
            string? copied = null;
            sw.WriteAiClipboard = text => copied = text;
            SendKey(searchHwnd, 0x0D);
            Assert(copied == "Washington, D.C.", "Enter selected the first short answer");
            Assert(!sw.IsVisible && sw.Handle == 0, "Enter on AI answer copies and hides SearchWindow immediately");
        });
        // Reopen search cleanly & switch back to offline mode for remaining local flows
        await Ui(() =>
        {
            host.AiServices.SetOfflineMode(true);
            host.Actions.ExecuteAsync("search.open").GetAwaiter().GetResult();
            var sw = host.ActiveSearchWindow!;
            searchHwnd = sw.Handle;
            sw._editor.Text = "";
        });
        report.Add("[OK] AI translation & one-shot QuickSearch: zero calls while typing, natural fallback (<=1 Down+Enter), copy-item Enter copies & closes");
        report.Add("[OK] Keyboard intent: 微信 opens app candidate, 什么是 AI intact, 微信fy direct suffix, 美国总统？ pairs AI+Translate, 2026-11-27jq recalls calc, 美国首都 one-shot copy");

        // Type math equation via real WM_CHAR
        await Ui(() => TypeText(searchHwnd, "2+3*(10-4)"));
        await PumpAsync(80);
        await Ui(() =>
        {
            var sw = host.ActiveSearchWindow!;
            Assert(sw.CurrentInlineMath == "= 20", $"Expected '= 20', got '{sw.CurrentInlineMath}'");
            Assert(sw.RowCount >= 1, "Inline calc row visible");
            // Tab chain calculation!
            SendKey(searchHwnd, 0x09 /* Tab */);
        });
        await PumpAsync(60);
        await Ui(() =>
        {
            var sw = host.ActiveSearchWindow!;
            Assert(sw.CurrentQueryText == "20", $"Tab fill expected '20', got '{sw.CurrentQueryText}'");
            TypeText(searchHwnd, "*5");
        });
        await PumpAsync(80);
        await Ui(() =>
        {
            Assert(host.ActiveSearchWindow!.CurrentInlineMath == "= 100", "Chained calc '= 100'");
            // Verify ImeTextInput Undo / Redo (Ctrl+Z / Ctrl+Y)
            var ed = host.ActiveSearchWindow!._editor;
            Assert(ed.Undo() && host.ActiveSearchWindow!.CurrentQueryText == "20", $"Ctrl+Z undid '*5' -> '{host.ActiveSearchWindow!.CurrentQueryText}'");
            Assert(ed.Undo() && host.ActiveSearchWindow!.CurrentQueryText == "2+3*(10-4)", $"Second Ctrl+Z restored Tab-replaced equation -> '{host.ActiveSearchWindow!.CurrentQueryText}'");
            Assert(ed.Redo() && host.ActiveSearchWindow!.CurrentQueryText == "20", "Ctrl+Y redid Tab fill");
            Assert(ed.Redo() && host.ActiveSearchWindow!.CurrentQueryText == "20*5", "Second Ctrl+Y redid '*5'");
        });

        // Clear query and search real indexed Chinese fixture file!
        await Ui(() =>
        {
            var sw = host.ActiveSearchWindow!;
            sw._editor.Text = "";
            TypeText(searchHwnd, "测试文档");
        });
        await WaitForRow(row => row.Title == "SinE_v060_测试文档.txt", "File-name search returns its fixture");

        await Ui(() =>
        {
            var sw = host.ActiveSearchWindow!;
            // Move selection Down and Up, press Tab to filter, verify state
            SendKey(searchHwnd, 0x28 /* Down */);
            SendKey(searchHwnd, 0x26 /* Up */);
            SaveHwndDib(sw._dib, Path.Combine(outDir, "live_search_results.png"), sw.CurrentBodyHeightLogical + 48f, sw.LastScale);

            // Cycle Tab -> Apps -> Files
            SendKey(searchHwnd, 0x09);
            Assert(sw.CurrentFilterIndex == 1, "Tab switches filter to Apps (1)");
            SendKey(searchHwnd, 0x09);
            Assert(sw.CurrentFilterIndex == 2, "Tab switches filter to Files (2)");
        });
        await WaitForRow(row => row.Title == "SinE_v060_测试文档.txt" &&
            host.ActiveSearchWindow!._displayedFilter == "files", "Files filter has finished");

        // Open real right-click dropdown menu on row 0
        await Ui(() =>
        {
            var sw = host.ActiveSearchWindow!;
            int rx = (int)(120 * sw.LastScale);
            int ry = (int)((24 + 54 + 24) * sw.LastScale);
            Win32.SendMessageW(searchHwnd, Win32.WM_RBUTTONUP, 0, (nint)((ry << 16) | (rx & 0xFFFF)));
            Assert(NativeDropdownMenu.IsAnyOpen, "Right-click opened real NativeDropdownMenu");
            SaveHwndDib(NativeDropdownMenu.ActiveMenu!.Surface, Path.Combine(outDir, "live_dropdown_menu.png"), NativeDropdownMenu.ActiveMenu!.Surface!.Height);
            SendKey(NativeDropdownMenu.ActiveMenu!.Handle, 0x1B /* Esc */);
            Assert(!NativeDropdownMenu.IsAnyOpen, "Esc closed NativeDropdownMenu cleanly");
        });

        await Ui(() =>
        {
            var sw = host.ActiveSearchWindow!;
            SendAlt(searchHwnd, '4');
            Assert(sw.CurrentFilterIndex == 3, "Alt+4 switches to folders via WM_SYSKEYDOWN");

            var chip = sw.FilterChipBoundsLogical;
            Assert(!chip.IsEmpty, "S1 left scope chip is visible when filtered");
            int x = (int)((chip.X + chip.Width * 0.35f) * sw.LastScale);
            int y = (int)((chip.Y + chip.Height * 0.5f) * sw.LastScale);
            Win32.SendMessageW(searchHwnd, Win32.WM_LBUTTONDOWN, 1, (nint)((y << 16) | (x & 0xFFFF)));
            Assert(NativeDropdownMenu.IsAnyOpen, "Clicking the S1 scope chip opens the same filters as Tab");
            var filterMenu = NativeDropdownMenu.ActiveMenu!.Handle;
            SendKey(filterMenu, 0x26); // From Folders to Files.
            SendKey(filterMenu, 0x0D);
            Assert(!NativeDropdownMenu.IsAnyOpen && sw.CurrentFilterIndex == 2, "Filter menu applies selection");
        });

        // Trigger AI QuickSearch panel & test typing/Backspace returns to live search
        await Ui(() =>
        {
            var sw = host.ActiveSearchWindow!;
            sw._editor.Text = "?STools是谁";
            SendAlt(searchHwnd, 0x0D);
            Assert(sw.IsAiPanelOpen, "Alt+Enter opened AI panel with offline notice");
            TypeText(searchHwnd, "x");
            Assert(!sw.IsAiPanelOpen, "Typing while AI panel open returns to live search cleanly");
        });

        // Esc closes & destroys SearchWindow HWND completely; also verify shadow-margin click & outside-click dismissal!
        await Ui(() =>
        {
            SendKey(searchHwnd, 0x1B);
            Assert(!host.ActiveSearchWindow!.IsVisible && host.ActiveSearchWindow.Handle == 0, "SearchWindow destroyed on Esc");
        });

        // Verify 1: Clicking inside the 24 DIP shadow halo dismisses SearchWindow immediately
        await Ui(() =>
        {
            host.Actions.ExecuteAsync("search.open").GetAwaiter().GetResult();
            var sw = host.ActiveSearchWindow!;
            Assert(sw.IsVisible && sw.Handle != 0, "Reopened SearchWindow for shadow-click test");
            Win32.SendMessageW(sw.Handle, Win32.WM_LBUTTONDOWN, 1, (nint)((4 << 16) | 4));
            Assert(!sw.IsVisible && sw.Handle == 0, "Clicking in shadow margin dismisses SearchWindow immediately");
        });

        // Verify 2: Global outside click (even without WM_ACTIVATE or with context menu open) dismisses cleanly
        await Ui(() =>
        {
            host.Actions.ExecuteAsync("search.open").GetAwaiter().GetResult();
            var sw = host.ActiveSearchWindow!;
            Assert(sw.IsVisible && sw.Handle != 0, "Reopened SearchWindow for outside-click test");
            Win32.GetWindowRect(sw.Handle, out var wr);
            var insidePt = new Point(wr.Left + (int)(40 * sw.LastScale), wr.Top + (int)(40 * sw.LastScale));
            sw.HandleOutsideMouseDown(insidePt);
            Assert(sw.IsVisible && sw.Handle != 0, "Clicking inside card keeps SearchWindow open");

            // Open filter menu via Alt+2 + chip click, then click empty screen space outside both
            SendAlt(sw.Handle, '2');
            var chip = sw.FilterChipBoundsLogical;
            int cx = (int)((chip.X + chip.Width * 0.35f) * sw.LastScale);
            int cy = (int)((chip.Y + chip.Height * 0.5f) * sw.LastScale);
            Win32.SendMessageW(sw.Handle, Win32.WM_LBUTTONDOWN, 1, (nint)((cy << 16) | (cx & 0xFFFF)));
            Assert(NativeDropdownMenu.IsAnyOpen, "Filter menu open before outside click");

            var outsidePt = new Point(wr.Left - 200, wr.Top - 200);
            sw.HandleOutsideMouseDown(outsidePt);
            Assert(!NativeDropdownMenu.IsAnyOpen && !sw.IsVisible && sw.Handle == 0, "Clicking empty screen space dismisses both menu and SearchWindow in one click");
            sw.HideSearch(false);
        });

        for (int cycle = 0; cycle < 3; cycle++)
        {
            await Ui(() => host.Actions.ExecuteAsync("search.open").GetAwaiter().GetResult());
            await PumpAsync(40);
            await Ui(() =>
            {
                Assert(host.ActiveSearchWindow!.IsVisible && host.ActiveSearchWindow.Handle != 0, $"Cycle {cycle} reopen ok");
                Assert(host.ActiveSearchWindow.CurrentQueryText.Contains("?STools"), $"Warm query preserved < 20s, actual='{host.ActiveSearchWindow.CurrentQueryText}'");
                host.ActiveSearchWindow.HideSearch(false);
                Assert(host.ActiveSearchWindow.Handle == 0, $"Cycle {cycle} destroy ok");
            });
        }
        report.Add("[OK] Flow 1: SearchWindow math, Tab chain, real file search, Tab and clickable filters, Alt keys, right-click menu, AI exit, 3x destroy cycles");

        // ═══ FLOW 2: REAL CLIPBOARD POPUP + IMAGE TAB + F2 MODAL DIALOG + PIN/DELETE ═══
        await Ui(() =>
        {
            using var sampleImg = new Bitmap(320, 180);
            sampleImg.Clear(Color.FromArgb(255, 255, 199, 44));
            host.Clipboard.AddImage(sampleImg.ToPngBytes(), "E2E 截图", pinned: false, source: "SnippingTool");
            host.Clipboard.AddOrUpdateSnippet("#FFC42E", "SinE 品牌黄", pinned: false);
            host.Clipboard.AddOrUpdateSnippet("SinE STools v0.6.0 E2E 验证条目正文", "", pinned: false);
            host.Actions.ExecuteAsync("clipboard.open").GetAwaiter().GetResult();
        });
        await PumpAsync(120);

        nint clipHwnd = 0;
        await Ui(() =>
        {
            var cw = host.ActiveClipboardWindow!;
            Assert(cw is { IsVisible: true } && cw.Handle != 0 && cw.EntryCount >= 3, "ClipboardWindow opened with entries");
            clipHwnd = cw.Handle;
            SaveHwndDib(cw._dib, Path.Combine(outDir, "live_clipboard.png"), cw._dib!.Height);

            // Open F2 Edit Modal Dialog, modify label, press Enter to submit!
            cw.EditCurrentViaDialogForE2e();
        });
        await PumpAsync(100);
        await Ui(() =>
        {
            var dlg = NativeModalDialog.LatestOpen;
            Assert(dlg != null && dlg.Handle != 0, "F2 opened real NativeModalDialog");
            SaveSurface(dlg!.Surface, Path.Combine(outDir, "live_modal_clipboard_edit.png"));
            // Type into focused single-line label textbox and press Enter (verifying our single-line Enter modal commit fix!)
            SendKey(dlg.Handle, 0x24 /* Home */);
            TypeText(dlg.Handle, "E2E-");
            SendKey(dlg.Handle, 0x0D /* Enter */);
        });
        await PumpAsync(100);
        await Ui(() =>
        {
            var cw = host.ActiveClipboardWindow!;
            Assert(NativeModalDialog.LatestOpen == null, "Modal dialog closed after Enter");
            Assert((cw.SelectedLabel ?? "").StartsWith("E2E-"), $"Edited label saved via modal Enter: '{cw.SelectedLabel}'");

            // Switch to Images tab via real WM_LBUTTONDOWN on the header "图片" trigger, then scroll through ALL images
            var card = cw.CardClientBoundsPx();
            int imgBtnX = (int)(card.Right - 66f * cw.LastScale);
            int imgBtnY = (int)(card.Top + 25f * cw.LastScale);
            Win32.SendMessageW(clipHwnd, Win32.WM_LBUTTONDOWN, 1, (nint)((imgBtnY << 16) | (imgBtnX & 0xFFFF)));
            Win32.SendMessageW(clipHwnd, Win32.WM_LBUTTONUP, 0, (nint)((imgBtnY << 16) | (imgBtnX & 0xFFFF)));
            Assert(cw.CurrentTabIndex == 1 && cw.EntryCount >= 1, $"Clipboard click switched to Images (got tab={cw.CurrentTabIndex})");
        });
        await PumpAsync(250);
        // Exercise real screen-coord mouse wheel scroll across ALL images + mouse hover + caret repaints
        for (int step = 0; step < 36; step++)
        {
            int dir = step < 24 ? -120 : 120;
            await Ui(() =>
            {
                Win32.GetWindowRect(clipHwnd, out var wr);
                int cx = (wr.Left + wr.Right) / 2;
                int cy = wr.Top + (wr.Bottom - wr.Top) / 2;
                int clientX = (wr.Right - wr.Left) / 2;
                int clientY = (int)((110 + (step % 6) * 48) * 1.5f);
                Win32.SendMessageW(clipHwnd, Win32.WM_MOUSEMOVE, 0, (nint)((clientY << 16) | (clientX & 0xFFFF)));
                Win32.SendMessageW(clipHwnd, Win32.WM_MOUSEWHEEL, (nint)(dir << 16), (nint)((cy << 16) | (cx & 0xFFFF)));
            });
            await PumpAsync(45);
        }
        await Ui(() =>
        {
            var cw = host.ActiveClipboardWindow!;
            SaveHwndDib(cw._dib, Path.Combine(outDir, "live_clipboard_images.png"), cw._dib!.Height);
            // Also test clicking back to All via Backspace and re-entering Images via Tab
            SendKey(clipHwnd, 0x08); // Backspace clears Images chip
            Assert(cw.CurrentTabIndex == 0, "Backspace cleared Images scope chip");
            SendKey(clipHwnd, 0x09); // Images
            SendKey(clipHwnd, 0x09); // Pinned
            Assert(cw.CurrentTabIndex == 2 && cw.EntryCount >= 1, "Clipboard Tab switched to Pinned showing edited entry");
            SendKey(clipHwnd, 0x1B); // Esc
            Assert(!cw.IsVisible && cw.Handle == 0, "ClipboardWindow destroyed on Esc");
        });
        report.Add("[OK] Flow 2: ClipboardWindow popup, Images tab live thumbnail decode/render, F2 modal Enter commit, Tab filters, Esc destroy");

        // ═══ FLOW 3: BRIGHTNESS OSD AUTO-FADEOUT & DESTROY ═══
        await Ui(() =>
        {
            host.SyncThemeState();
            host.ActiveBrightnessOsd.ShowLevel(42);
            host.ActiveBrightnessOsd.ShowLevel(74);
            Assert(host.ActiveBrightnessOsd.Handle != 0 && host.ActiveBrightnessOsd.CurrentPercent == 74, "BrightnessOsd active at 74%");
            SaveSurface(host.ActiveBrightnessOsd._dib, Path.Combine(outDir, "live_brightness_osd.png"));
        });
        await WaitUntilAsync(() =>
        {
            bool gone = false;
            RunOnUiAsync(ui, () => gone = host.ActiveBrightnessOsd.Handle == 0).GetAwaiter().GetResult();
            return gone;
        }, 2500, "BrightnessOsd auto-fadeout & destroy");
        report.Add("[OK] Flow 3: BrightnessOsd shown & auto-destroyed cleanly after ~0.8s");

        // ═══ FLOW 4: MAINWINDOW 4-ITEM SIDEBAR + DRILL-DOWN + TABS + THEME + CONTEXTMENU + DESTROY/REOPEN ═══
        await Ui(() => host.ShowMain("Home"));
        await PumpAsync(120);

        nint mainHwnd = 0;
        var navTargets = new[] { "Home", "Devices", "ContextMenu", "Settings" };
        foreach (var p in navTargets)
        {
            await Ui(() =>
            {
                var mw = host.ActiveMainWindow!;
                mainHwnd = mw.Handle;
                Assert(mw.Visible && mainHwnd != 0, "MainWindow visible");
                mw.ClickNavForE2e(p);
                Assert(mw.CurrentPageKey == p, $"Clicked sidebar nav -> {p}");
            });
            await PumpAsync(60);
        }

        // Real mouse click on Tools workbench card -> drills down into Search, then click '< 工具' BackButton -> returns to Home
        await Ui(() =>
        {
            var mw = host.ActiveMainWindow!;
            mw.ClickNavForE2e("Home");
            var firstCard = mw.CurrentPage!.Root.SelectableRows().OfType<UiModuleCard>().First();
            int cx = (int)((firstCard.Bounds.X + firstCard.Bounds.Width * 0.4f) * mw.Scale);
            int cy = (int)((firstCard.Bounds.Y + firstCard.Bounds.Height * 0.5f) * mw.Scale);
            nint lp = (nint)((cy << 16) | (cx & 0xFFFF));
            Win32.SendMessageW(mw.Handle, Win32.WM_LBUTTONDOWN, 1, lp);
            Win32.SendMessageW(mw.Handle, Win32.WM_LBUTTONUP, 0, lp);
            Assert(mw.CurrentPageKey == "Search", "Clicking Tools workbench card drills down to Search");

            var backBtn = mw.CurrentPage!.Root.Children.OfType<UiHeader>().First().BackButton!;
            int bx = (int)((backBtn.Bounds.X + backBtn.Bounds.Width * 0.5f) * mw.Scale);
            int by = (int)((backBtn.Bounds.Y + backBtn.Bounds.Height * 0.5f) * mw.Scale);
            nint blp = (nint)((by << 16) | (bx & 0xFFFF));
            Win32.SendMessageW(mw.Handle, Win32.WM_LBUTTONDOWN, 1, blp);
            Win32.SendMessageW(mw.Handle, Win32.WM_LBUTTONUP, 0, blp);
            Assert(mw.CurrentPageKey == "Home", "Clicking header BackButton returns to Tools workbench");
        });
        await PumpAsync(60);

        var subRoutes = new[]
        {
            "Search", "Translation", "ClipboardHistory", "Brightness", "ThreeFingerDrag", "QrScan",
            "FileDrop", "ClipboardSync", "KeyMouse", "Shortcuts", "AiServices"
        };
        foreach (var r in subRoutes)
        {
            await Ui(() =>
            {
                var mw = host.ActiveMainWindow!;
                mw.Navigate(r);
                Assert(mw.CurrentPageKey == r, $"Navigated route -> {r}");
            });
            await PumpAsync(40);
        }

        string brokenOcr = host.Tools.Paths.SubLocal("BrokenOcr");
        Directory.CreateDirectory(brokenOcr);
        foreach (string name in new[] { PaddleOcr.Det, PaddleOcr.Rec, PaddleOcr.Cls, PaddleOcr.Keys,
            PaddleOcrPackageManager.ManifestFileName, PaddleOcrPackageManager.OrtDllFileName })
            File.WriteAllText(Path.Combine(brokenOcr, name), "incomplete");
        string? previousModels = Environment.GetEnvironmentVariable("STOOLS_OCR_PPOCRV5_DIR");
        string? previousRuntime = Environment.GetEnvironmentVariable("STOOLS_ORT_DLL");
        try
        {
            Environment.SetEnvironmentVariable("STOOLS_OCR_PPOCRV5_DIR", brokenOcr);
            Environment.SetEnvironmentVariable("STOOLS_ORT_DLL", Path.Combine(brokenOcr, PaddleOcrPackageManager.OrtDllFileName));
            await Ui(() => host.ActiveMainWindow!.Navigate("Translation"));
            bool repairVisible = false;
            for (int i = 0; i < 100 && !repairVisible; i++)
            {
                await PumpAsync(30);
                await Ui(() =>
                {
                    var page = host.ActiveMainWindow!.CurrentPage!;
                    var row = page.Root.Children.OfType<UiRow>().Single(r => r.Title == "离线高精度识别");
                    var controls = ((UiInline)row.RightControl!).Children;
                    repairVisible = controls.OfType<UiText>().Any(t => t.Text.Contains("校验失败")) &&
                        controls.OfType<UiButton>().Count(b => b.Visible && b.Enabled && b.Label != "打开目录") == 2;
                });
            }
            Assert(repairVisible, "Corrupt model must offer download and import");
            report.Add("[OK] Failed OCR verification exposes both repair actions");
        }
        finally
        {
            Environment.SetEnvironmentVariable("STOOLS_OCR_PPOCRV5_DIR", previousModels);
            Environment.SetEnvironmentVariable("STOOLS_ORT_DLL", previousRuntime);
        }

        await Ui(() =>
        {
            var mw = host.ActiveMainWindow!;
            mw.Navigate("ClipboardHistory");
            Assert(host.Clipboard.TryReloadSettings(), "Clipboard settings reloaded");
            mw.RebindAfterSettingsRecovery();
            var row = mw.CurrentPage!.Root.Children.OfType<UiRow>().Single(r => r.Title == "选中后自动粘贴");
            var toggle = (UiToggle)row.RightControl!;
            bool expected = !host.Clipboard.Settings.AutoPasteOnSelect;
            toggle.Changed(expected);
            Assert(host.Clipboard.TryReloadSettings() && host.Clipboard.Settings.AutoPasteOnSelect == expected,
                "Editing a recovered setting persisted the new value");
            mw.RebindAfterSettingsRecovery();
        });
        report.Add("[OK] Editing clipboard settings after recovery persists across reloading");

        // Wait for ContextMenu startup scan to finish when switched to Tab 1
        await Ui(() =>
        {
            var mw = host.ActiveMainWindow!;
            mw.ClickNavForE2e("ContextMenu");
            var cmPage = (STools.Desktop.Ui.ContextMenuPage)mw.CurrentPage!;
            // Click Locksmith tab via OpenLocksmithForPath
            cmPage.OpenLocksmithForPath(Path.Combine(outDir, "fixture-files", "SinE_v060_测试文档.txt"));
        });
        await PumpAsync(250);
        await Ui(() => SaveSurface(host.ActiveMainWindow!.Surface, Path.Combine(outDir, "live_main_locksmith.png")));

        // Resize and verify pinned navigation and keyboard UiSegmented interaction at the minimum size.
        await Ui(() =>
        {
            var mw = host.ActiveMainWindow!;
            Win32.SetWindowPos(mw.Handle, 0, 0, 0, (int)(640 * mw.Scale), (int)(460 * mw.Scale), 0x0016);
            mw.ClickNavForE2e("Settings");
            Assert(mw.CurrentPageKey == "Settings", "Pinned Settings remains clickable in the compact window");
            // Tab 1 -> UiTabs, Tab 2 -> Appearance UiSegmented; Enter cycles Light -> Dark live
            string themeBefore = host.Tools.Settings.Theme;
            SendKey(mw.Handle, 0x09);
            SendKey(mw.Handle, 0x09);
            SendKey(mw.Handle, 0x0D);
            Assert(host.Tools.Settings.Theme == "Dark" && NativeTheme.IsDark, "Tab then Enter switches the appearance to Dark");
            host.Tools.Settings.Theme = themeBefore;
            host.Tools.SaveSettings();
            mw.ApplyTheme();
            mw.Navigate("AiServices");
            Assert(mw.CurrentPageKey == "AiServices", "AI Services tab remains reachable in the compact window");
            SaveSurface(mw.Surface, Path.Combine(outDir, "live_main_compact_ai.png"));
        });

        // Navigate Settings -> Shortcuts & AiServices, toggle Dark theme via Host, check live repaint
        await Ui(() =>
        {
            var mw = host.ActiveMainWindow!;
            mw.Navigate("Shortcuts");
            mw.Navigate("AiServices");
            mw.Navigate("Home");
            host.Tools.Settings.Theme = "Dark";
            host.Tools.SaveSettings();
            mw.ApplyTheme();
            Assert(NativeTheme.IsDark, "Live MainWindow switched to Dark theme");
            SaveSurface(mw.Surface, Path.Combine(outDir, "live_main_dark.png"));
            host.Tools.Settings.Theme = "Light";
            host.Tools.SaveSettings();
            mw.ApplyTheme();
        });
        await PumpAsync(60);

        // Close MainWindow (CloseToTray = true -> full L2 destroy!)
        await Ui(() =>
        {
            Win32.SendMessageW(mainHwnd, Win32.WM_CLOSE, 0, 0);
        });
        await PumpAsync(100);
        await Ui(() =>
        {
            Assert(host.ActiveMainWindow == null && !host.IsMainWindowVisible, "MainWindow destroyed on WM_CLOSE (CloseToTray=true)");
        });

        // Reopen MainWindow again after full destroy -> verify zero stale state
        await Ui(() =>
        {
            host.ShowMain("Devices");
            Assert(host.ActiveMainWindow is { Visible: true } && host.ActiveMainWindow.CurrentPageKey == "Devices", "MainWindow reopened cleanly on Devices");
            Win32.SendMessageW(host.ActiveMainWindow!.Handle, Win32.WM_CLOSE, 0, 0);
        });
        // Verify self-drawn NativeDropdownMenu for system tray right-click menu (0 MB retained after close!)
        await Ui(() =>
        {
            var entries = host.BuildTrayMenu();
            host.ShowNativeTrayMenu(640, 720, entries);
        });
        await PumpAsync(60);
        await Ui(() =>
        {
            Assert(NativeDropdownMenu.IsAnyOpen, "System tray right-click opened self-drawn NativeDropdownMenu");
            SaveHwndDib(NativeDropdownMenu.ActiveMenu!.Surface, Path.Combine(outDir, "live_tray_menu.png"), NativeDropdownMenu.ActiveMenu!.Surface!.Height);
            SendKey(NativeDropdownMenu.ActiveMenu!.Handle, 0x1B /* Esc */);
            Assert(!NativeDropdownMenu.IsAnyOpen, "System tray NativeDropdownMenu closed & destroyed cleanly");
        });

        await PumpAsync(1800); // Allow ScheduleIdleTrim to fire!

        var curProc = Process.GetCurrentProcess();
        curProc.Refresh();
        double wsMb = Math.Round(curProc.WorkingSet64 / (1024.0 * 1024.0), 1);
        double privMb = Math.Round(curProc.PrivateMemorySize64 / (1024.0 * 1024.0), 1);
        report.Add($"[OK] Flow 4: All 15 pages clicked, compact navigation and keyboard access, ContextMenu Locksmith scanned, Dark/Light switched, 2x destroy/reopen ok");
        report.Add($"[METRIC] Post-E2E Idle Memory after full exercise & destroy: WorkingSet={wsMb} MB, PrivateCommit={privMb} MB");
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_engine")]
    private static extern ref SearchEngine GetSearchEngine(SearchService service);

    private static Task RunOnUiAsync(NativeDispatcher ui, Action action)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.BeginInvoke(() =>
        {
            try { action(); tcs.TrySetResult(); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        });
        return tcs.Task;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs, string label)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (predicate()) return;
            await Task.Delay(30);
        }
        throw new TimeoutException("Timed out waiting for: " + label);
    }
}
