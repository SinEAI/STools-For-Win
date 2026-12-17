using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using STools.Ai;
using STools.Contracts;
using STools.Features.Search;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class AiServiceTests
{
    private readonly string _directory = Path.Combine(AppPaths.LocalDataDirectory, "AiTests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task UnreadableSettingsDoNotReenableBingOrOverwriteSavedKeys()
    {
        var original = new AiServices(_directory);
        var saved = original.Save(AiProfile.Preset(AiProvider.DeepSeek), "synthetic-key");
        original.SetOfflineMode(true);
        AiServices unavailable;
        using (File.Open(original.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            unavailable = new AiServices(_directory);

        Assert.True(unavailable.SettingsReadFailed);
        Assert.True(unavailable.OfflineMode);
        Assert.Throws<IOException>(() => unavailable.SetOfflineMode(false));
        Assert.Throws<IOException>(() => unavailable.Save(AiProfile.Preset(AiProvider.DeepSeek), "replacement"));
        using var http = new HttpClient(new Handler((_, _) => throw new InvalidOperationException("unexpected request")));
        var translator = new TextTranslator(unavailable, new AiClient(unavailable, http), http);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            translator.TranslateAsync("private", TextTranslateMode.Bing, default));
        Assert.Contains("离线", ex.Message);
        var recovered = new AiServices(_directory);
        Assert.True(recovered.OfflineMode);
        Assert.Equal(saved, Assert.Single(recovered.Profiles));
    }

    [Theory]
    [InlineData("{bad")]
    [InlineData("""{"Connections":[null]}""")]
    [InlineData("""{"Connections":[{"Profile":null}]}""")]
    public void MalformedServiceSettingsStayOfflineAndIntact(string json)
    {
        Directory.CreateDirectory(_directory);
        string file = Path.Combine(_directory, "AiServices.json");
        File.WriteAllText(file, json);
        var services = new AiServices(_directory);
        Assert.True(services.OfflineMode);
        Assert.Empty(services.Profiles);
        Assert.Throws<IOException>(() => services.SetOfflineMode(false));
        Assert.Equal(json, File.ReadAllText(file));
    }

    [Fact]
    public void AiServicesCanReloadAfterUnlockAndBackupResetWhenCorrupt()
    {
        var original = new AiServices(_directory);
        var saved = original.Save(AiProfile.Preset(AiProvider.DeepSeek), "synthetic-key");
        original.SetOfflineMode(false);

        AiServices blocked;
        using (File.Open(original.FilePath, FileMode.Open, FileAccess.Read, FileShare.None))
            blocked = new AiServices(_directory);

        Assert.True(blocked.SettingsReadFailed);
        Assert.True(blocked.OfflineMode);
        Assert.True(blocked.TryReload());
        Assert.False(blocked.SettingsReadFailed);
        Assert.False(blocked.OfflineMode);
        Assert.Equal(saved, Assert.Single(blocked.Profiles));

        File.WriteAllText(original.FilePath, "{broken");
        var corrupt = new AiServices(_directory);
        Assert.True(corrupt.SettingsReadFailed);
        Assert.False(corrupt.TryReload());
        Assert.Empty(Directory.GetFiles(_directory, "AiServices.json.corrupt.*.bak"));
        Assert.True(corrupt.BackupAndReset());
        Assert.False(corrupt.SettingsReadFailed);
        Assert.Equal("{broken", File.ReadAllText(Assert.Single(Directory.GetFiles(_directory, "AiServices.json.corrupt.*.bak"))));
        corrupt.SetOfflineMode(true);
        Assert.True(corrupt.OfflineMode);
    }

    [Fact]
    public void ReloadingOfflineOrUnreadableSettingsCancelsExistingOnlineRequests()
    {
        var services = new AiServices(_directory);
        using var first = services.LinkOnlineRequest(default);
        new AiServices(_directory).SetOfflineMode(true);
        Assert.True(services.TryReload());
        Assert.True(first.IsCancellationRequested);
        services.SetOfflineMode(false);
        using var second = services.LinkOnlineRequest(default);
        File.WriteAllText(services.FilePath, "{broken");
        Assert.False(services.TryReload());
        Assert.True(services.OfflineMode);
        Assert.True(second.IsCancellationRequested);
    }

    [Fact]
    public async Task OfflineSwitchCancelsPendingRequestsAndBlocksPreviouslyAcquiredConnections()
    {
        var services = new AiServices(_directory);
        services.Save(AiProfile.Preset(AiProvider.DeepSeek), "synthetic-key");
        using var handler = new PendingHandler();
        using var http = new HttpClient(handler);
        var client = new AiClient(services, http);
        var connection = client.ConnectForTranslation(false);
        var pending = connection.TranslateAsync("", "pending", null, 0, default);
        await handler.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        services.SetOfflineMode(true);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => connection.TranslateAsync("", "retry", null, 0, default));
        Assert.Equal(1, handler.Count);
        services.SetOfflineMode(false);
        using var next = services.LinkOnlineRequest(default);
        Assert.False(next.IsCancellationRequested);
    }

    private sealed class PendingHandler : HttpMessageHandler
    {
        internal readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int Count;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Count);
            Started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task OneEncryptedConnectionDrivesDistinctTextImageAndSearchRequests()
    {
        const string key = "synthetic-shared-key";
        var services = new AiServices(_directory);
        var profile = services.Save(AiProfile.Preset(AiProvider.DeepSeek) with
        {
            TextModel = "text-fixture",
            ImageModel = "image-fixture",
            SearchModel = "search-fixture"
        }, key);
        Assert.DoesNotContain(key, File.ReadAllText(services.FilePath));
        services = new AiServices(_directory);
        Assert.Equal(profile.Id, services.Current(AiUse.Search)?.Id);

        using var http = new HttpClient(new Handler((request, body) =>
        {
            Assert.Equal(key, request.Headers.Authorization?.Parameter);
            var model = body.GetProperty("model").GetString();
            if (model == "search-fixture")
            {
                Assert.Equal("/responses", request.RequestUri?.AbsolutePath);
                Assert.Equal("synthetic question", body.GetProperty("input").GetString());
                Assert.Equal("deepseek_web_search", body.GetProperty("tools")[0].GetProperty("type").GetString());
                Assert.DoesNotContain("image_url", body.GetRawText());
                return Stream("""
                    data: {"type":"response.output_text.delta","delta":"测试"}

                    data: {"type":"response.completed","response":{"status":"completed","output":[
                      {"type":"web_search_call","action":{"type":"search","sources":[{"title":"搜索结果","url":"https://example.com/result"}]}},
                      {"type":"message","content":[{"type":"output_text","text":"测试答案","annotations":[
                        {"type":"url_citation","url":"https://example.org/article","title":"文章"},
                        {"type":"url_citation","url":"file:///local/private.txt","title":"无效来源"},
                        {"type":"url_citation","url":"https://example.org/article","title":"重复引用"}]}]}]}}

                    """.ReplaceLineEndings("\n").Replace("\n  ", " ").Replace("\n    ", " "));
            }
            Assert.Equal("/chat/completions", request.RequestUri?.AbsolutePath);
            Assert.DoesNotContain("tools", body.GetRawText());
            if (model == "image-fixture") Assert.Contains("image_url", body.GetRawText());
            else
            {
                Assert.Equal("text-fixture", model);
                Assert.DoesNotContain("image_url", body.GetRawText());
            }
            return Reply("测试译文");
        }));
        var client = new AiClient(services, http);
        Assert.Equal("测试译文", await client.ConnectForTranslation(false).TranslateAsync("Return JSON.", "Text", null, 0.3, default));
        Assert.Equal("测试译文", await client.ConnectForTranslation(true).TranslateAsync("Return JSON.", "Text", "data:image/png;base64,AA==", 0.3, default));
        var answer = await client.SearchAsync("synthetic question", null, default);
        Assert.Equal("测试答案", answer.Text);
        Assert.Equal(new AiSource("文章", "https://example.org/article"), Assert.Single(answer.Sources));
    }

    [Fact]
    public void ExplicitBindingAndRemovalNeverRouteToADifferentConnection()
    {
        var services = new AiServices(_directory);
        var first = services.Save(AiProfile.Preset(AiProvider.DeepSeek), "synthetic-first");
        var second = services.Save(AiProfile.Preset(AiProvider.DashScope), "synthetic-second");
        Assert.Null(services.Current(AiUse.Search));
        services.Select(AiUse.Search, second.Id);
        Assert.Equal(second.Id, services.Current(AiUse.Search)?.Id);
        services.Remove(second.Id);
        Assert.Null(services.Current(AiUse.Search));
        Assert.Equal(second.Id, new AiServices(_directory).Selection(AiUse.Search));
        services.Select(AiUse.Search, null);
        Assert.Equal(first.Id, services.Current(AiUse.Search)?.Id);
        services.Select(AiUse.Search, Guid.Empty);
        Assert.Null(services.Current(AiUse.Search));
    }

    [Fact]
    public async Task ConnectionTestUsesDraftAndDoesNotSaveIt()
    {
        var services = new AiServices(_directory);
        var saved = services.Save(AiProfile.Preset(AiProvider.DeepSeek), "synthetic-saved");
        var draft = saved with { Address = "https://example.invalid/v1", TextModel = "draft-model" };
        using var http = new HttpClient(new Handler((request, body) =>
        {
            Assert.Equal("example.invalid", request.RequestUri?.Host);
            Assert.Equal("synthetic-draft", request.Headers.Authorization?.Parameter);
            Assert.Equal("draft-model", body.GetProperty("model").GetString());
            Assert.True(body.GetProperty("max_tokens").GetInt32() >= 512);
            return Reply("OK");
        }));
        var client = new AiClient(services, http);
        await Assert.ThrowsAsync<ArgumentException>(() => client.TestAsync(draft, "", default));
        Assert.Equal("draft-model", await client.TestAsync(draft, "synthetic-draft", default));
        Assert.Equal(saved, Assert.Single(new AiServices(_directory).Profiles));
    }

    [Fact]
    public async Task DashScopeKeepsTheOriginalSearchProtocolAndCopyItems()
    {
        var services = new AiServices(_directory);
        services.Save(AiProfile.Preset(AiProvider.DashScope), "synthetic-dash");
        using var http = new HttpClient(new Handler((request, body) =>
        {
            Assert.Equal("/api/v1/services/aigc/multimodal-generation/generation", request.RequestUri?.AbsolutePath);
            Assert.Contains("enable", request.Headers.GetValues("X-DashScope-SSE"));
            Assert.True(body.GetProperty("parameters").GetProperty("enable_search").GetBoolean());
            Assert.True(body.GetProperty("parameters").GetProperty("search_options").GetProperty("enable_source").GetBoolean());
            var content = """{"answer":"首都是示例城。","copy_items":[{"label":"首都","text":"示例城"}]}""";
            var frame = new
            {
                output = new
                {
                    choices = new[] { new { finish_reason = "stop", message = new { content = new[] { new { text = content } } } } },
                    search_info = new { search_results = new[] { new { title = "市政府", url = "https://example.org/city" } } }
                }
            };
            return Stream("data: " + JsonSerializer.Serialize(frame) + "\n\n");
        }));
        var answer = await new AiClient(services, http).SearchAsync("示例地区首都", null, default);
        Assert.Equal("首都是示例城。", answer.Text);
        Assert.Equal(new AiCopyItem("首都", "示例城"), Assert.Single(answer.CopyItems));
        Assert.Equal("市政府", Assert.Single(answer.Sources).Title);
    }

    [Fact]
    public async Task IncompleteAnswerIsRejected()
    {
        var services = new AiServices(_directory);
        services.Save(AiProfile.Preset(AiProvider.DeepSeek), "synthetic-deepseek");
        using var http = new HttpClient(new Handler((_, _) =>
            Stream("data: {\"type\":\"response.output_text.delta\",\"delta\":\"partial\"}\n\ndata: {\"type\":\"response.incomplete\"}\n\n")));
        await Assert.ThrowsAsync<InvalidDataException>(() => new AiClient(services, http).SearchAsync("Question", null, default));
    }

    [Fact]
    public void QuickSearchKeepsAnExactLocalMatchAheadOfAi()
    {
        var result = new SearchResult { Name = "终端", Kind = ResultKind.App };
        Assert.Equal(-1, QuickSearchRouting.Placement("终端", [result]));
        Assert.Equal(0, QuickSearchRouting.Placement("终端怎么设置？", [result]));
        Assert.Equal(-1, QuickSearchRouting.Placement(@"C:\Example", [result]));
    }

    [Fact]
    public async Task OfflineModePausesAllSlotsAndDynamicSlotPlusCompatibleSearchWork()
    {
        var services = new AiServices(_directory);
        var customSlot = new AiSlot("custom.summary", "文本摘要", AiCapability.FastText);
        services.RegisterSlot(customSlot);
        Assert.Contains(customSlot, services.RegisteredSlots);

        var compat = services.Save(new AiProfile(
            Guid.Empty,
            "OpenRouter",
            AiProvider.Compatible,
            "https://openrouter.example.invalid/v1",
            "gpt-fast",
            "",
            "perplexity-sonar"), "synthetic-compat-key");

        Assert.Equal(compat.Id, services.CurrentForSlot(customSlot)?.Id);
        Assert.Equal(compat.Id, services.Current(AiUse.Search)?.Id);

        services.SetOfflineMode(true);
        Assert.Null(services.CurrentForSlot(customSlot));
        Assert.Null(services.Current(AiUse.Search));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AiClient(services).SearchAsync("offline?", null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AiClient(services).TestAsync(compat, "synthetic-compat-key", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new AiClient(services).TestCapabilitiesAsync(compat, "synthetic-compat-key", default));

        services.SetOfflineMode(false);
        Assert.Equal(compat.Id, services.Current(AiUse.Search)?.Id);

        using var http = new HttpClient(new Handler((request, body) =>
        {
            Assert.Equal("/v1/chat/completions", request.RequestUri?.AbsolutePath);
            // Compatible endpoints (Perplexity/Claude/Ollama proxies) must not receive forced response_format: json_object
            Assert.False(body.TryGetProperty("response_format", out _));
            return Stream("""
                data: {"choices":[{"delta":{"content":"运行命令：\n```powershell\ndotnet test\n```"},"finish_reason":null}]}

                data: {"choices":[{"delta":{},"finish_reason":"stop"}]}

                data: [DONE]

                """.ReplaceLineEndings("\n"));
        }));
        var answer = await new AiClient(services, http).SearchAsync("如何运行测试", null, default);
        Assert.Contains("dotnet test", answer.Text);
        Assert.Contains(answer.CopyItems, c => c.Text == "dotnet test");
    }

    [Fact]
    public async Task CompatibleNumericAnswerAndStringCitationsWorkLikePlainText()
    {
        var services = new AiServices(_directory);
        services.Save(new AiProfile(Guid.Empty, "Local", AiProvider.Compatible, "https://example.invalid/v1",
            "", "", "test"), "synthetic");
        var urls = Enumerable.Range(0, 75).Select(i => $"https://source.invalid/{i}").ToList();
        urls.Insert(0, "https://source.invalid/" + new string('a', 4096));
        var frame = new { choices = new[] { new { delta = new { content = "42" }, finish_reason = "stop" } }, citations = urls };
        using var http = new HttpClient(new Handler((_, _) => Stream($"data: {JsonSerializer.Serialize(frame)}\n\ndata: [DONE]\n\n")));
        var answer = await new AiClient(services, http).SearchAsync("6 x 7?", null, default);
        Assert.Equal("42", answer.Text);
        Assert.Equal(50, answer.Sources.Count);
        Assert.Equal("https://source.invalid/0", answer.Sources[0].Url);
    }

    [Fact]
    public void OversizedAnswerCannotReplacePreviousSearchHistoryWithAnEmptyList()
    {
        var history = new AiSearchHistory(_directory);
        history.Add("previous", new AiAnswer("answer", [], []));
        var file = Path.Combine(_directory, "ai-history.json");
        var before = File.ReadAllBytes(file);
        var tooLarge = new AiAnswer(new string('问', 400000), [], []);
        Assert.Throws<InvalidDataException>(() => history.Add("too big", tooLarge));
        Assert.Equal(before, File.ReadAllBytes(file));
        Assert.Equal("previous", Assert.Single(history.Read()).Question);
    }

    [Theory]
    [InlineData("[null]")]
    [InlineData("""[{"Question":"old","Answer":null}]""")]
    [InlineData("""[{"Question":"old","Answer":{"Text":"ok","CopyItems":[null],"Sources":[]}}]""")]
    public void IncompleteLegacyHistoryIsNotRenderedOrOverwritten(string malformed)
    {
        Directory.CreateDirectory(_directory);
        string file = Path.Combine(_directory, "ai-history.json");
        File.WriteAllText(file, malformed);
        var history = new AiSearchHistory(_directory);
        Assert.Throws<InvalidDataException>(() => history.Read());
        Assert.Throws<InvalidDataException>(() => history.Add("new", new AiAnswer("answer", [], [])));
        Assert.Equal(malformed, File.ReadAllText(file));
    }

    [Fact]
    public void SearchHistoryEncryptsWithDpapiMigratesLegacyAndPreservesUnreadableFiles()
    {
        const string secretQuestion = "私密项目代号 Phoenix-42 的部署口令是什么？";
        const string secretAnswer = "synthetic-history-answer-body";
        var history = new AiSearchHistory(_directory);
        string filePath = Path.Combine(_directory, "ai-history.json");

        // 1. Fresh write encrypts with DPAPI (no plaintext question or answer on disk)
        history.Add(secretQuestion, new AiAnswer(secretAnswer, [], []));
        string onDisk = File.ReadAllText(filePath);
        Assert.DoesNotContain(secretQuestion, onDisk);
        Assert.DoesNotContain(secretAnswer, onDisk);
        Assert.Contains("\"Version\": 1", onDisk);

        // 2. Round-trip read decrypts faithfully
        var restored = Assert.Single(history.Read());
        Assert.Equal(secretQuestion, restored.Question);
        Assert.Equal(secretAnswer, restored.Answer.Text);

        // 3. Legacy plaintext array migrates transparently on next Add
        var legacy = new List<AiHistoryEntry> { new("legacy-question", new AiAnswer("legacy-answer", [], []), DateTimeOffset.UtcNow) };
        File.WriteAllText(filePath, JsonSerializer.Serialize(legacy));
        var legacyRead = Assert.Single(history.Read());
        Assert.Equal("legacy-question", legacyRead.Question);

        history.Add("new-question", new AiAnswer("new-answer", [], []));
        string migratedDisk = File.ReadAllText(filePath);
        Assert.DoesNotContain("legacy-question", migratedDisk);
        Assert.DoesNotContain("new-question", migratedDisk);
        Assert.Equal(2, history.Read().Count);

        // 4. Corrupt or undecryptable file throws without ever being overwritten by Add
        const string corruptJson = "{not-valid-json";
        File.WriteAllText(filePath, corruptJson);
        Assert.Throws<InvalidDataException>(() => history.Read());
        Assert.Throws<InvalidDataException>(() => history.Add("should-not-overwrite", new AiAnswer("x", [], [])));
        Assert.Equal(corruptJson, File.ReadAllText(filePath));

        string badCipher = """{"Version":1,"Payload":"bm90LWEtdmFsaWQtZHBhcGktYmxvYg=="}""";
        File.WriteAllText(filePath, badCipher);
        Assert.Throws<IOException>(() => history.Read());
        Assert.Throws<IOException>(() => history.Add("should-not-overwrite", new AiAnswer("x", [], [])));
        Assert.Equal(badCipher, File.ReadAllText(filePath));
    }

    private static HttpResponseMessage Stream(string sse) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(sse, Encoding.UTF8, "text/event-stream")
    };
    private static HttpResponseMessage Reply(string text) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = text } } } }),
            Encoding.UTF8, "application/json")
    };
    private sealed class Handler(Func<HttpRequestMessage, JsonElement, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            return respond(request, body.RootElement);
        }
    }
}
