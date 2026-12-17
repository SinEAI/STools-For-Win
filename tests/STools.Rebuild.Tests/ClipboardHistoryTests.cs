using System.Buffers.Binary;
using STools.Application;
using STools.Contracts;
using STools.Features.ClipboardHistory;
using STools.Platform.Windows;
using Xunit;

namespace STools.Rebuild.Tests;

public sealed class ClipboardHistoryTests : IDisposable
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindow(nint hwnd);

    [Fact]
    public void PreviewCollapsesWhitespaceWithoutSplittingEmojiAndSearchUsesTheWholeText()
    {
        var (controller, history) = OpenHistory();
        using (controller)
        {
            string prefix = new('文', 119);
            var entry = history.AddOrUpdateSnippet(prefix + "🌴" + new string('a', 64000) + "Needle");
            Assert.Equal(prefix + "…", entry.Preview);
            Assert.Equal("one two 三", (entry with { Text = "  \tone\r\n   two\u3000三\n" }).Preview);
            Assert.Equal(prefix + "a", (entry with { Text = prefix + "a   " }).Preview);
            Assert.Equal(prefix + "a…", (entry with { Text = prefix + "a b" }).Preview);
            Assert.Equal(entry.Id, Assert.Single(history.Query("needle")).Id);
            Assert.Empty(history.Query("…"));
        }
    }

    [Fact]
    public void ListenerRegistrationFailureReleasesWindowAndHistoryShortcut()
    {
        nint handle = 0;
        var keys = new LifecycleTests.FakeHotkeys();
        using var controller = new ToolController(new LifecycleTests.FakeDispatch(), keys, _root);
        var clip = new ClipboardHistoryService
        {
            CreateListener = changed => new WindowsClipboard.Listener(changed, hwnd => { handle = hwnd; return false; })
        };
        controller.Register(clip);
        Assert.False(controller.SetEnabled(clip.Key, true));
        Assert.False(clip.IsEnabled);
        Assert.Contains("剪贴板监听", controller.Get(clip.Key).Error);
        Assert.Contains(clip.Key, keys.Released);
        Assert.NotEqual(0, handle);
        Assert.False(IsWindow(handle));
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "STools.ClipboardTests", Guid.NewGuid().ToString("N"));

    private static byte[] MakeSyntheticPng(int width, int height, byte salt = 1)
    {
        // Minimal valid PNG signature + IHDR chunk header so ReadPngDimensions & SHA-256 hashing behave identically to real PNGs
        var bytes = new byte[64];
        bytes[0] = 0x89; bytes[1] = 0x50; bytes[2] = 0x4E; bytes[3] = 0x47;
        bytes[4] = 0x0D; bytes[5] = 0x0A; bytes[6] = 0x1A; bytes[7] = 0x0A;
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(8, 4), 13);
        bytes[12] = (byte)'I'; bytes[13] = (byte)'H'; bytes[14] = (byte)'D'; bytes[15] = (byte)'R';
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(16, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(20, 4), height);
        bytes[24] = 8; // bit depth
        bytes[25] = 6; // RGBA
        bytes[32] = salt;
        return bytes;
    }

    [Fact]
    public void EditingADuplicateCannotSilentlyRemoveAnotherPinnedPhrase()
    {
        var (owner, history) = OpenHistory();
        using (owner)
        {
            var pinned = history.AddOrUpdateSnippet("one\r\ntwo", "original", pinned: true);
            var other = history.AddOrUpdateSnippet("other");
            Assert.Throws<InvalidOperationException>(() => history.EditEntry(other.Id, "one\ntwo", "edit"));
            Assert.Equal(pinned, Assert.Single(history.Query(pinnedOnly: true)));
            Assert.Contains(other, history.Query());
            var relabeled = history.EditEntry(pinned.Id, pinned.Text, "new");
            Assert.Equal("new", relabeled.Label);
        }
    }

    [Fact]
    public void EvictedImagesDoNotAlsoConsumeTextSlots()
    {
        var (owner, history) = OpenHistory();
        using (owner)
        {
            int limit = ClipboardHistoryService.MaxUnpinnedImages;
            history.Settings.MaxEntries = limit + 1;
            var oldest = history.AddOrUpdateSnippet("keep");
            for (int i = 0; i <= limit; ++i)
                history.AddImage(MakeSyntheticPng(2, 3, (byte)i));
            Assert.Equal(limit, history.GetStats().UnpinnedImageCount);
            Assert.Contains(oldest, history.Query());
        }
    }

    [Fact]
    public void ClearReportsLockedManifestAndOnlyRetiresImagesAfterRetry()
    {
        var (owner, history) = OpenHistory();
        using (owner)
        {
            var image = history.AddImage(MakeSyntheticPng(3, 4));
            Assert.True(history.FlushPersistence());
            var directory = Path.Combine(_root, "Clipboard");
            var file = Path.Combine(directory, "Images", image.ImageFileName);
            using (File.OpenRead(Path.Combine(directory, "clipboard-entries.json")))
            {
                Assert.False(history.ClearUnpinned());
                Assert.True(File.Exists(file));
            }
            Assert.True(history.ClearUnpinned());
            Assert.False(File.Exists(file));
        }
    }

    [Fact]
    public void ClearReportsLockedImageEvenWhenTheManifestWasSavedAndCanRetry()
    {
        var (owner, history) = OpenHistory();
        using (owner)
        {
            var image = history.AddImage(MakeSyntheticPng(3, 4));
            var kept = history.AddImage(MakeSyntheticPng(2, 5), pinned: true);
            Assert.True(history.FlushPersistence());
            string file = Path.Combine(_root, "Clipboard", "Images", image.ImageFileName);
            using (File.OpenRead(file))
            {
                Assert.False(history.ClearUnpinned());
                Assert.True(File.Exists(file));
                Assert.Equal(kept.Id, Assert.Single(history.Query()).Id);
            }
            Assert.True(history.FlushPersistence());
            Assert.False(File.Exists(file));
            Assert.NotNull(history.ReadImageBytes(kept));
        }
    }

    [Fact]
    public void SnippetsPersistEncryptedAndPinnedItemsSurviveEviction()
    {
        const string secretSnippet = "sk-proj-synthetic-clipboard-secret-token";
        using (var controller = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root))
        {
            var clip = new ClipboardHistoryService();
            controller.Register(clip);
            clip.Settings.MaxEntries = 20;
            clip.SaveSettings();

            var pinned = clip.AddOrUpdateSnippet(secretSnippet, label: "测试令牌", pinned: true, source: "Code");
            Assert.True(pinned.Pinned);

            for (int i = 1; i <= 25; i++)
                clip.AddOrUpdateSnippet($"普通复制内容 #{i}", source: "Browser");

            var all = clip.Query();
            // 1 pinned + 20 newest unpinned = 21 total
            Assert.Equal(21, all.Count);
            Assert.Equal(pinned.Id, all[0].Id);
            Assert.DoesNotContain(all, x => x.Text == "普通复制内容 #1");
            Assert.Contains(all, x => x.Text == "普通复制内容 #25");
        }

        // Verify disk file never contains plaintext snippet
        var historyFile = Path.Combine(_root, "Clipboard", "clipboard-entries.json");
        Assert.True(File.Exists(historyFile));
        Assert.DoesNotContain(secretSnippet, File.ReadAllText(historyFile));

        // Reopen and verify DPAPI decryption & pin order
        using var reopenedController = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root);
        var reopened = new ClipboardHistoryService();
        reopenedController.Register(reopened);
        var pinnedResults = reopened.Query(pinnedOnly: true);
        var restored = Assert.Single(pinnedResults);
        Assert.Equal(secretSnippet, restored.Text);
        Assert.Equal("测试令牌", restored.Label);
    }

    [Fact]
    public void ImagesPersistEncryptedWithDimensionsAndCleanDiskOnRemovalAndClear()
    {
        var png1 = MakeSyntheticPng(1920, 1080, salt: 11);
        var png2 = MakeSyntheticPng(800, 600, salt: 22);
        string img1File;
        string img2File;

        using (var controller = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root))
        {
            var clip = new ClipboardHistoryService();
            controller.Register(clip);

            var pinnedImg = clip.AddImage(png1, label: "架构草图", pinned: true, source: "SnippingTool");
            var tempImg = clip.AddImage(png2, source: "WeChat");

            Assert.Equal(ClipboardEntryKind.Image, pinnedImg.Kind);
            Assert.Equal(1920, pinnedImg.ImageWidth);
            Assert.Equal(1080, pinnedImg.ImageHeight);
            Assert.Equal("图片 · 1920 × 1080", pinnedImg.Preview);

            var onlyImages = clip.Query("", ClipboardFilterKind.Images);
            Assert.Equal(2, onlyImages.Count);
            Assert.Equal(png1, clip.ReadImageBytes(pinnedImg));

            // Disk image file must be DPAPI encrypted (must not start with raw PNG magic header)
            img1File = Path.Combine(_root, "Clipboard", "Images", pinnedImg.ImageFileName);
            img2File = Path.Combine(_root, "Clipboard", "Images", tempImg.ImageFileName);
            Assert.True(File.Exists(img1File));
            Assert.True(File.Exists(img2File));
            var diskBytes = File.ReadAllBytes(img1File);
            Assert.False(diskBytes.Length >= 4 && diskBytes[0] == 0x89 && diskBytes[1] == 0x50 && diskBytes[2] == 0x4E && diskBytes[3] == 0x47);
        }

        // Reopen: both images survive & decrypt cleanly
        using (var controller2 = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root))
        {
            var clip2 = new ClipboardHistoryService();
            controller2.Register(clip2);
            var imgs = clip2.Query("", ClipboardFilterKind.Images);
            Assert.Equal(2, imgs.Count);
            Assert.Equal(png1, clip2.ReadImageBytes(imgs.Single(x => x.Pinned)));

            // ClearUnpinned removes unpinned image file from disk while keeping pinned image intact
            clip2.ClearUnpinned();
            Assert.True(File.Exists(img1File));
            Assert.False(File.Exists(img2File));
            Assert.Single(clip2.Query("", ClipboardFilterKind.Images));
        }
    }

    [Fact]
    public void FilesEntriesEditEntryAndPauseToggleWorkReliably()
    {
        using (var controller = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root))
        {
            var clip = new ClipboardHistoryService();
            controller.Register(clip);

            var filesEntry = clip.AddFiles([@"C:\Docs\report.pdf", @"C:\Docs\slides.pptx"], source: "explorer");
            Assert.Equal(ClipboardEntryKind.Files, filesEntry.Kind);
            Assert.Equal("report.pdf 等 2 项", filesEntry.Preview);
            Assert.Single(clip.Query("slides.pptx"));

            // EditEntry updates both body & label in place without duplicating entries
            var original = clip.AddOrUpdateSnippet("旧税号 91310000", label: "税号", pinned: true);
            var edited = clip.EditEntry(original.Id, "新税号 913100009999", "公司发票税号", pinned: true);
            Assert.Equal("新税号 913100009999", edited.Text);
            Assert.Equal("公司发票税号", edited.Label);
            Assert.DoesNotContain(clip.Query(), x => x.Text == "旧税号 91310000");
            Assert.Single(clip.Query("913100009999"));

            // Pause toggle raises Changed and tracks state cleanly
            int changes = 0;
            clip.Changed += () => changes++;
            clip.SetPaused(true);
            Assert.True(clip.IsPaused);
            Assert.Equal(1, changes);
            clip.SetPaused(false);
            Assert.False(clip.IsPaused);
            Assert.Equal(2, changes);
        }

        // Verify Files + Edited snippet persist across restart
        using var reopenedController = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root);
        var reopened = new ClipboardHistoryService();
        reopenedController.Register(reopened);
        Assert.Single(reopened.Query("report.pdf"));
        var restored = Assert.Single(reopened.Query(pinnedOnly: true));
        Assert.Equal("新税号 913100009999", restored.Text);
        Assert.Equal("公司发票税号", restored.Label);
    }

    [Fact]
    public void StripCopyTailsCleansZhihuCsdnJuejinAndJianshuWithoutTouchingNormalText()
    {
        var zhihu = """
            第一性原理要求我们回到事物最基本的条件。

            作者：示例答主
            链接：https://www.zhihu.com/question/12345/answer/67890
            来源：知乎
            著作权归作者所有。商业转载请联系作者获得授权，非商业转载请注明出处。
            """;
        Assert.Equal("第一性原理要求我们回到事物最基本的条件。", ClipboardHistoryService.StripCopyTails(zhihu));

        var csdn = """
            dotnet build -c Release
            ————————————————
            版权声明：本文为CSDN博主「示例作者」的原创文章，遵循CC 4.0 BY-SA版权协议，转载请附上原文出处链接及本声明。
            原文链接：https://blog.csdn.net/example/article/details/123456
            """;
        Assert.Equal("dotnet build -c Release", ClipboardHistoryService.StripCopyTails(csdn));

        var juejin = """
            双栏预览设计要点

            作者：前端小王
            链接：https://juejin.cn/post/700000000000
            来源：稀土掘金
            著作权归作者所有。商业转载请联系作者获得授权，非商业转载请注明出处。
            """;
        Assert.Equal("双栏预览设计要点", ClipboardHistoryService.StripCopyTails(juejin));

        // Body text mentioning "作者：" in the middle must never be stripped
        var normalDoc = "作者：张三\n链接：https://example.com\n正文继续说明内容。";
        Assert.Equal(normalDoc, ClipboardHistoryService.StripCopyTails(normalDoc));

        var code = "if (x > 0)\n{\n    return x;\n}";
        Assert.Equal(code, ClipboardHistoryService.StripCopyTails(code));
    }

    [Fact]
    public void LockedExclusionsBlockHistoryAndSyncWithoutLosingCustomPolicy()
    {
        var (initial, history) = OpenHistory();
        using (initial)
        {
            history.Settings.ExcludedProcesses = ["PrivateApp"];
            history.SaveSettings();
        }
        var path = Path.Combine(_root, "ClipboardHistory.json");
        var before = File.ReadAllBytes(path);
        (ToolController Controller, ClipboardHistoryService History) locked;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            locked = OpenHistory();
        using (locked.Controller)
        {
            Assert.True(locked.History.IsProcessExcluded("PrivateApp"));
            Assert.True(locked.History.IsProcessExcluded(""));
            Assert.Throws<IOException>(locked.History.Enable);
            Assert.Throws<IOException>(locked.History.SaveSettings);
        }
        Assert.Equal(before, File.ReadAllBytes(path));
        var (recovered, restored) = OpenHistory();
        using (recovered)
        {
            Assert.True(restored.IsProcessExcluded("PrivateApp.exe"));
            Assert.False(restored.IsProcessExcluded("notepad"));
            using var held = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            restored.Settings.ExcludedProcesses = ["AnotherApp"];
            restored.Settings.MaxEntries = 20;
            restored.Settings.AutoPasteOnSelect = false;
            restored.Settings.StripWebCopyTails = false;
            Assert.Throws<IOException>(restored.SaveSettings);
            Assert.Equal(200, restored.Settings.MaxEntries);
            Assert.True(restored.Settings.AutoPasteOnSelect);
            Assert.True(restored.Settings.StripWebCopyTails);
            Assert.True(restored.IsProcessExcluded("PrivateApp"));
            Assert.True(restored.IsProcessExcluded("AnotherApp"));
        }
    }

    [Fact]
    public void ClipboardSettingsCanReloadAfterUnlockAndBackupResetWhenCorrupt()
    {
        var (initial, history) = OpenHistory();
        using (initial)
        {
            history.Settings.ExcludedProcesses = ["PrivateApp"];
            history.SaveSettings();
        }
        var path = Path.Combine(_root, "ClipboardHistory.json");
        (ToolController Controller, ClipboardHistoryService History) blocked;
        using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            blocked = OpenHistory();
        using (blocked.Controller)
        {
            Assert.True(blocked.History.SettingsReadFailed);
            Assert.True(blocked.History.TryReloadSettings());
            Assert.False(blocked.History.SettingsReadFailed);
            Assert.True(blocked.History.IsProcessExcluded("PrivateApp"));
            Assert.False(blocked.History.IsProcessExcluded("notepad"));
        }

        File.WriteAllText(path, "{broken");
        var (corruptController, corruptHistory) = OpenHistory();
        using (corruptController)
        {
            Assert.True(corruptHistory.SettingsReadFailed);
            Assert.False(corruptHistory.TryReloadSettings());
            Assert.Empty(Directory.GetFiles(_root, "ClipboardHistory.json.corrupt.*.bak"));
            Assert.True(corruptHistory.BackupAndResetSettings());
            Assert.False(corruptHistory.SettingsReadFailed);
            corruptHistory.SaveSettings();
            Assert.Equal("{broken", File.ReadAllText(Assert.Single(Directory.GetFiles(_root, "ClipboardHistory.json.corrupt.*.bak"))));
        }
    }

    [Fact]
    public void StripWebCopyTailsSettingAndExcludedProcessListAreRespected()
    {
        var rawWithTail = "核心正文\n\n作者：示例\n链接：https://www.zhihu.com/question/1/answer/2\n来源：知乎\n著作权归作者所有。";
        using var controller = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root);
        var clip = new ClipboardHistoryService();
        controller.Register(clip);
        clip.Settings.StripWebCopyTails = false;
        clip.SaveSettings();

        var entry = clip.AddOrUpdateSnippet(rawWithTail);
        Assert.Equal(rawWithTail, entry.Text);

        Assert.True(clip.IsProcessExcluded("1Password"));
        Assert.True(clip.IsProcessExcluded("1password.exe"));
        Assert.True(clip.IsProcessExcluded("KeePassXC"));
        Assert.False(clip.IsProcessExcluded("notepad"));

        clip.FlushPersistence();
        var historyFile = Path.Combine(_root, "Clipboard", "clipboard-entries.json");
        Assert.True(File.Exists(historyFile));
        Assert.DoesNotContain("核心正文", File.ReadAllText(historyFile));
    }

    [Fact]
    public void ShortcutRecorderFormatsAndDetectsCrossToolConflictsEvenWhenDisabled()
    {
        Assert.True(HotkeyChord.TryFormat(HotkeyChord.ModAlt, 0x56 /* V */, out var formatted));
        Assert.Equal("Alt+V", formatted);

        // Modifier-only press does not prematurely commit
        Assert.False(HotkeyChord.TryFormat(HotkeyChord.ModCtrl | HotkeyChord.ModAlt, 0x11 /* VK_CONTROL */, out _));

        var allConfigured = new[]
        {
            ("search.open", "打开搜索", "Alt+Space"),
            ("clipboard.open", "剪贴板历史", "Alt+V"),
            ("translation.capture-region", "框选翻译", "Alt+W")
        };

        var ex = Assert.Throws<InvalidOperationException>(() =>
            HotkeyRegistry.ValidateAcrossAll("translation.capture-region", "alt+v", allConfigured));
        Assert.Contains("剪贴板历史", ex.Message);

        // Saving same shortcut on its own action is valid
        var same = HotkeyRegistry.ValidateAcrossAll("clipboard.open", "Alt+V", allConfigured);
        Assert.Equal("Alt+V", same.ToString());
    }

    [Fact]
    public void SearchServiceRespectsIsolatedContextDataDirectory()
    {
        using var controller = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root);
        var search = new STools.Features.Search.SearchService();
        controller.Register(search);
        Assert.Equal(Path.Combine(Path.GetFullPath(_root), "Search"), search.DataDirectory);
    }

    private (ToolController Controller, ClipboardHistoryService History) OpenHistory()
    {
        var controller = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root);
        var history = new ClipboardHistoryService();
        controller.Register(history);
        return (controller, history);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReadFailurePreservesPinnedImageAndRecoversInTheSameProcess(bool exclusive)
    {
        byte[] png = MakeSyntheticPng(16, 12);
        string catalog = Path.Combine(_root, "Clipboard", "clipboard-entries.json");
        var (owner, initial) = OpenHistory();
        ClipboardEntry image;
        using (owner) image = initial.AddImage(png, "fixture", pinned: true);
        byte[] healthy = File.ReadAllBytes(catalog);
        if (!exclusive) File.WriteAllText(catalog, "[");
        using var file = exclusive ? File.Open(catalog, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        var (reader, history) = OpenHistory();
        using (reader)
        {
            Assert.Throws<IOException>(() => history.AddOrUpdateSnippet("new entry"));
            Assert.False(history.ClearUnpinned());
            Assert.True(File.Exists(Path.Combine(_root, "Clipboard", "Images", image.ImageFileName)));
            file?.Dispose();
            if (!exclusive) File.WriteAllBytes(catalog, healthy);
            Assert.True(history.ClearUnpinned());
            var restored = Assert.Single(history.Query(pinnedOnly: true));
            Assert.Equal(png, history.ReadImageBytes(restored));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CopyingImageAgainRestoresLostCacheAndKeepsItsPin(bool missing)
    {
        var (owner, history) = OpenHistory();
        using (owner)
        {
            byte[] image = MakeSyntheticPng(7, 9);
            var first = history.AddImage(image, "label", pinned: true);
            var path = Path.Combine(_root, "Clipboard", "Images", first.ImageFileName);
            if (missing) File.Delete(path); else File.WriteAllBytes(path, [1, 2]);
            var copy = history.AddImage(image);
            Assert.Equal((first.Id, "label", true), (copy.Id, copy.Label, copy.Pinned));
            Assert.Equal(image, history.ReadImageBytes(copy));
        }
    }

    [Fact]
    public void LegacyManifestMigratesPinsAndPrivateMetadataWithRandomNames()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "Clipboard")).FullName;
        string images = Directory.CreateDirectory(Path.Combine(dir, "Images")).FullName;
        string catalog = Path.Combine(dir, "clipboard-entries.json");
        const string text = "synthetic clipboard payload", source = "FixtureSource", label = "FixtureLabel";
        var png = MakeSyntheticPng(12, 5);
        string textId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..24];
        string imageId = "img_" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png))[..20];
        File.WriteAllBytes(Path.Combine(images, imageId + ".cimg"), System.Security.Cryptography.ProtectedData.Protect(png,
            System.Text.Encoding.UTF8.GetBytes("STools.ClipboardHistory.Image.v1"), System.Security.Cryptography.DataProtectionScope.CurrentUser));
        var at = new DateTimeOffset(2020, 10, 2, 8, 0, 0, TimeSpan.Zero);
        var legacy = new object[] {
            new { Id = textId, ProtectedText = SecretVault.ProtectString(text, "STools.ClipboardHistory.v1"), Label = label, Source = source, Pinned = true, UpdatedAt = at },
            new { Id = imageId, Kind = "Image", ImageFileName = imageId + ".cimg", Label = label, Source = source, Pinned = true, UpdatedAt = at, ImageWidth = 12, ImageHeight = 5, ImageBytes = png.Length }
        };
        File.WriteAllText(catalog, System.Text.Json.JsonSerializer.Serialize(legacy));
        var (owner, history) = OpenHistory();
        using (owner)
        {
            var all = history.Query(pinnedOnly: true);
            Assert.Equal(2, all.Count);
            var snippet = Assert.Single(all, x => x.IsText);
            Assert.NotEqual(textId, snippet.Id);
            Assert.Equal((text, source, label, at), (snippet.Text, snippet.Source, snippet.Label, snippet.UpdatedAt));
            var image = Assert.Single(all, x => x.IsImage);
            Assert.Equal(png, history.ReadImageBytes(image));
            Assert.NotEqual(imageId + ".cimg", image.ImageFileName);
            Assert.False(File.Exists(Path.Combine(images, imageId + ".cimg")));
            Assert.Equal(snippet.Id, history.AddOrUpdateSnippet(text).Id);
        }
        string envelope = File.ReadAllText(catalog);
        foreach (string field in new[] { label, source, textId, imageId, text, "2020-10-02" })
            Assert.DoesNotContain(field, envelope);
        var (reopened, restored) = OpenHistory();
        using (reopened) Assert.Equal(2, restored.Query(pinnedOnly: true).Count);
    }

    [Fact]
    public void ImageQueryDoesNotMatchEveryPictureOnASingleLetter()
    {
        using var controller = new ToolController(new LifecycleTests.FakeDispatch(), new LifecycleTests.FakeHotkeys(), _root);
        var clip = new ClipboardHistoryService();
        controller.Register(clip);
        clip.AddImage(MakeSyntheticPng(32, 32, 7), source: "WeChat");
        clip.AddOrUpdateSnippet("note", source: "Code");
        Assert.DoesNotContain(clip.Query("p"), x => x.IsImage);
        Assert.DoesNotContain(clip.Query("g"), x => x.IsImage);
        Assert.Contains(clip.Query("png"), x => x.IsImage);
        Assert.Contains(clip.Query("图"), x => x.IsImage);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, true); } catch { }
    }
}

public sealed class ClipboardPasteTests
{
    [Fact]
    public void AutoPasteRequiresTheOriginalOwnerSequenceAndForeground()
    {
        // Do not read or mutate the user's clipboard or send real keystrokes.
        uint write = ClipboardHistoryService.OwnedSequence(7, 41, 7);
        Assert.True(WindowsClipboard.CanAutoPaste(11, 11, write, 41));
        Assert.False(WindowsClipboard.CanAutoPaste(11, 11, write, 42));
        Assert.False(WindowsClipboard.CanAutoPaste(11, 12, write, 41));
        Assert.False(WindowsClipboard.CanAutoPaste(0, 0, write, 41));
        Assert.False(WindowsClipboard.CanAutoPaste(11, 11, 0, 0));
        // Another writer can win the race between CloseClipboard and reading the sequence.
        uint replaced = ClipboardHistoryService.OwnedSequence(7, 42, 8);
        Assert.False(WindowsClipboard.CanAutoPaste(11, 11, replaced, 42));
        Assert.Equal(0u, ClipboardHistoryService.OwnedSequence(0, 42, 0));
    }

    [Fact]
    public void AutoPasteReportsDeniedOrPartialInput()
    {
        WindowsClipboard.CheckPasteInput(4, 4);
        Assert.Throws<InvalidOperationException>(() => WindowsClipboard.CheckPasteInput(4, 0));
        Assert.Throws<InvalidOperationException>(() => WindowsClipboard.CheckPasteInput(5, 3));
    }
}
