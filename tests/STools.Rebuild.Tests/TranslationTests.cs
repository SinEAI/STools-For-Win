using System.ComponentModel;
using System.Drawing;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using STools.Ai;
using STools.Contracts;
using STools.Features.Translation;
using STools.Platform.Windows;
using Xunit;
using TSettings=STools.Features.Translation.Settings;

namespace STools.Rebuild.Tests;

public sealed class TranslationTests : IDisposable
{
    private readonly string _testStateRoot;
    private readonly AiServices _services;

    private static string? FindRepository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "STools.slnx"))) return dir.FullName;
        return null;
    }

    private static string OcrAssets()
    {
        // build.ps1 stages the pinned models before testing, even on a clean machine.
        if (FindRepository() is { } root)
        {
            string cache = Path.Combine(root, ".cache", "ppocrv5");
            if (Directory.Exists(cache)) return cache;
        }
        return PaddleOcrPackageManager.DefaultSharedDirectory;
    }

    public TranslationTests()
    {
        _testStateRoot = Path.Combine(Path.GetTempPath(), "STools.TranslationTests", Guid.NewGuid().ToString("N"));
        AppPaths.Configure(_testStateRoot);
        _services = new(Path.Combine(AppPaths.SettingsDirectory, Guid.NewGuid().ToString("N")));
        TranslationEnvironment.Initialize();
        TSettings.Update(s =>
        {
            s.Modes = ["bing", "deepseek"];
            s.VisionEnabled = false;
            s.ParaphraseEnabled = false;
            s.SendAppName = false;
            s.ExtraPrompt = "";
            s.Temperature = 0.3;
        });
    }
    [Fact]
    public void EditAfterTemporaryReadFailurePreservesExistingTranslationChoices()
    {
        TSettings.Update(s => { s.OcrEngine = "windows"; s.SendAppName = false; s.ExtraPrompt = "existing"; });
        using (File.Open(TSettings.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            TSettings.Reload();
        Assert.True(TSettings.ReadFailed);
        Assert.Throws<IOException>(() => TSettings.Update(s => s.RegionHotkey = "Alt+F9"));
        Assert.True(TSettings.Reload());
        TSettings.Update(s => s.RegionHotkey = "Alt+F9");
        TSettings.Reload();
        Assert.Equal("Alt+F9", TSettings.Current.RegionHotkey);
        Assert.Equal("windows", TSettings.Current.OcrEngine);
        Assert.False(TSettings.Current.SendAppName);
        Assert.Equal("existing", TSettings.Current.ExtraPrompt);
    }

    [Fact]
    public void CorruptTranslationSettingsAreOnlyReplacedWithAnExplicitBackup()
    {
        File.WriteAllText(TSettings.FilePath, "{broken");
        Assert.False(TSettings.Reload());
        Assert.Throws<IOException>(() => TSettings.Update(s => s.VisionEnabled = true));
        Assert.Equal("{broken", File.ReadAllText(TSettings.FilePath));
        Assert.True(TSettings.Reload(reset: true));
        Assert.False(TSettings.ReadFailed);
        Assert.False(TSettings.Current.VisionEnabled);
        Assert.Equal("{broken", File.ReadAllText(Assert.Single(Directory.GetFiles(
            AppPaths.SettingsDirectory, "Translation.json.corrupt.*.bak"))));
    }

    [Fact]
    public void SettingsSaveFailurePreservesCurrentSnapshotAndSuppressesSavedEvent()
    {
        string state = Path.Combine(Path.GetTempPath(), "STools.TranslationSave", Guid.NewGuid().ToString("N"));
        AppPaths.Configure(state);
        try
        {
            TSettings.Update(s => s.VisionEnabled = false);
            string settingsFile = TSettings.FilePath;
            string original = File.ReadAllText(settingsFile);
            File.Delete(settingsFile);
            Directory.CreateDirectory(settingsFile);

            int events = 0;
            void OnSaved() => events++;
            TSettings.Saved += OnSaved;
            try
            {
                Assert.Throws<IOException>(() => TSettings.Update(s => s.VisionEnabled = true));
                Assert.False(TSettings.Current.VisionEnabled);
                Assert.Equal(0, events);

                Directory.Delete(settingsFile);
                File.WriteAllText(settingsFile, original);
                TSettings.Reload();
                Assert.False(TSettings.Current.VisionEnabled);
                TSettings.Update(s => s.VisionEnabled = true);
                Assert.True(TSettings.Current.VisionEnabled);
                Assert.Equal(1, events);
            }
            finally { TSettings.Saved -= OnSaved; }
        }
        finally
        {
            AppPaths.Configure(null);
            TSettings.Reload();
            if (Directory.Exists(state)) Directory.Delete(state, true);
        }
    }

    [Fact]
    public void ModesPreserveOrderAndRequireExplicitScreenshotOptIn()
    {
        TSettings.Update(s => s.Modes = ["vision_free", "vision", "deepseek", "dict", "bing", "bing"]);
        TestClient();
        Assert.Equal(new[]{Modes.Ai,Modes.Bing},Modes.Cycle(_services));
        TSettings.Update(s => { s.VisionEnabled = true; s.ParaphraseEnabled = true; });
        Assert.Equal(Modes.VisionFree,Modes.Cycle(_services)[0]);
        Assert.False(Modes.Unlocked("unknown",true,true));
        Assert.False(Modes.Unlocked("dict",true,true));
    }
    [Fact]
    public void MissingCredentialsSkipPaidModesWithoutChangingPreferences()
    {
        TSettings.Update(s => s.Modes = ["deepseek", "bing"]);
        Assert.Equal(new[]{Modes.Bing},Modes.Cycle(_services));
        Assert.Equal("deepseek", TSettings.Current.Modes[0]);
        Assert.False(Modes.Available(Modes.Ai,_services,out var why));Assert.Contains("AI 连接",why);
    }
    [Fact]
    public void LegacyDictModeGracefullyFallsBackToBing()
    {
        TSettings.Update(s => s.Modes = ["dict"]);
        Assert.Equal(new[]{Modes.Bing},Modes.RawConfigured());
        Assert.Equal(new[]{Modes.Bing},Modes.Configured());
        Assert.Equal(new[]{Modes.Bing},Modes.Cycle(_services));
    }

    [Fact]
    public void DisabledScreenshotToggleDoesNotSilentlyFallBackToBing()
    {
        TestClient();
        TSettings.Update(s =>
        {
            s.Modes = [Modes.Vision];
            s.VisionEnabled = false;
            s.ParaphraseEnabled = false;
        });

        Assert.Equal([Modes.Vision], Modes.RawConfigured());
        Assert.Empty(Modes.Configured());
        Assert.Empty(Modes.Cycle(_services));
        Assert.Equal("未启用", Modes.Label(""));

        TSettings.Update(s => s.VisionEnabled = true);
        Assert.Equal([Modes.Vision], Modes.Configured());
        Assert.Equal([Modes.Vision], Modes.Cycle(_services));
    }

    [Fact]
    public void BingHttpForbiddenDoesNotBlameAiApiKey()
    {
        var forbidden = new HttpRequestException("Forbidden", null, HttpStatusCode.Forbidden);
        string bingMsg = TextTranslator.DescribeError(TextTranslateMode.Bing, forbidden);
        Assert.Contains("Bing", bingMsg);
        Assert.DoesNotContain("API Key", bingMsg);

        string aiMsg = TextTranslator.DescribeError(TextTranslateMode.Ai, forbidden);
        Assert.Contains("API Key", aiMsg);
    }
    [Theory]
    [InlineData(Modes.Bing)]
    [InlineData(Modes.Ai)]
    [InlineData(Modes.Vision)]
    public void OfflineModeBlocksEveryNetworkTranslationMode(string mode)
    {
        _services.SetOfflineMode(true);

        Assert.False(Modes.Available(mode, _services, out var reason));
        Assert.Contains("联网翻译已暂停", reason);
    }

    [Fact]
    public void JsonSettingsPersistAndReloadCleanly()
    {
        TSettings.Update(s =>
        {
            s.OcrEngine = "paddle";
            s.Temperature = 0.6;
            s.ExtraPrompt = "保持术语一致";
            s.RegionHotkey = "Ctrl+Alt+W";
        });
        Assert.EndsWith("Translation.json", TSettings.FilePath, StringComparison.OrdinalIgnoreCase);
        TSettings.Reload();
        Assert.Equal("paddle", TSettings.Current.OcrEngine);
        Assert.Equal(0.6, TSettings.Current.Temperature, 3);
        Assert.Equal("保持术语一致", TSettings.Current.ExtraPrompt);
        Assert.Equal("Ctrl+Alt+W", TSettings.Current.RegionHotkey);
    }
    [Fact]
    public void RendererKeepsDimensionsAndPixelsOutsideText()
    {
        using var original=new NativeBitmap(480,180);original.Clear(Color.White);
        var line=new OLine{R=new RectangleF(32,40,150,30),Text="Settings"};
        var block=new Block{Text=line.Text,R=line.R,Cover=line.R,Bing="设置",Lines=[line]};
        using var rendered=Renderer.Draw(original,[block],b=>b.Bing);
        Assert.Equal(original.Size,rendered.Size);Assert.Equal(Color.White.ToArgb(),rendered.GetPixel(450,160).ToArgb());
        Assert.Contains(Enumerable.Range(20,150).SelectMany(y=>Enumerable.Range(20,220).Select(x=>rendered.GetPixel(x,y).ToArgb())),p=>p!=Color.White.ToArgb());
    }
    [Fact]
    public void TextRequestOmitsScreenshotAndRespectsAppNamePreference()
    {
        string? captured=null;
        using var client=new HttpClient(new FixtureHandler(request=>{captured=request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();return Reply("{\"1\":\"回归译文\"}");}));
        TSettings.Update(s => s.SendAppName = false);
        var ai = TestClient(client);
        var block=new Block{Text="Synthetic translation sample"};Llm.TranslateAll(ai.ConnectForTranslation(false),[block],"PRIVATE_APP_NAME",null,false);
        Assert.Equal("回归译文",block.Ai);Assert.NotNull(captured);Assert.DoesNotContain("image_url",captured);Assert.DoesNotContain("PRIVATE_APP_NAME",captured);
    }
    [Fact]
    public void ScreenshotRequestContainsSyntheticImageAndSelectedMode()
    {
        string? captured=null;
        using var client=new HttpClient(new FixtureHandler(request=>{captured=request.Content!.ReadAsStringAsync().GetAwaiter().GetResult();return Reply("{\"1\":\"图片译文\"}");}));
        var ai = TestClient(client);
        using var image=new NativeBitmap(16,16);var block=new Block{Text="Vision fixture"};Llm.TranslateAll(ai.ConnectForTranslation(true),[block],"",image,true);
        Assert.Equal("图片译文",block.VisionFree);Assert.Contains("data:image/png;base64",captured!);Assert.Null(block.Ai);
    }
    [Fact]
    public void PartialProviderOutputFailsExplicitlyAndCanRetry()
    {
        int requests=0;
        using var client=new HttpClient(new FixtureHandler(_=>{requests++;return Reply("{}");}));
        var ai = TestClient(client);
        var block=new Block{Text="Missing translation"};Assert.Throws<InvalidDataException>(()=>Llm.TranslateAll(ai.ConnectForTranslation(false),[block],"",null,false));
        Assert.Null(block.Ai);Assert.Equal(2,requests);
        using var retry=new HttpClient(new FixtureHandler(_=>Reply("{\"1\":\"重试成功\"}")));
        Llm.TranslateAll(new AiClient(_services, retry).ConnectForTranslation(false),[block],"",null,false);Assert.Equal("重试成功",block.Ai);
    }
    [Fact]
    public void BingTranslatesDistinctLongBlocksWithoutLosingTailsOrSplittingSurrogates()
    {
        var prefix = new string('a', 899) + "🌍";
        var first = new Block { Text = prefix + " first" };
        var second = new Block { Text = prefix + " second" };
        int posts = 0;
        using var http = new HttpClient(new FixtureHandler(req =>
        {
            if (req.Method == HttpMethod.Get)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""IG:"test" params_AbusePreventionHelper = [123,"fixture",900000]""")
                };
            Interlocked.Increment(ref posts);
            using var input = req.Content!.ReadAsStream();
            using var reader = new StreamReader(input);
            var text = Uri.UnescapeDataString(reader.ReadToEnd().Split("&text=")[1]);
            var translated = text switch
            {
                "🌍 first" => "甲",
                "🌍 second" => "乙",
                _ when text == new string('a', 899) => "开头",
                _ => throw new InvalidDataException("Unexpected or truncated OCR chunk")
            };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(new[] { new { translations = new[] { new { text = translated } } } }))
            };
        }));
        TranslationHttp.TestClient.Value = http;
        Bing.TranslateAll([first, second]);
        Assert.Equal("开头甲", first.Bing);
        Assert.Equal("开头乙", second.Bing);
        var repeat = new Block { Text = second.Text };
        Bing.TranslateAll([repeat]);
        Assert.Equal("开头乙", repeat.Bing);
        Assert.Equal(4, posts);
    }

    [Fact]
    public void HttpFailuresRemainVisibleInsteadOfSwitchingProviders()
    {
        using var client=new HttpClient(new FixtureHandler(_=>new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        TranslationHttp.TestClient.Value=client;
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://example.invalid/test");
        var exception=Assert.Throws<HttpRequestException>(()=>TranslationHttp.Send(request,TimeSpan.FromSeconds(1)));
        Assert.Contains("401",Modes.Describe(exception));
    }
    [Fact]
    public async Task CancelledSessionDoesNotStartOcrOrTranslation()
    {
        using var image=new NativeBitmap(10,10);using var session=new TranslationSession(image,false,"",_services,new(_services));
        using var cancellation=new CancellationTokenSource();cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>session.RenderAsync(Modes.Bing,cancellation.Token));
    }
    [Fact]
    public void MultipleSessionsCoexistConcurrentlyAndRendererClampsNeighborBoundsSafely()
    {
        var controller = new STools.Application.ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), Path.Combine(Path.GetTempPath(), "STools.TransMulti", Guid.NewGuid().ToString("N")));
        var service = new TranslationService(_services, new(_services));
        controller.Register(service);
        Assert.True(controller.SetEnabled(service.Key, true));

        using var img1 = new NativeBitmap(60, 40);
        using var img2 = new NativeBitmap(80, 50);
        using var s1 = service.CreateSession(img1, false, "App1");
        using var s2 = service.CreateSession(img2, false, "App2");
        Assert.Equal(2, service.ActiveSessionCount);

        s1.Dispose();
        Assert.Equal(1, service.ActiveSessionCount);
        s2.Dispose();
        Assert.Equal(0, service.ActiveSessionCount);
        controller.Dispose();

        // Neighbor-aware reflow + parallel thread-safety check
        Parallel.For(0, 8, _ =>
        {
            using var canvas = new NativeBitmap(260, 140);
            using (var g = new NativeSurfacePainter(canvas))
            {
                g.Clear(Color.White);
                // Sentinel pixel row inside the lower block's region
                g.FillRect(new RectangleF(20, 62, 120, 22), Color.FromArgb(255, 12, 180, 90));
            }
            var topLine = new OLine { R = new RectangleF(20, 20, 90, 20), Text = "Long option label" };
            var topBlock = new Block { Text = topLine.Text, R = topLine.R, Cover = topLine.R, Bing = "这是一段明显超长需要自动折行的中文翻译结果", Lines = [topLine] };
            var bottomLine = new OLine { R = new RectangleF(20, 62, 120, 22), Text = "UnchangedBrand" };
            var bottomBlock = new Block { Text = bottomLine.Text, R = bottomLine.R, Cover = bottomLine.R, Bing = "UnchangedBrand", Lines = [bottomLine] };

            using var rendered = Renderer.Draw(canvas, [topBlock, bottomBlock], b => b.Bing);
            // Bottom block's sentinel pixels at Y=70 must NOT be overwritten by topBlock's white background expansion!
            Assert.Equal(Color.FromArgb(255, 12, 180, 90).ToArgb(), rendered.GetPixel(40, 70).ToArgb());
        });
    }

    [Fact]
    public void IncompleteLocalOcrDirectoryIsNotTreatedAsInstalledAndLiveRecognitionWorks()
    {
        string emptyDir = Path.Combine(_testStateRoot, "empty-ocr");
        Directory.CreateDirectory(emptyDir);
        string fakeInstalled = Path.Combine(Path.GetTempPath(), "STools.FakeOcr", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(fakeInstalled);
        PaddleOcrPackageManager.WriteManifestFile(fakeInstalled);
        File.WriteAllText(Path.Combine(fakeInstalled, PaddleOcr.Det), "stub");
        File.WriteAllText(Path.Combine(fakeInstalled, PaddleOcr.Rec), "stub");
        File.WriteAllText(Path.Combine(fakeInstalled, PaddleOcr.Cls), "stub");
        File.WriteAllText(Path.Combine(fakeInstalled, PaddleOcr.Keys), "stub");
        File.WriteAllText(Path.Combine(fakeInstalled, PaddleOcrPackageManager.OrtDllFileName), "stub");

        try
        {
            PaddleOcr.TestDirectoryOverride = emptyDir;
            Assert.False(PaddleOcr.Available);

            PaddleOcr.TestDirectoryOverride = fakeInstalled;
            Assert.True(PaddleOcr.Available);
            Assert.False(PaddleOcrPackageManager.VerifyDirectoryHashes(fakeInstalled));
            Assert.Equal(fakeInstalled, PaddleOcr.ActiveDirectory);
            Assert.DoesNotContain("未找到", Ocr.Describe());
            using var stubSample = new NativeBitmap(4, 4);
            Assert.Throws<InvalidDataException>(() => PaddleOcr.Recognize(stubSample));
        }
        finally
        {
            PaddleOcr.Stop();
            PaddleOcr.TestDirectoryOverride = null;
            PaddleOcr.TestOrtDllOverride = null;
            if (Directory.Exists(fakeInstalled)) Directory.Delete(fakeInstalled, true);
        }

        // Verify real PP-OCRv5 recognition (English + Chinese).
        string sharedDir = OcrAssets();
        Assert.True(PaddleOcrPackageManager.VerifyModelDirectory(sharedDir, out var modelErr),
            $"Run build.ps1 to prepare the PP-OCRv5 fixture. {modelErr}");
        string ortDll = Path.Combine(sharedDir, PaddleOcrPackageManager.OrtDllFileName);
        Assert.True(PaddleOcrPackageManager.VerifyOrtDll(ortDll),
            $"Expected verified onnxruntime.dll for PP-OCRv5 (resolved={ortDll})");

        try
        {
            PaddleOcr.TestDirectoryOverride = sharedDir;
            PaddleOcr.TestOrtDllOverride = ortDll;
            PaddleOcr.AllowInProcessInTests = true;

            using var sampleEn = new NativeBitmap(360, 96);
            using (var g = new NativeSurfacePainter(sampleEn))
            {
                g.Clear(Color.White);
                g.DrawText("Translation Settings", "Segoe UI", 26f, Color.Black,
                    new RectangleF(20f, 18f, 320f, 54f), 400, TextAlign.Near, TextAlign.Center, singleLine: true);
            }
            var enLines = PaddleOcr.Recognize(sampleEn);
            Assert.Contains(enLines, l => l.Text.Contains("Settings", StringComparison.OrdinalIgnoreCase));

            using var sampleZh = new NativeBitmap(380, 96);
            using (var g = new NativeSurfacePainter(sampleZh))
            {
                g.Clear(Color.White);
                g.DrawText("屏幕翻译设置 2026", "Microsoft YaHei UI", 26f, Color.Black,
                    new RectangleF(20f, 18f, 340f, 54f), 400, TextAlign.Near, TextAlign.Center, singleLine: true);
            }
            var zhLines = PaddleOcr.Recognize(sampleZh);
            Assert.Contains(zhLines, l => l.Text.Contains("屏幕翻译") || l.Text.Contains("2026"));

            // Verify binary worker pipe protocol end-to-end
            using var reqStream = new MemoryStream();
            using var respStream = new MemoryStream();
            byte[] bgra = new byte[sampleEn.Width * sampleEn.Height * 4];
            Marshal.Copy(sampleEn.Bits, bgra, 0, bgra.Length);
            PaddleOcr.WriteRequestFrame(reqStream, sampleEn.Width, sampleEn.Height, bgra);
            reqStream.Position = 0;
            Assert.Equal(0, PaddleOcr.RunWorkerStreams(sharedDir, ortDll!, reqStream, respStream));
            respStream.Position = 0;
            Assert.True(PaddleOcr.ReadResponseFrame(respStream, out byte[] readyPayload));
            Assert.Empty(readyPayload);
            Assert.True(PaddleOcr.ReadResponseFrame(respStream, out byte[] resultPayload));
            var pipedLines = PaddleOcr.DecodeLinesPayload(resultPayload);
            Assert.Contains(pipedLines, l => l.Text.Contains("Settings", StringComparison.OrdinalIgnoreCase));

            // Exercise the real out-of-process `STools.exe --ocr-worker` subprocess when built
            string desktopExe = FindRepository() is { } root
                ? Path.Combine(root, "src", "STools.Desktop", "bin", "Release", "STools.exe")
                : "";
            if (File.Exists(desktopExe))
            {
                PaddleOcr.Stop();
                PaddleOcr.AllowInProcessInTests = false;
                PaddleOcr.WorkerExecutableOverride = desktopExe;
                var workerEn = PaddleOcr.Recognize(sampleEn);
                Assert.Contains(workerEn, l => l.Text.Contains("Settings", StringComparison.OrdinalIgnoreCase));
                var workerZh = PaddleOcr.Recognize(sampleZh);
                Assert.Contains(workerZh, l => l.Text.Contains("屏幕翻译") || l.Text.Contains("2026"));
            }

            // Concurrent Stop() calls (e.g., idle timer vs manual disable) must remain race-free
            Parallel.For(0, 8, _ => PaddleOcr.Stop());
        }
        finally
        {
            PaddleOcr.Stop();
            PaddleOcr.AllowInProcessInTests = false;
            PaddleOcr.TestDirectoryOverride = null;
            PaddleOcr.TestOrtDllOverride = null;
            PaddleOcr.WorkerExecutableOverride = null;
        }
    }

    [Fact]
    public void PpOcrV5GeometryAndCtcDecoderMatchReferenceBehavior()
    {
        var decoder = PpOcrV5Engine.CtcDecoder.FromDictString("中\n文\nA\nB\n");
        Assert.Equal(6, decoder.VocabLength);
        const int steps = 6, vocab = 6;
        int[] seq = [1, 1, 0, 2, 5, 3]; // -> "中文 A"
        float[] probs = new float[steps * vocab];
        Array.Fill(probs, 0.01f);
        for (int t = 0; t < steps; t++) probs[t * vocab + seq[t]] = 0.95f;
        var decoded = decoder.DecodeBatch(probs, 1, steps, vocab);
        Assert.Equal("中文 A", decoded[0].Text);
        Assert.True(decoded[0].Confidence > 0.90f);

        const int w = 128, h = 64;
        float[] probMap = new float[w * h];
        for (int y = 20; y < 36; y++)
            for (int x = 16; x < 104; x++)
                probMap[y * w + x] = 0.92f;
        var boxes = PpOcrV5Engine.DbBoxesFromProbMap(probMap, w, h, 256f, 128f);
        var box = Assert.Single(boxes);
        Assert.True(box.Score > 0.85f);
        Assert.True(box.Quad[0].X < 32f && box.Quad[1].X > 208f);
        Assert.True(box.Quad[0].Y < 40f && box.Quad[3].Y > 72f);
    }
    [Fact]
    public void BingWarmupAndStopAreIdempotentAndSafe()
    {
        // Calling Stop() repeatedly before or after Warmup() must never throw or leak background timers
        Bing.Stop();
        Bing.Warmup();
        Bing.Warmup();
        Bing.Stop();
        Bing.Stop();
    }

    [Fact]
    public void VisionImageEncodingUsesLosslessPngForSmallCropsAndJpegForLargeCrops()
    {
        using var small = new NativeBitmap(160, 90);
        small.Clear(Color.White);
        string smallUri = Llm.EncodeImage(small);
        Assert.StartsWith("data:image/png;base64,", smallUri);

        using var large = new NativeBitmap(960, 640);
        for (int y = 0; y < 640; y++)
        {
            for (int x = 0; x < 960; x++)
            {
                int r = 20 + (x * 200) / 960;
                int gr = 40 + (y * 100) / 640;
                int b = 80 + ((x + y) * 140) / 1600;
                large.SetPixel(x, y, Color.FromArgb(255, r, gr, b));
            }
        }
        string largeUri = Llm.EncodeImage(large);
        Assert.StartsWith("data:image/jpeg;base64,", largeUri);

        byte[] pngBytes = large.ToPngBytes();
        byte[] jpegBytes = Convert.FromBase64String(largeUri["data:image/jpeg;base64,".Length..]);
        Assert.True(jpegBytes.Length < pngBytes.Length / 2, $"Expected JPEG ({jpegBytes.Length} B) to be well under half of PNG ({pngBytes.Length} B)");
    }

    [Fact]
    public async Task PartialAiTranslationPreservesTranslatedBlocksInsteadOfDiscardingScreen()
    {
        int calls = 0;
        using var client = new HttpClient(new FixtureHandler(_ =>
        {
            calls++;
            // First call translates 2 of 3 blocks; retry for the single missed block still returns empty {}
            return calls == 1
                ? Reply("{\"1\":\"设置\",\"2\":\"外观\"}")
                : Reply("{}");
        }));
        var ai = TestClient(client);
        var b1 = new Block { Text = "Settings-Partial-1" };
        var b2 = new Block { Text = "Appearance-Partial-2" };
        var b3 = new Block { Text = "Unmatched-Partial-3" };

        var summary = await Llm.TranslateBatchAsync(ai.ConnectForTranslation(false), [b1, b2, b3], "", null, false, CancellationToken.None);

        Assert.Equal(3, summary.TotalCount);
        Assert.Equal(2, summary.TranslatedCount);
        Assert.Equal(1, summary.MissingCount);
        Assert.False(summary.HadPartialError);
        Assert.Equal("设置", b1.Ai);
        Assert.Equal("外观", b2.Ai);
        Assert.Null(b3.Ai);
    }

    [Fact]
    public void LayoutMergesCenteredMultiLineParagraphAndAllowsAccentedLatinSafely()
    {
        // Centered 2-line dialog text (line 2 is narrower & shifted right, sharing center X = 200)
        var line1 = new OLine { R = new RectangleF(70, 40, 260, 20), Text = "Are you sure you want to" };
        var line2 = new OLine { R = new RectangleF(110, 66, 180, 20), Text = "delete this project?" };
        var merged = Layout.Group([line1, line2]);
        Assert.Single(merged);
        Assert.Equal("Are you sure you want to delete this project?", merged[0].Text);

        // Stacked single-word centered buttons must NOT merge
        var btn1 = new OLine { R = new RectangleF(160, 120, 80, 20), Text = "Save" };
        var btn2 = new OLine { R = new RectangleF(150, 146, 100, 20), Text = "Cancel" };
        var separate = Layout.Group([btn1, btn2]);
        Assert.Equal(2, separate.Count);

        // Accented Latin loanwords pass ShouldTranslate, while Chinese / Kana / Hangul remain skipped
        Assert.True(Layout.ShouldTranslate(new Block { Text = "Café résumé" }));
        Assert.True(Layout.ShouldTranslate(new Block { Text = "über" }));
        Assert.False(Layout.ShouldTranslate(new Block { Text = "设置中心" }));
        Assert.False(Layout.ShouldTranslate(new Block { Text = "カタカナ" }));
        Assert.False(Layout.ShouldTranslate(new Block { Text = "12345" }));
    }

    [Fact]
    public void RendererUsesCenteredButtonInnerPaddingWithoutOverwritingBorder()
    {
        // 220x60 white button surrounded by a crisp 2px dark border at x=10..210, y=10..50
        using var canvas = new NativeBitmap(220, 60);
        using (var g = new NativeSurfacePainter(canvas))
        {
            g.Clear(Color.FromArgb(255, 240, 240, 240));
            g.FillRect(new RectangleF(12, 12, 196, 36), Color.White);
            g.StrokeRect(new RectangleF(11, 11, 198, 38), Color.FromArgb(255, 40, 40, 40), 2f);
            g.DrawText("Save", "Segoe UI", 18f, Color.Black,
                new RectangleF(90f, 19f, 60f, 22f), 400, TextAlign.Near, TextAlign.Near, singleLine: true);
        }

        // Centered short word "Save" (40px wide) inside a 196px-wide button -> translated to wider "保存当前更改"
        var line = new OLine { R = new RectangleF(90, 20, 40, 20), Text = "Save" };
        var block = new Block { Text = "Save", R = line.R, Cover = line.R, Bing = "保存当前更改", Lines = [line] };

        using var rendered = Renderer.Draw(canvas, [block], b => b.Bing);

        // Button's left & right dark border pixels must stay 100% intact
        Assert.Equal(Color.FromArgb(255, 40, 40, 40).ToArgb(), rendered.GetPixel(11, 30).ToArgb());
        Assert.Equal(Color.FromArgb(255, 40, 40, 40).ToArgb(), rendered.GetPixel(209, 30).ToArgb());
        // Translated wider Chinese text should have expanded horizontally beyond the original 90..130px box into button padding!
        bool expandedLeft = Enumerable.Range(60, 28).Any(x => rendered.GetPixel(x, 30).ToArgb() != Color.White.ToArgb());
        bool expandedRight = Enumerable.Range(132, 28).Any(x => rendered.GetPixel(x, 30).ToArgb() != Color.White.ToArgb());
        Assert.True(expandedLeft && expandedRight, "Expected centered button translation to use symmetrical inner padding instead of cramping into 40px");
    }

    private sealed class StalledBody : MemoryStream
    {
        public bool Reading { get; private set; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Reading = true;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OcrDownloadBoundsStalledBodiesAndDistinguishesUserCancellation(bool cancel)
    {
        using var body = new StalledBody();
        using var http = new HttpClient(new FixtureHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StreamContent(body) })) { Timeout = TimeSpan.FromMilliseconds(cancel ? 10000 : 350) };
        using var stop = new CancellationTokenSource();
        string zip = Path.Combine(_testStateRoot, "stalled.zip");
        var download = PaddleOcrPackageManager.DownloadArchiveAsync(http, "https://test.invalid/ocr", zip, null, stop.Token);
        Assert.True(body.Reading);
        if (cancel)
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TimeSpan.FromSeconds(4)));
        }
        else
        {
            var error = await Assert.ThrowsAsync<TimeoutException>(() => download.WaitAsync(TimeSpan.FromSeconds(4)));
            Assert.Contains("离线引擎包", error.Message);
        }
        using var unlocked = File.Open(zip, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void OcrMirrorCanRetrySameDestinationAfterPayloadFailsVerification()
    {
        byte[] payload = "valid"u8.ToArray();
        var allowed = new[] { ((long)payload.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload))) };
        string zip = Path.Combine(_testStateRoot, "mirrors.zip");
        string dest = Path.Combine(_testStateRoot, "runtime.bin");
        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            using (var bad = archive.CreateEntry("bad").Open()) bad.Write("wrong"u8);
            using (var good = archive.CreateEntry("good").Open()) good.Write(payload);
        }
        using var mirrors = ZipFile.OpenRead(zip);
        void Extract(string name) => PaddleOcrPackageManager.ExtractAndVerifyAnyEntry(
            mirrors.GetEntry(name)!, dest, allowed, CancellationToken.None);

        Assert.Throws<InvalidDataException>(() => Extract("bad"));
        Extract("good");
        Assert.Equal(payload, File.ReadAllBytes(dest));
        Assert.Throws<IOException>(() => Extract("bad"));
        Assert.Equal(payload, File.ReadAllBytes(dest));
    }

    [Fact]
    public void LegacyModelCleanupLeavesOtherFilesInPlace()
    {
        string legacy = Path.Combine(AppPaths.LocalDataDirectory, "Translation", "ocr");
        Assert.StartsWith(_testStateRoot + Path.DirectorySeparatorChar, Path.GetFullPath(legacy), StringComparison.OrdinalIgnoreCase);
        string models = Directory.CreateDirectory(Path.Combine(legacy, "models")).FullName;
        string worker = Path.Combine(legacy, "RapidOCR-json.exe");
        string model = Path.Combine(models, "dict_chinese.txt");
        string custom = Path.Combine(models, "other-model.txt");
        File.WriteAllText(worker, "old worker");
        File.WriteAllText(model, "old dictionary");
        File.WriteAllText(custom, "unrelated");
        PaddleOcrPackageManager.CleanupLegacyV4Directory();
        Assert.False(File.Exists(worker));
        Assert.False(File.Exists(model));
        Assert.Equal("unrelated", File.ReadAllText(custom));
    }

    [Fact]
    public async Task PaddleOcrPackageManagerVerifiesHashesRejectsTamperedArchiveAndReclaimsSpace()
    {
        string sourceShared = OcrAssets();
        Assert.True(PaddleOcrPackageManager.VerifyModelDirectory(sourceShared, out var error), error);

        string isolatedTarget = Path.Combine(_testStateRoot, "SinE", "Shared", "Ocr", "PP-OCRv5");
        string zipDir = Path.Combine(_testStateRoot, "zips");
        Directory.CreateDirectory(zipDir);
        string validZip = Path.Combine(zipDir, "valid-ppocrv5.zip");
        using (var zip = ZipFile.Open(validZip, ZipArchiveMode.Create))
        {
            foreach (string name in PaddleOcrPackageManager.ModelAssets.Select(s => s.FileName)
                .Append(PaddleOcrPackageManager.OrtDllFileName).Append(PaddleOcrPackageManager.ManifestFileName))
                zip.CreateEntryFromFile(Path.Combine(sourceShared, name), "PP-OCRv5/" + name, CompressionLevel.Fastest);
        }

        try
        {
            PaddleOcr.TestDirectoryOverride = isolatedTarget;
            using var cancel = new CancellationTokenSource();
            void CancelBeforeSwitch(OcrDownloadProgress p)
            {
                Assert.True(PaddleOcrPackageManager.IsDownloading);
                Assert.Equal(p.StatusText, PaddleOcrPackageManager.CurrentStatusText);
                if (p.Fraction is > 0.9 and < 1) cancel.Cancel();
            }
            PaddleOcrPackageManager.ProgressChanged += CancelBeforeSwitch;
            try
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                    PaddleOcrPackageManager.InstallFromZipAsync(validZip, cancellationToken: cancel.Token));
            }
            finally { PaddleOcrPackageManager.ProgressChanged -= CancelBeforeSwitch; }
            Assert.False(PaddleOcrPackageManager.IsDownloading);
            Assert.Empty(PaddleOcrPackageManager.CurrentStatusText);
            Assert.False(Directory.Exists(isolatedTarget));
            Assert.Empty(Directory.EnumerateDirectories(Path.GetDirectoryName(isolatedTarget)!, "*.staging.*"));

            string extraDir = Directory.CreateDirectory(Path.Combine(isolatedTarget, "other-data")).FullName;
            string extraFile = Path.Combine(isolatedTarget, "notes.txt");
            File.WriteAllText(extraFile, "preserve");
            File.WriteAllText(Path.Combine(extraDir, "test.txt"), "nested");
            await PaddleOcrPackageManager.InstallFromZipAsync(validZip);
            Assert.Equal("preserve", File.ReadAllText(extraFile));
            Assert.Equal("nested", File.ReadAllText(Path.Combine(extraDir, "test.txt")));
            Assert.True(PaddleOcrPackageManager.IsInstalled);
            Assert.True(PaddleOcrPackageManager.VerifyDirectoryHashes(isolatedTarget));
            Assert.True(PaddleOcrPackageManager.GetInstalledBytes() > 25 * 1024 * 1024);

            // Verify generated manifest.json strictly conforms to SWork's SinE Shared PP-OCRv5 contract
            string manifestJson = File.ReadAllText(Path.Combine(isolatedTarget, PaddleOcrPackageManager.ManifestFileName));
            using (var doc = JsonDocument.Parse(manifestJson))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("schema_version").GetInt32());
                Assert.Equal("PP-OCRv5", doc.RootElement.GetProperty("engine_id").GetString());
                Assert.Equal("mobile", doc.RootElement.GetProperty("variant").GetString());
                var files = doc.RootElement.GetProperty("files");
                foreach (string role in new[] { "det", "cls", "rec", "dict" })
                {
                    var f = files.GetProperty(role);
                    Assert.Equal(64, f.GetProperty("sha256").GetString()!.Length);
                    Assert.True(f.GetProperty("size").GetInt64() > 0);
                }
            }

            // Tampered archive must be rejected without corrupting existing verified installation
            string tamperedRoot = Path.Combine(zipDir, "tampered-src", "PP-OCRv5");
            Directory.CreateDirectory(tamperedRoot);
            foreach (string name in new[]
            {
                PaddleOcrPackageManager.DetFileName,
                PaddleOcrPackageManager.ClsFileName,
                PaddleOcrPackageManager.RecFileName,
                PaddleOcrPackageManager.DictFileName,
                PaddleOcrPackageManager.OrtDllFileName
            })
            {
                File.WriteAllText(Path.Combine(tamperedRoot, name), "tampered-payload");
            }
            string tamperedZip = Path.Combine(zipDir, "tampered-ppocrv5.zip");
            ZipFile.CreateFromDirectory(Path.Combine(zipDir, "tampered-src"), tamperedZip);

            await Assert.ThrowsAsync<InvalidDataException>(() => PaddleOcrPackageManager.InstallFromZipAsync(tamperedZip));
            Assert.True(PaddleOcrPackageManager.VerifyDirectoryHashes(isolatedTarget));

            PaddleOcrPackageManager.RemoveLocalPackage();
            Assert.False(PaddleOcrPackageManager.IsInstalled);
            Assert.Equal(0, PaddleOcrPackageManager.GetInstalledBytes());
            Assert.Equal("preserve", File.ReadAllText(extraFile));
            Assert.Equal("nested", File.ReadAllText(Path.Combine(extraDir, "test.txt")));
        }
        finally
        {
            PaddleOcr.Stop();
            PaddleOcr.TestDirectoryOverride = null;
            PaddleOcr.TestOrtDllOverride = null;
        }
    }

    [Fact]
    public void OcrUpstreamSourcesUseOfficialMirrorsOnlyAndAcceptBothMicrosoftOrtPayloads()
    {
        string[] allowedHosts =
        [
            "pypi.tuna.tsinghua.edu.cn",
            "mirrors.aliyun.com",
            "files.pythonhosted.org",
            "github.com"
        ];
        Assert.NotEmpty(PaddleOcrPackageManager.OrtArchiveUrls);
        Assert.All(PaddleOcrPackageManager.OrtArchiveUrls, url =>
        {
            Assert.StartsWith("https://", url, StringComparison.Ordinal);
            Assert.Contains(new Uri(url).Host, allowedHosts, StringComparer.OrdinalIgnoreCase);
        });
        Assert.Contains(PaddleOcrPackageManager.OrtArchiveUrls, u => u.Contains("pypi.tuna.tsinghua.edu.cn", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(PaddleOcrPackageManager.OrtArchiveUrls, u => u.Contains("mirrors.aliyun.com", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(PaddleOcrPackageManager.OrtArchiveUrls, u => u.Contains("files.pythonhosted.org", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(PaddleOcrPackageManager.OrtArchiveUrls, u => u.Contains("github.com/microsoft/onnxruntime", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(2, PaddleOcrPackageManager.AcceptedOrtPayloads.Length);
    }

    [Fact]
    public void WinRtNativeOcrRecognizesRenderedTextWithoutSdkProjection()
    {
        nint probeEngine = WinRtOcrInterop.TryCreateEngine("en-US");
        if (probeEngine == 0) probeEngine = WinRtOcrInterop.TryCreateEngine(null);
        if (probeEngine == 0) return;
        Marshal.Release(probeEngine);

        using var sample = new NativeBitmap(360, 96);
        using (var g = new NativeSurfacePainter(sample))
        {
            g.Clear(Color.White);
            g.DrawText("Window Display 100%", "Segoe UI", 28f, Color.Black,
                new RectangleF(20f, 20f, 320f, 52f), 400, TextAlign.Near, TextAlign.Center, singleLine: true);
        }

        var lines = Ocr.Recognize(sample, false, out _, "winrt");
        Assert.NotEmpty(lines);
        Assert.Contains(lines, l => l.Text.Contains("Window", StringComparison.OrdinalIgnoreCase) || l.Text.Contains("Display", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SessionHitTestSelectsSingleBlockForDoubleClickCopy()
    {
        var blocks = new List<Block>
        {
            new() { Text = "Save changes", Bing = "保存更改", Ai = "保存修改", R = new RectangleF(20, 20, 120, 24), Cover = new RectangleF(18, 18, 124, 28) },
            new() { Text = "https://github.com/SinEAI/STools", Skip = true, Bing = "https://github.com/SinEAI/STools", R = new RectangleF(20, 80, 260, 22), Cover = new RectangleF(20, 80, 260, 22) }
        };

        // Hit translated block -> returns current mode's translation
        Assert.True(TranslationSession.TryHitBlockText(blocks, 60, 30, Modes.Ai, copyOriginal: false, out var aiText, out var rect));
        Assert.Equal("保存修改", aiText);
        Assert.Equal(20, rect.X);

        // Shift+double-click -> returns exact original text
        Assert.True(TranslationSession.TryHitBlockText(blocks, 60, 30, Modes.Ai, copyOriginal: true, out var origText, out _));
        Assert.Equal("Save changes", origText);

        // Hit skipped/untranslated URL block -> still copies cleanly
        Assert.True(TranslationSession.TryHitBlockText(blocks, 100, 90, Modes.Ai, copyOriginal: false, out var urlText, out _));
        Assert.Equal("https://github.com/SinEAI/STools", urlText);

        // Empty margin -> returns false
        Assert.False(TranslationSession.TryHitBlockText(blocks, 400, 300, Modes.Ai, copyOriginal: false, out _, out _));
    }

    [Fact]
    public void SelectionSurfacePrimitivesMatchExactPixelsAndSubRectBindDc()
    {
        // 1. CreateDimmedCopy LUT pass must be bit-exact with Clone + FillRect(blackAlpha)
        using var src = new NativeBitmap(32, 16);
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
                src.SetPixel(x, y, Color.FromArgb(255, (x * 8) & 0xFF, (y * 16) & 0xFF, ((x + y) * 5) & 0xFF));
        using var expected = src.Clone();
        expected.FillRect(new Rectangle(0, 0, expected.Width, expected.Height), Color.FromArgb(95, 0, 0, 0));
        using var actual = src.CreateDimmedCopy(95);
        for (int y = 0; y < src.Height; y++)
            for (int x = 0; x < src.Width; x++)
                Assert.Equal(expected.GetPixel(x, y).ToArgb(), actual.GetPixel(x, y).ToArgb());

        // 2. StrokeRect with semi-transparent color must never double-blend corners or touch interior
        using var strokeCanvas = new NativeBitmap(20, 20);
        strokeCanvas.Clear(Color.White);
        strokeCanvas.StrokeRect(new Rectangle(2, 2, 10, 10), Color.FromArgb(140, 20, 20, 18), 2);
        Assert.Equal(strokeCanvas.GetPixel(2, 2).ToArgb(), strokeCanvas.GetPixel(6, 2).ToArgb());
        Assert.Equal(Color.White.ToArgb(), strokeCanvas.GetPixel(6, 6).ToArgb());

        // 3. NativeSurfacePainter sub-rect BindDC maps full-bitmap coordinates accurately and preserves exterior
        using var subCanvas = new NativeBitmap(120, 80);
        subCanvas.Clear(Color.FromArgb(255, 10, 20, 30));
        using (var painter = new NativeSurfacePainter(subCanvas, new Rectangle(40, 25, 30, 20), opaque: true))
        {
            painter.FillRect(new RectangleF(45, 30, 10, 8), Color.FromArgb(255, 250, 194, 50));
        }
        Assert.Equal(Color.FromArgb(255, 250, 194, 50).ToArgb(), subCanvas.GetPixel(50, 34).ToArgb());
        Assert.Equal(Color.FromArgb(255, 10, 20, 30).ToArgb(), subCanvas.GetPixel(42, 27).ToArgb());
        Assert.Equal(Color.FromArgb(255, 10, 20, 30).ToArgb(), subCanvas.GetPixel(10, 10).ToArgb());
    }

    [Fact]
    public void StripIconsClampsOutOfBoundsAndNonFiniteOcrBoxesSafely()
    {
        using var bmp = new NativeBitmap(200, 60);
        bmp.Clear(Color.White);
        var lines = new List<OLine>
        {
            // Bottom-edge WinOCR box where padY allows y1 - y0 >= 3 while box.Top >= H
            new() { R = new RectangleF(4f, 60f, 160f, 20f), Text = "8 Settings" },
            // Top-edge WinOCR box where padY allows y1 - y0 >= 3 while box.Bottom <= 0
            new() { R = new RectangleF(4f, -20f, 160f, 20f), Text = "8 Header" },
            // Explicit PaddleOCR box slightly beyond edges + non-finite coordinates
            new() { R = new RectangleF(-10f, 59.5f, 180f, 16f), Box = new RectangleF(-10f, 61f, 180f, 18f), Text = "Item" },
            new() { R = new RectangleF(float.NaN, 10f, 100f, 16f), Text = "Broken" },
        };

        Ocr.StripIcons(bmp, lines);
        Assert.Equal(4, lines.Count);
    }

    [Fact]
    public void StripIconsDoesNotRewriteTextWhenNoIconGapIsFound()
    {
        using var bmp = new NativeBitmap(80, 40);
        bmp.Clear(Color.White);
        var lines = new List<OLine>
        {
            new() { R = new RectangleF(2, 8, 70, 18), Text = "°C today" }
        };
        Ocr.StripIcons(bmp, lines);
        Assert.Equal("°C today", lines[0].Text);
    }

    [Fact]
    public void RendererDrawDoesNotIndexPastALineThatStartsOutsideTheBitmap()
    {
        using var bmp = new NativeBitmap(200, 100);
        bmp.Clear(Color.White);
        var block = new Block
        {
            R = new RectangleF(201, 92, 40, 16),
            Text = "outside",
            Lines = [new OLine { R = new RectangleF(201, 92, 40, 16), Text = "outside" }]
        };
        using var drawn = Renderer.Draw(bmp, [block], _ => "译文");
        Assert.Equal(200, drawn.Width);
    }

    private AiClient TestClient(HttpClient? transport = null)
    {
        _services.Save(AiProfile.Preset(AiProvider.DeepSeek), "synthetic-test-key");
        return new(_services, transport);
    }
    private static HttpResponseMessage Reply(string content)=>new(HttpStatusCode.OK){Content=new StringContent(JsonSerializer.Serialize(new{choices=new[]{new{message=new{content}}}}),Encoding.UTF8,"application/json")};
    private sealed class FixtureHandler(Func<HttpRequestMessage,HttpResponseMessage> respond):HttpMessageHandler
    {
        protected override HttpResponseMessage Send(HttpRequestMessage request,CancellationToken cancellationToken){cancellationToken.ThrowIfCancellationRequested();var reply=respond(request);reply.RequestMessage=request;return reply;}
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)=>Task.FromResult(Send(request,cancellationToken));
    }
    public void Dispose()
    {
        TranslationHttp.TestClient.Value = null;
        TranslationEnvironment.Cancellation = default;
        AppPaths.Configure(null);
        try { if (Directory.Exists(_testStateRoot)) Directory.Delete(_testStateRoot, true); } catch { }
    }
}

public sealed class DesktopCaptureTests
{
    [Fact]
    public void MissingScreenOrFailedBlitDoesNotProduceABlankScreenshot()
    {
        using var synthetic = new NativeBitmap(2, 2);
        var area = new Rectangle(Point.Empty, synthetic.Size);
        Assert.Throws<InvalidOperationException>(() => DesktopCapture.CopyScreenPixels(0, synthetic.MemoryDc, area));
        Assert.Throws<Win32Exception>(() => DesktopCapture.CopyScreenPixels(synthetic.MemoryDc, 0, area));
    }
}
