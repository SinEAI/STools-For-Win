using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;
using STools.Contracts;
using STools.Platform.Windows;

namespace STools.Features.ClipboardHistory;

public enum ClipboardEntryKind
{
    Text = 0,
    Image = 1,
    Files = 2
}

public enum ClipboardFilterKind
{
    All = 0,
    Images = 1,
    Pinned = 2
}

public sealed record ClipboardStats(
    int TotalCount,
    int PinnedCount,
    int UnpinnedCount,
    int UnpinnedImageCount,
    long UnpinnedImageBytes);

public sealed record ClipboardEntry(
    string Id,
    string Text,
    string Label,
    string Source,
    bool Pinned,
    DateTimeOffset UpdatedAt,
    ClipboardEntryKind Kind = ClipboardEntryKind.Text,
    string ImageFileName = "",
    int ImageWidth = 0,
    int ImageHeight = 0,
    long ImageBytes = 0,
    IReadOnlyList<string>? FilePaths = null)
{
    [JsonIgnore]
    public bool IsText => Kind == ClipboardEntryKind.Text;
    [JsonIgnore]
    public bool IsImage => Kind == ClipboardEntryKind.Image;
    [JsonIgnore]
    public bool IsFiles => Kind == ClipboardEntryKind.Files;

    [JsonIgnore]
    public string FormattedImageSize => ImageBytes >= 1024 * 1024
        ? $"{ImageBytes / 1048576.0:0.#} MB"
        : $"{Math.Max(1, ImageBytes / 1024)} KB";

    [JsonIgnore]
    public string Preview
    {
        get
        {
            if (Kind == ClipboardEntryKind.Image)
                return ImageWidth > 0 && ImageHeight > 0 ? $"图片 · {ImageWidth} × {ImageHeight}" : "图片";
            if (Kind == ClipboardEntryKind.Files)
            {
                if (FilePaths is not { Count: > 0 } files) return "文件";
                string first = Path.GetFileName(files[0].TrimEnd('\\', '/'));
                if (string.IsNullOrEmpty(first)) first = files[0];
                return files.Count == 1 ? first : $"{first} 等 {files.Count} 项";
            }
            // Collapse only the visible prefix. A clipboard entry can be an entire document.
            const int limit = 120;
            Span<char> preview = stackalloc char[limit + 1];
            int length = 0;
            bool space = false;
            foreach (char ch in Text)
            {
                if (char.IsWhiteSpace(ch)) { space = length > 0; continue; }
                if (space && length < limit) preview[length++] = ' ';
                space = false;
                if (length == limit)
                {
                    if (char.IsHighSurrogate(preview[length - 1])) length--;
                    preview[length++] = '…';
                    break;
                }
                preview[length++] = ch;
            }
            return new string(preview[..length]);
        }
    }
}

public sealed class ClipboardHistorySettings
{
    public string Hotkey { get; set; } = "Alt+V";
    public int MaxEntries { get; set; } = 200;
    public bool StripWebCopyTails { get; set; } = true;
    public bool AutoPasteOnSelect { get; set; } = true;
    public List<string> ExcludedProcesses { get; set; } = ["1Password", "Bitwarden", "KeePass", "KeePassXC"];
}

public sealed partial class ClipboardHistoryService : IToolService
{
    private const string VaultPurpose = "STools.ClipboardHistory.v1";
    private static readonly byte[] ImageVaultEntropy = Encoding.UTF8.GetBytes("STools.ClipboardHistory.Image.v1");
    private const int PersistDebounceMs = 250;
    internal const int MaxSingleImageBytes = 12 * 1024 * 1024;
    internal const int MaxUnpinnedImages = 30;
    internal const long MaxUnpinnedImageTotalBytes = 80L * 1024 * 1024;
    private const int MaxRecordedFilesPerCopy = 200;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".bmp", ".webp", ".gif"
    };

    private static readonly Regex ZhihuTailRegex = new(
        @"(\r?\n){1,3}作者：[^\r\n]{1,60}\r?\n链接：https?://[^\s]+\r?\n来源：知乎\r?\n著作权归作者所有[^\r\n]*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex MultiSiteTailRegex = new(
        @"(\r?\n){1,3}作者：[^\r\n]{1,60}\r?\n链接：https?://(juejin\.cn|www\.jianshu\.com|leetcode\.cn)/[^\s]+\r?\n来源：(稀土掘金|简书|力扣（LeetCode）)\r?\n著作权归作者所有[^\r\n]*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex CsdnTailRegex = new(
        @"(\r?\n){1,3}(—{6,}\r?\n)?版权声明：本文为(CSDN)?博主[^\r\n]{0,80}原创文章[^\r\n]*(\r?\n[^\r\n]{0,160}){0,3}\r?\n原文链接：https?://blog\.csdn\.net/[^\s]+\s*$",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private static readonly Regex GenericCopyrightTailRegex = new(
        @"(\r?\n){1,3}(著作权归作者所有。商业转载请联系作者获得授权，非商业转载请注明出处。|本文来自[^\r\n]{1,40}，转载请注明[^\r\n]*)$",
        RegexOptions.Compiled);

    private IToolContext _context = null!;
    private ModuleSettingsStore _historyStore = null!;
    private string _imagesDir = "";
    private readonly object _lock = new();
    private readonly object _persistIoLock = new();
    private readonly List<EntryRecord> _entries = [];
    private Timer? _persistTimer;
    private WindowsClipboard.Listener? _listener;
    internal Func<Action, WindowsClipboard.Listener> CreateListener { get; init; } = static changed => new(changed);
    private uint _lastSequence;
    private (string Hotkey, int MaxEntries, bool StripWebCopyTails, bool AutoPasteOnSelect) _savedOptions;
    private string[] _savedExclusions = [];
    public bool SettingsReadFailed { get; private set; }
    private const string SettingsError = "剪贴板排除规则读取失败，已暂停记录和向外同步。请恢复 ClipboardHistory.json 后重启。";
    private bool _suppressSelfWrite;
    private bool _dirty;
    private volatile bool _historyReady;
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<EntryRecord, SealedEntry> _sealedEntries = new();
    private readonly Dictionary<string, (long Size, DateTime Written)> _verifiedImages = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _retiredImages = new(StringComparer.OrdinalIgnoreCase);
    private const string HistoryPurpose = "STools.ClipboardHistory.Manifest.v2";

    public string Key => "ClipboardHistory";
    public string DisplayName => "剪贴板历史";
    public string Description => "记录复制的文本、图片与文件，支持固定常用内容与快速粘贴。";
    public string IconGlyph => "\uE77F";
    public ToolCategory Category => ToolCategory.Daily;
    public bool EnabledByDefault => true;
    public bool IsEnabled { get; private set; }
    public bool IsPaused { get; private set; }
    public ClipboardHistorySettings Settings { get; private set; } = new();

    public event Action? Changed;

    public void Initialize(IToolContext context)
    {
        _context = context;
        var status = context.Settings.Read(out var settings, SettingsJson.Default.ClipboardHistorySettings, copyCorruptFile: false);
        SettingsReadFailed = status == SettingsReadStatus.Failed || settings.ExcludedProcesses == null;
        Settings = SettingsReadFailed ? new ClipboardHistorySettings() : settings;
        RememberSettings();
        var clipDir = context.Paths.SubLocal("Clipboard");
        _imagesDir = Path.Combine(clipDir, "Images");
        Directory.CreateDirectory(_imagesDir);
        _historyStore = new ModuleSettingsStore("clipboard-entries", clipDir);
        _persistTimer = new Timer(_ => FlushPersistence(), null, Timeout.Infinite, Timeout.Infinite);
        LoadPersistedEntries();
    }

    public bool TryReloadSettings()
    {
        var status = _context.Settings.Read(out var settings, SettingsJson.Default.ClipboardHistorySettings, copyCorruptFile: false);
        if (status == SettingsReadStatus.Failed || settings.ExcludedProcesses == null) return false;
        Settings = settings;
        RememberSettings();
        SettingsReadFailed = false;
        Changed?.Invoke();
        return true;
    }

    public bool BackupAndResetSettings()
    {
        var fresh = new ClipboardHistorySettings();
        if (!_context.Settings.TrySaveWithBackup(fresh, SettingsJson.Default.ClipboardHistorySettings)) return false;
        Settings = fresh;
        RememberSettings();
        SettingsReadFailed = false;
        Changed?.Invoke();
        return true;
    }

    public void Enable()
    {
        if (IsEnabled) return;
        if (SettingsReadFailed) throw new IOException(SettingsError);
        EnsureHistoryReady();
        _context.Hotkeys.Replace(Key, [Binding()]);
        _lastSequence = WindowsClipboard.SequenceNumber;
        try { _listener = CreateListener(OnClipboardChanged); }
        catch { _context.Hotkeys.Release(Key); throw; }
        IsEnabled = true;
        Changed?.Invoke();
    }

    public void Disable()
    {
        if (IsEnabled)
        {
            IsEnabled = false;
            IsPaused = false;
            _listener?.Dispose();
            _listener = null;
            _context?.Hotkeys.Release(Key);
            Changed?.Invoke();
        }
        FlushPersistence();
    }

    public void SetPaused(bool paused)
    {
        if (IsPaused == paused) return;
        IsPaused = paused;
        if (!paused) _lastSequence = WindowsClipboard.SequenceNumber;
        Changed?.Invoke();
    }

    public bool IsProcessExcluded(string processName)
    {
        // Interconnect uses this policy even when local history is disabled.
        if (SettingsReadFailed) return true;
        if (string.IsNullOrWhiteSpace(processName)) return false;
        var clean = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName[..^4]
            : processName;
        var list = Settings.ExcludedProcesses;
        if (list == null || list.Count == 0) return false;
        foreach (var entry in list)
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            var candidate = entry.Trim();
            if (candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                candidate = candidate[..^4];
            if (clean.Equals(candidate, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void RememberSettings()
    {
        _savedOptions = (Settings.Hotkey, Settings.MaxEntries, Settings.StripWebCopyTails, Settings.AutoPasteOnSelect);
        _savedExclusions = [.. Settings.ExcludedProcesses];
    }

    public void SaveSettings()
    {
        Settings.MaxEntries = Math.Clamp(Settings.MaxEntries, 20, 1000);
        bool rebind = IsEnabled && Settings.Hotkey != _savedOptions.Hotkey;
        try
        {
            if (SettingsReadFailed) throw new IOException(SettingsError);
            if (rebind) _context.Hotkeys.Replace(Key, [Binding()]);
            if (!_context.Settings.TrySave(Settings, SettingsJson.Default.ClipboardHistorySettings))
                throw new IOException("剪贴板设置未能保存。");
            RememberSettings();
        }
        catch
        {
            (Settings.Hotkey, Settings.MaxEntries, Settings.StripWebCopyTails, Settings.AutoPasteOnSelect) = _savedOptions;
            // A failed edit must never silently revoke an existing privacy exclusion.
            Settings.ExcludedProcesses = Settings.ExcludedProcesses.Union(_savedExclusions, StringComparer.OrdinalIgnoreCase).ToList();
            if (rebind)
            {
                try { _context.Hotkeys.Replace(Key, [Binding()]); } catch { }
            }
            Changed?.Invoke();
            throw;
        }
        TrimAndPersist(flushNow: true);
        Changed?.Invoke();
    }

    public void SetShortcut(string shortcut)
    {
        var previous = Settings.Hotkey;
        Settings.Hotkey = shortcut;
        try { SaveSettings(); }
        catch { Settings.Hotkey = previous; throw; }
    }

    public ClipboardStats GetStats()
    {
        lock (_lock)
        {
            int pinned = 0, unpinned = 0, unpinnedImages = 0;
            long unpinnedImageBytes = 0;
            foreach (var r in _entries)
            {
                if (r.Entry.Pinned) pinned++;
                else
                {
                    unpinned++;
                    if (r.Entry.IsImage)
                    {
                        unpinnedImages++;
                        unpinnedImageBytes += r.Entry.ImageBytes;
                    }
                }
            }
            return new ClipboardStats(_entries.Count, pinned, unpinned, unpinnedImages, unpinnedImageBytes);
        }
    }

    public IReadOnlyList<ClipboardEntry> Query(string filter = "", bool pinnedOnly = false) =>
        Query(filter, pinnedOnly ? ClipboardFilterKind.Pinned : ClipboardFilterKind.All);

    public IReadOnlyList<ClipboardEntry> Query(string filter, ClipboardFilterKind filterKind)
    {
        if (!_historyReady) LoadPersistedEntries();
        var terms = (filter ?? "").Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lock (_lock)
        {
            IEnumerable<ClipboardEntry> source = _entries.Select(x => x.Entry);
            source = filterKind switch
            {
                ClipboardFilterKind.Pinned => source.Where(x => x.Pinned),
                ClipboardFilterKind.Images => source.Where(x => x.IsImage),
                _ => source
            };
            if (terms.Length > 0)
            {
                source = source.Where(item => terms.All(t => MatchesTerm(item, t)));
            }
            return source
                .OrderByDescending(x => x.Pinned)
                .ThenByDescending(x => x.UpdatedAt)
                .ToArray();
        }
    }

    private static bool MatchesTerm(ClipboardEntry item, string term)
    {
        if (item.Label.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            item.Source.Contains(term, StringComparison.OrdinalIgnoreCase))
            return true;

        if (item.IsText) return item.Text.Contains(term, StringComparison.OrdinalIgnoreCase);
        if (item.Preview.Contains(term, StringComparison.OrdinalIgnoreCase)) return true;

        if (item.IsFiles && item.FilePaths != null)
        {
            foreach (var path in item.FilePaths)
            {
                if (path.Contains(term, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        if (item.IsImage && MatchesImageKind(term))
            return true;

        return false;
    }

    private static bool MatchesImageKind(string term)
    {
        if (string.IsNullOrEmpty(term)) return false;
        // The old check was "png".Contains(term), so Query("p") matched every image.
        return StartsWithTerm("图片", term) || StartsWithTerm("image", term) || StartsWithTerm("png", term);
    }

    private static bool StartsWithTerm(string word, string term) =>
        word.StartsWith(term, StringComparison.OrdinalIgnoreCase) &&
        (term.Length >= 2 || term[0] > 127);

    public ClipboardEntry AddOrUpdateSnippet(string text, string label = "", bool pinned = false, string source = "")
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new ArgumentException("剪贴板内容不能为空。");
        string normalized = Settings.StripWebCopyTails ? StripCopyTails(text) : text;
        string digest = ComputeId(normalized);
        ClipboardEntry result;
        EnsureHistoryReady();
        lock (_lock)
        {
            int idx = _entries.FindIndex(x => x.Digest == digest);
            if (idx >= 0)
            {
                var existing = _entries[idx];
                result = existing.Entry with
                {
                    Label = string.IsNullOrWhiteSpace(label) ? existing.Entry.Label : label.Trim(),
                    Pinned = pinned || existing.Entry.Pinned,
                    Source = string.IsNullOrWhiteSpace(source) ? existing.Entry.Source : source,
                    UpdatedAt = DateTimeOffset.Now
                };
                _entries.RemoveAt(idx);
                _entries.Insert(0, new EntryRecord(result, digest));
            }
            else
            {
                result = new ClipboardEntry(Guid.NewGuid().ToString("N"), normalized, label.Trim(), source, pinned, DateTimeOffset.Now);
                _entries.Insert(0, new EntryRecord(result, digest));
            }
            TrimLocked();
            SchedulePersistLocked();
        }
        Changed?.Invoke();
        return result;
    }

    public ClipboardEntry AddImage(byte[] pngBytes, string label = "", bool pinned = false, string source = "")
    {
        if (pngBytes == null || pngBytes.Length == 0)
            throw new ArgumentException("图片数据不能为空。");
        if (pngBytes.Length > MaxSingleImageBytes)
            throw new InvalidOperationException($"单张图片超过 {MaxSingleImageBytes / (1024 * 1024)} MB 上限。");

        string digest = "img_" + Convert.ToHexString(SHA256.HashData(pngBytes))[..20];
        var (w, h) = ReadPngDimensions(pngBytes);
        ClipboardEntry result;
        EnsureHistoryReady();
        lock (_persistIoLock)
        {
            ClipboardEntry? prior;
            lock (_lock) prior = _entries.FirstOrDefault(x => x.Digest == digest)?.Entry;
            string id = prior?.Id ?? Guid.NewGuid().ToString("N");
            string fileName = prior?.ImageFileName ?? id + ".cimg";
            var info = new FileInfo(Path.Combine(_imagesDir, fileName));
            if (!info.Exists || !_verifiedImages.TryGetValue(fileName, out var stamp) || stamp != (info.Length, info.LastWriteTimeUtc))
            {
                string tmp = info.FullName + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    var cipher = CurrentUserDataProtection.Protect(pngBytes, ImageVaultEntropy);
                    File.WriteAllBytes(tmp, cipher);
                    File.Move(tmp, info.FullName, true);
                    info.Refresh();
                    _verifiedImages[fileName] = (info.Length, info.LastWriteTimeUtc);
                }
                finally { File.Delete(tmp); }
            }
            lock (_lock)
            {
                int index = _entries.FindIndex(x => x.Digest == digest);
                var current = index < 0 ? null : _entries[index].Entry;
                result = new ClipboardEntry(id, "", string.IsNullOrWhiteSpace(label) ? current?.Label ?? "" : label.Trim(),
                    string.IsNullOrWhiteSpace(source) ? current?.Source ?? "" : source, pinned || current?.Pinned == true,
                    DateTimeOffset.Now, ClipboardEntryKind.Image, fileName, w > 0 ? w : current?.ImageWidth ?? 0,
                    h > 0 ? h : current?.ImageHeight ?? 0, pngBytes.Length);
                if (index >= 0) _entries.RemoveAt(index);
                _entries.Insert(0, new EntryRecord(result, digest));
                _retiredImages.Remove(fileName);
                TrimLocked();
                SchedulePersistLocked();
            }
        }
        Changed?.Invoke();
        return result;
    }

    public ClipboardEntry AddFiles(IReadOnlyList<string> paths, string label = "", bool pinned = false, string source = "")
    {
        var clean = paths
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaxRecordedFilesPerCopy)
            .ToArray();
        if (clean.Length == 0)
            throw new ArgumentException("文件列表不能为空。");

        string joined = string.Join("\n", clean);
        string digest = "fil_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(joined.ToUpperInvariant())))[..20];
        ClipboardEntry result;
        EnsureHistoryReady();
        lock (_lock)
        {
            int idx = _entries.FindIndex(x => x.Digest == digest);
            if (idx >= 0)
            {
                var existing = _entries[idx];
                result = existing.Entry with
                {
                    Label = string.IsNullOrWhiteSpace(label) ? existing.Entry.Label : label.Trim(),
                    Pinned = pinned || existing.Entry.Pinned,
                    Source = string.IsNullOrWhiteSpace(source) ? existing.Entry.Source : source,
                    UpdatedAt = DateTimeOffset.Now
                };
                _entries.RemoveAt(idx);
                _entries.Insert(0, new EntryRecord(result, digest));
            }
            else
            {
                result = new ClipboardEntry(
                    Id: Guid.NewGuid().ToString("N"),
                    Text: joined,
                    Label: label.Trim(),
                    Source: source,
                    Pinned: pinned,
                    UpdatedAt: DateTimeOffset.Now,
                    Kind: ClipboardEntryKind.Files,
                    FilePaths: clean);
                _entries.Insert(0, new EntryRecord(result, digest));
            }
            TrimLocked();
            SchedulePersistLocked();
        }
        Changed?.Invoke();
        return result;
    }

    public byte[]? ReadImageBytes(ClipboardEntry entry)
    {
        if (!entry.IsImage || string.IsNullOrWhiteSpace(entry.ImageFileName) || string.IsNullOrEmpty(_imagesDir))
            return null;
        string path = Path.Combine(_imagesDir, Path.GetFileName(entry.ImageFileName));
        if (!File.Exists(path)) return null;
        try
        {
            byte[] cipher = File.ReadAllBytes(path);
            return CurrentUserDataProtection.Unprotect(cipher, ImageVaultEntropy);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>原地编辑已有条目的正文（仅文本项）与备注，免去删掉重建的麻烦。</summary>
    public ClipboardEntry EditEntry(string id, string newText, string newLabel, bool? pinned = null)
    {
        string trimmedLabel = (newLabel ?? "").Trim();
        ClipboardEntry updated;
        lock (_lock)
        {
            int idx = _entries.FindIndex(x => x.Entry.Id == id);
            if (idx < 0) throw new KeyNotFoundException("找不到要编辑的剪贴板条目。");
            var existing = _entries[idx];

            if (existing.Entry.IsText)
            {
                if (string.IsNullOrWhiteSpace(newText))
                    throw new ArgumentException("短语正文不能为空。");
                string normalized = Settings.StripWebCopyTails ? StripCopyTails(newText) : newText;
                string digest = ComputeId(normalized);
                if (_entries.Any(x => x.Entry.Id != id && x.Digest == digest))
                    throw new InvalidOperationException("已有相同内容的条目，请直接编辑已有条目。");
                bool nextPinned = pinned ?? existing.Entry.Pinned;

                updated = existing.Entry with
                {
                    Text = normalized,
                    Label = trimmedLabel,
                    Pinned = nextPinned,
                    UpdatedAt = DateTimeOffset.Now
                };

                _entries.RemoveAt(idx);
                _entries.Insert(0, new EntryRecord(updated, digest));
            }
            else
            {
                updated = existing.Entry with
                {
                    Label = trimmedLabel,
                    Pinned = pinned ?? existing.Entry.Pinned,
                    UpdatedAt = DateTimeOffset.Now
                };
                _entries[idx] = existing with { Entry = updated };
            }
            TrimLocked();
            SchedulePersistLocked();
        }
        Changed?.Invoke();
        return updated;
    }

    public void TogglePin(string id)
    {
        lock (_lock)
        {
            int idx = _entries.FindIndex(x => x.Entry.Id == id);
            if (idx < 0) return;
            var rec = _entries[idx];
            _entries[idx] = rec with { Entry = rec.Entry with { Pinned = !rec.Entry.Pinned } };
            TrimLocked();
            SchedulePersistLocked();
        }
        Changed?.Invoke();
    }

    public void UpdateLabel(string id, string label, bool pin = true)
    {
        string trimmed = (label ?? "").Trim();
        lock (_lock)
        {
            int idx = _entries.FindIndex(x => x.Entry.Id == id);
            if (idx < 0) return;
            var rec = _entries[idx];
            _entries[idx] = rec with
            {
                Entry = rec.Entry with
                {
                    Label = trimmed,
                    Pinned = pin || rec.Entry.Pinned,
                    UpdatedAt = DateTimeOffset.Now
                }
            };
            SchedulePersistLocked();
        }
        Changed?.Invoke();
    }

    public void Remove(string id)
    {
        lock (_lock)
        {
            int idx = _entries.FindIndex(x => x.Entry.Id == id);
            if (idx < 0) return;
            if (_entries[idx].Entry.IsImage)
                _retiredImages.Add(_entries[idx].Entry.ImageFileName);
            _entries.RemoveAt(idx);
            SchedulePersistLocked();
        }
        if (!FlushPersistence())
            _context.ShowNotification("剪贴板历史", "未能完整删除磁盘上的记录或图片缓存，请检查文件占用或目录权限。");
        Changed?.Invoke();
    }

    public bool ClearUnpinned()
    {
        if (!_historyReady) LoadPersistedEntries();
        lock (_lock)
        {
            if (!_historyReady) return false;
            _retiredImages.UnionWith(_entries
                .Where(x => !x.Entry.Pinned && x.Entry.IsImage && !string.IsNullOrEmpty(x.Entry.ImageFileName))
                .Select(x => x.Entry.ImageFileName));
            _entries.RemoveAll(x => !x.Entry.Pinned);
            SchedulePersistLocked();
        }
        bool saved = FlushPersistence();
        Changed?.Invoke();
        return saved;
    }

    /// <summary>将选中条目（文本/图片/文件）写回系统剪贴板并置顶，不触发重复入库。</summary>
    public uint ActivateEntry(ClipboardEntry entry)
    {
        // The listener outlives the popup, which is destroyed before delayed auto-paste.
        nint owner = _listener?.Handle ?? 0;
        uint sequence;
        _suppressSelfWrite = true;
        try
        {
            switch (entry.Kind)
            {
                case ClipboardEntryKind.Image:
                {
                    if (ReadImageBytes(entry) is not { Length: > 0 } png)
                        throw new FileNotFoundException("该图片缓存文件已不存在或为空。");
                    WindowsClipboard.SetImagePngBytes(png, owner);
                    break;
                }
                case ClipboardEntryKind.Files:
                {
                    var existing = (entry.FilePaths ?? [])
                        .Where(p => File.Exists(p) || Directory.Exists(p))
                        .ToArray();
                    if (existing.Length == 0)
                        throw new FileNotFoundException("原文件已移动或删除，无法写回剪贴板。");
                    WindowsClipboard.SetFileDropPaths(existing, owner);
                    break;
                }
                default:
                {
                    string clean = Settings.StripWebCopyTails ? StripCopyTails(entry.Text) : entry.Text;
                    WindowsClipboard.SetText(clean, owner);
                    break;
                }
            }
            // CloseClipboard can synthesize formats. Sample the final sequence first, then
            // reject it if someone else already replaced our write before we could read it.
            sequence = OwnedSequence(owner, WindowsClipboard.SequenceNumber, GetClipboardOwner());
            _lastSequence = sequence;
        }
        finally { _suppressSelfWrite = false; }

        lock (_lock)
        {
            int idx = _entries.FindIndex(x => x.Entry.Id == entry.Id);
            if (idx >= 0)
            {
                var rec = _entries[idx];
                var updated = rec with { Entry = rec.Entry with { UpdatedAt = DateTimeOffset.Now } };
                _entries.RemoveAt(idx);
                _entries.Insert(0, updated);
                SchedulePersistLocked();
            }
        }
        Changed?.Invoke();
        return sequence;
    }

    internal static uint OwnedSequence(nint expectedOwner, uint sequence, nint actualOwner) =>
        expectedOwner != 0 && expectedOwner == actualOwner ? sequence : 0;

    /// <summary>向后兼容别名：将选中条目写回系统剪贴板。</summary>
    public void ActivatePlainText(ClipboardEntry entry) => ActivateEntry(entry);

    public bool FlushPersistence()
    {
        if (_historyStore == null) return false;
        lock (_persistIoLock)
        {
            EntryRecord[] snapshot;
            string[] retired;
            lock (_lock)
            {
                if (!_historyReady || !_dirty) return _historyReady;
                snapshot = _entries.ToArray();
                retired = _retiredImages.ToArray();
                _dirty = false;
            }
            try
            {
                var envelope = EncodeHistory(snapshot);
                if (!_historyStore.TrySave(envelope, SettingsJson.Default.HistoryFile))
                {
                    lock (_lock) _dirty = true;
                    return false;
                }
            }
            catch (Exception ex)
            {
                lock (_lock) _dirty = true;
                _context.Log.Warn("剪贴板历史未保存：" + ex.Message);
                return false;
            }
            bool cleared = true;
            foreach (var name in retired)
            {
                if (TryDeleteImage(name))
                {
                    lock (_lock) _retiredImages.Remove(name);
                }
                else cleared = false;
            }
            if (!cleared) lock (_lock) _dirty = true;
            return cleared;
        }
    }

    public static string StripCopyTails(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var cleaned = ZhihuTailRegex.Replace(text, "");
        cleaned = MultiSiteTailRegex.Replace(cleaned, "");
        cleaned = CsdnTailRegex.Replace(cleaned, "");
        cleaned = GenericCopyrightTailRegex.Replace(cleaned, "");
        return cleaned;
    }

    internal static (int Width, int Height) ReadPngDimensions(ReadOnlySpan<byte> png)
    {
        if (png.Length >= 24 &&
            png[0] == 0x89 && png[1] == 0x50 && png[2] == 0x4E && png[3] == 0x47 &&
            png[12] == (byte)'I' && png[13] == (byte)'H' && png[14] == (byte)'D' && png[15] == (byte)'R')
        {
            int w = BinaryPrimitives.ReadInt32BigEndian(png[16..20]);
            int h = BinaryPrimitives.ReadInt32BigEndian(png[20..24]);
            if (w > 0 && h > 0 && w <= 32768 && h <= 32768)
                return (w, h);
        }
        return (0, 0);
    }

    private void OnClipboardChanged()
    {
        if (!IsEnabled || _suppressSelfWrite) return;
        uint seq = WindowsClipboard.SequenceNumber;
        if (seq == _lastSequence) return;
        _lastSequence = seq;

        if (IsPaused) return;
        try
        {
            var content = WindowsClipboard.Capture(seq, false, true, true, true, 256 * 1024,
                MaxSingleImageBytes, () =>
                {
                    var foreground = ForegroundProcessName();
                    var owner = ClipboardOwnerProcessName();
                    return IsProcessExcluded(foreground) || (owner.Length > 0 && IsProcessExcluded(owner))
                        ? null : foreground.Length > 0 ? foreground : owner;
                },
                paths => paths.Length == 1 && ImageExtensions.Contains(Path.GetExtension(paths[0])));
            if (content == null) return;
            if (content.Files is { } files) { AddFiles(files, source: content.Source); return; }

            var text = content.Text;
            var png = content.Png;
            if (png == null && string.IsNullOrWhiteSpace(text)) return;
            var bytes = png ?? Encoding.UTF8.GetBytes(text!.Replace("\\r\\n", "\\n"));
            var fingerprint = Convert.ToHexString(SHA256.HashData(bytes));
            var source = _context.SharedState.TryConsumeRemoteClipboardOrigin(fingerprint, out var remotePeer)
                && !string.IsNullOrEmpty(remotePeer) ? remotePeer : content.Source;
            if (png != null) AddImage(png, source: source);
            else AddOrUpdateSnippet(text!, source: source);
        }
        catch (Exception ex)
        {
            _context.Log.Warn("记录剪贴板历史失败：" + ex.Message);
        }
    }

    private void TrimAndPersist(bool flushNow = false)
    {
        lock (_lock)
        {
            TrimLocked();
            SchedulePersistLocked();
        }
        if (flushNow) FlushPersistence();
    }

    private void TrimLocked()
    {
        int maxUnpinned = Math.Clamp(Settings.MaxEntries, 20, 1000);
        int unpinnedSeen = 0;
        int unpinnedImagesSeen = 0;
        long unpinnedImageBytesSeen = 0;

        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i].Entry;
            if (e.Pinned) continue;

            bool drop = unpinnedSeen >= maxUnpinned;

            if (!drop && e.IsImage)
            {
                int nextImages = unpinnedImagesSeen + 1;
                long nextBytes = unpinnedImageBytesSeen + Math.Max(0, e.ImageBytes);
                if (nextImages > MaxUnpinnedImages || nextBytes > MaxUnpinnedImageTotalBytes)
                    drop = true;
                else
                {
                    unpinnedImagesSeen = nextImages;
                    unpinnedImageBytesSeen = nextBytes;
                }
            }

            if (drop)
            {
                if (e.IsImage && !string.IsNullOrEmpty(e.ImageFileName))
                    _retiredImages.Add(e.ImageFileName);
                _entries.RemoveAt(i);
                i--;
            }
            else unpinnedSeen++;
        }
    }

    private bool TryDeleteImage(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrEmpty(_imagesDir)) return false;
        try
        {
            File.Delete(Path.Combine(_imagesDir, Path.GetFileName(name)));
            _verifiedImages.Remove(name);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private void SchedulePersistLocked()
    {
        _dirty = true;
        try { _persistTimer?.Change(PersistDebounceMs, Timeout.Infinite); }
        catch (ObjectDisposedException) { }
    }

    private void EnsureHistoryReady()
    {
        if (!_historyReady) LoadPersistedEntries();
        if (!_historyReady) throw new IOException("无法读取已有剪贴板历史。请恢复或释放历史清单后重试。");
    }

    private void LoadPersistedEntries()
    {
        lock (_persistIoLock)
        lock (_lock)
        {
            if (_historyReady) return;
            var status = _historyStore.Read(out JsonElement json, SettingsJson.Default.JsonElement, copyCorruptFile: false);
            if (status == SettingsReadStatus.Failed) return;
            if (status == SettingsReadStatus.Missing) { _historyReady = true; return; }
            try
            {
                if (json.ValueKind == JsonValueKind.Array)
                {
                    var legacy = json.Deserialize(LegacyJson.Default.ListPersistedItem)
                        ?? throw new InvalidDataException("旧历史记录为空。");
                    var migrated = new List<EntryRecord>();
                    var oldImages = new List<string>();
                    var newImages = new List<string>();
                    try
                    {
                        foreach (var item in legacy)
                        {
                            var id = Guid.NewGuid().ToString("N");
                            bool image = item.Kind == ClipboardEntryKind.Image;
                            string text = image ? "" : SecretVault.UnprotectString(item.ProtectedText, VaultPurpose)
                                ?? throw new InvalidDataException("旧历史记录无法解密。");
                            string fileName = "";
                            if (image)
                            {
                                string oldName = Path.GetFileName(item.ImageFileName);
                                if (!oldName.EndsWith(".cimg", StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("无效图片记录。");
                                fileName = id + ".cimg";
                                try
                                {
                                    File.Copy(Path.Combine(_imagesDir, oldName), Path.Combine(_imagesDir, fileName));
                                    oldImages.Add(oldName);
                                    newImages.Add(fileName);
                                }
                                catch (FileNotFoundException) { /* Preserve the pinned entry, label and dimensions. */ }
                            }
                            var entry = new ClipboardEntry(id, text, item.Label ?? "", item.Source ?? "", item.Pinned,
                                item.UpdatedAt, item.Kind, fileName, item.ImageWidth, item.ImageHeight, item.ImageBytes,
                                item.Kind == ClipboardEntryKind.Files ? text.Split('\n', StringSplitOptions.RemoveEmptyEntries) : null);
                            migrated.Add(new EntryRecord(entry, item.Id));
                        }
                        if (!_historyStore.TrySave(EncodeHistory(migrated), SettingsJson.Default.HistoryFile)) throw new IOException("旧历史迁移未保存。");
                    }
                    catch
                    {
                        foreach (var name in newImages) TryDeleteImage(name);
                        throw;
                    }
                    _entries.AddRange(migrated);
                    foreach (var name in oldImages) TryDeleteImage(name);
                }
                else
                {
                    var file = json.Deserialize(SettingsJson.Default.HistoryFile);
                    if (file?.Version != 2 || file.Entries == null) throw new InvalidDataException("无法识别剪贴板历史版本。");
                    var restored = new List<EntryRecord>(file.Entries.Length);
                    foreach (var sealedEntry in file.Entries)
                    {
                        var plain = SecretVault.UnprotectBytes(sealedEntry, HistoryPurpose) ?? throw new InvalidDataException("历史记录无法解密。");
                        try
                        {
                            var record = JsonSerializer.Deserialize(plain, RecordJson.Relaxed.EntryRecord);
                            if (record?.Entry is not { } entry || !Guid.TryParseExact(entry.Id, "N", out _)
                                || !Enum.IsDefined(entry.Kind) || string.IsNullOrEmpty(record.Digest)
                                || (entry.IsImage && entry.ImageFileName != entry.Id + ".cimg"))
                                throw new InvalidDataException("历史记录不完整。");
                            restored.Add(record);
                            _sealedEntries.Add(record, new SealedEntry(sealedEntry));
                        }
                        finally { CryptographicOperations.ZeroMemory(plain); }
                    }
                    _entries.AddRange(restored);
                }
                _historyReady = true;
                // Only a decoded, committed manifest is authoritative. Recent files can still be pending.
                var live = _entries.Where(x => x.Entry.IsImage).Select(x => x.Entry.ImageFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var cutoff = DateTime.UtcNow.AddDays(-1);
                foreach (var path in Directory.EnumerateFiles(_imagesDir, "*.cimg"))
                {
                    var name = Path.GetFileName(path);
                    if (!live.Contains(name) && (Guid.TryParseExact(Path.GetFileNameWithoutExtension(name), "N", out _)
                        || Regex.IsMatch(name, @"^img_[0-9a-fA-F]{20}\.cimg$")) && File.GetLastWriteTimeUtc(path) < cutoff)
                        TryDeleteImage(name);
                }
            }
            catch (Exception ex) { _context.Log.Warn("保留无法读取的剪贴板历史：" + ex.Message); }
        }
    }

    private sealed record HistoryFile(int Version, string[] Entries);
    private sealed record SealedEntry(string Data);
    private HistoryFile EncodeHistory(IEnumerable<EntryRecord> records) => new(2,
        records.Select(record => _sealedEntries.GetValue(record, static entry =>
        {
            byte[] plain = JsonSerializer.SerializeToUtf8Bytes(entry, RecordJson.Relaxed.EntryRecord);
            try { return new SealedEntry(SecretVault.ProtectBytes(plain, HistoryPurpose)); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }).Data).ToArray());

    private HotkeyBinding Binding() => new("clipboard.open", "打开剪贴板历史", Settings.Hotkey);

    private static string ComputeId(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.Replace("\r\n", "\n"))))[..24];

    private static string ForegroundProcessName() => WindowProcessName(DesktopCapture.Foreground());
    private static string ClipboardOwnerProcessName() => WindowProcessName(GetClipboardOwner());

    private static string WindowProcessName(nint hwnd)
    {
        try
        {
            if (hwnd == 0) return "";
            _ = GetWindowThreadProcessId(hwnd, out uint pid);
            if (pid == 0) return "";
            using var proc = Process.GetProcessById((int)pid);
            return proc.ProcessName ?? "";
        }
        catch { return ""; }
    }

    public void Dispose()
    {
        Disable();
        _persistTimer?.Dispose();
        _persistTimer = null;
        FlushPersistence();
    }

    private sealed record EntryRecord(ClipboardEntry Entry, string Digest);

    private sealed record PersistedItem(
        string Id,
        string ProtectedText,
        string Label,
        string Source,
        bool Pinned,
        DateTimeOffset UpdatedAt,
        ClipboardEntryKind Kind = ClipboardEntryKind.Text,
        string ImageFileName = "",
        int ImageWidth = 0,
        int ImageHeight = 0,
        long ImageBytes = 0);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern nint GetClipboardOwner();
}
