using System.Security.Cryptography;
using System.Text;
using STools.Contracts;

namespace STools.Ai;

public enum AiProvider { DeepSeek, DashScope, Compatible }

/// <summary>客观原子模型能力（与具体业务模块解耦）。</summary>
public enum AiCapability { FastText, Vision, WebSearch }

/// <summary>内置用途枚举（向后兼容映射至原子能力槽位）。</summary>
public enum AiUse { Search, Text, Image }

/// <summary>模块动态声明的 AI 消费槽位，未来任意新场景注册后自动出现在全局 AI 路由表。</summary>
public sealed record AiSlot(string Id, string Label, AiCapability Capability)
{
    public static readonly AiSlot QuickSearch = new("search.web", "随手搜", AiCapability.WebSearch);
    public static readonly AiSlot TranslationText = new("translation.text", "文字翻译", AiCapability.FastText);
    public static readonly AiSlot TranslationVision = new("translation.vision", "截图翻译", AiCapability.Vision);

    public static AiSlot FromUse(AiUse use) => use switch
    {
        AiUse.Search => QuickSearch,
        AiUse.Text => TranslationText,
        AiUse.Image => TranslationVision,
        _ => TranslationText
    };
}

public sealed record AiProfile(
    Guid Id,
    string Name,
    AiProvider Provider,
    string Address,
    string TextModel,
    string ImageModel,
    string SearchModel)
{
    public string ModelForCapability(AiCapability capability) => capability switch
    {
        AiCapability.WebSearch => SearchModel ?? "",
        AiCapability.FastText => TextModel ?? "",
        AiCapability.Vision => ImageModel ?? "",
        _ => ""
    };

    public string ModelFor(AiUse use) => ModelForCapability(AiSlot.FromUse(use).Capability);

    public static AiProfile Preset(AiProvider provider) => provider switch
    {
        AiProvider.DeepSeek => new(Guid.Empty, "DeepSeek", provider, "https://api.deepseek.com", "deepseek-flash", "deepseek-flash", "deepseek-flash"),
        AiProvider.DashScope => new(Guid.Empty, "阿里云百炼", provider, "https://dashscope.aliyuncs.com", "qwen3.7-flash", "qwen3.7-flash", "qwen3.7-flash"),
        _ => new(Guid.Empty, "兼容服务", provider, "", "", "", "")
    };

    internal AiProfile Validate()
    {
        if (string.IsNullOrWhiteSpace(Name))
            throw new ArgumentException("请输入连接名称。");
        if (!Uri.TryCreate(Address?.Trim(), UriKind.Absolute, out var uri) ||
            (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback)) ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("请输入有效的 HTTPS 接口地址。本机服务可使用 HTTP。");

        var path = uri.AbsolutePath.TrimEnd('/');
        if (Provider == AiProvider.DashScope)
        {
            if (path is not ("" or "/api/v1" or "/compatible-mode/v1" or "/compatible-mode/v1/chat/completions"))
                throw new ArgumentException("百炼接口地址请填写区域域名。");
            path = "";
        }
        else if (path.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
        {
            path = path[..^"/chat/completions".Length];
        }

        var normalized = this with
        {
            Name = Name.Trim(),
            Address = uri.GetLeftPart(UriPartial.Authority) + path,
            TextModel = (TextModel ?? "").Trim(),
            ImageModel = (ImageModel ?? "").Trim(),
            SearchModel = (SearchModel ?? "").Trim()
        };
        if (Enum.GetValues<AiCapability>().All(cap => normalized.ModelForCapability(cap).Length == 0))
            throw new ArgumentException("请为至少一种能力填写模型。");
        return normalized;
    }
}

public sealed class AiServices
{
    private const string KeyPurpose = "STools.AI.Service.v1";
    private readonly ModuleSettingsStore _store;
    private readonly object _lock = new();
    private readonly List<AiSlot> _slots =
    [
        AiSlot.QuickSearch,
        AiSlot.TranslationText,
        AiSlot.TranslationVision
    ];
    private Configuration _settings = new();
    private CancellationTokenSource? _online;
    public bool SettingsReadFailed { get; private set; }

    public AiServices(string? directory = null)
    {
        _store = new("AiServices", directory);
        LoadFromStoreLocked();
    }

    private bool LoadFromStoreLocked()
    {
        var status = _store.Read(out var loaded, AiSettingsJson.Default.Configuration, copyCorruptFile: false);
        if (status == SettingsReadStatus.Failed || !ValidConnections(loaded.Connections))
        {
            // A failed read must not re-enable online translation or replace saved credentials.
            SettingsReadFailed = true;
            _settings = new Configuration { OfflineMode = true };
            return false;
        }
        var slotSelections = new Dictionary<string, Guid?>(loaded.SlotSelections ?? [], StringComparer.Ordinal);
        if (loaded.Selections != null)
        {
            foreach (var (use, id) in loaded.Selections)
                slotSelections.TryAdd(AiSlot.FromUse(use).Id, id);
        }
        _settings = new(
            loaded.Connections ?? [],
            loaded.Selections ?? [],
            slotSelections,
            loaded.Imported ?? [],
            loaded.OfflineMode);
        SettingsReadFailed = false;
        return true;
    }

    public bool TryReload()
    {
        bool ok;
        CancellationTokenSource? pending;
        lock (_lock)
        {
            ok = LoadFromStoreLocked();
            pending = DetachRequestsIfOffline();
        }
        using (pending) pending?.Cancel();
        Changed?.Invoke();
        return ok;
    }

    public bool BackupAndReset()
    {
        lock (_lock)
        {
            var fresh = new Configuration();
            if (!_store.TrySaveWithBackup(fresh, AiSettingsJson.Default.Configuration)) return false;
            _settings = fresh;
            SettingsReadFailed = false;
        }
        Changed?.Invoke();
        return true;
    }

    public event Action? Changed;
    public string FilePath => _store.FilePath;

    private static bool ValidConnections(List<Entry>? connections)
    {
        var ids = new HashSet<Guid>();
        foreach (var entry in connections ?? [])
        {
            if (entry?.Profile is not { } profile || profile.Id == Guid.Empty || !ids.Add(profile.Id) ||
                string.IsNullOrEmpty(entry.Key) || !Enum.IsDefined(profile.Provider)) return false;
            try { profile.Validate(); }
            catch (ArgumentException) { return false; }
        }
        return true;
    }

    public bool OfflineMode
    {
        get { lock (_lock) return _settings.OfflineMode; }
    }

    public void SetOfflineMode(bool offline)
    {
        CancellationTokenSource? pending;
        lock (_lock)
        {
            if (_settings.OfflineMode == offline) return;
            Commit(_settings with { OfflineMode = offline });
            pending = DetachRequestsIfOffline();
        }
        // Cancellation callbacks may re-enter the settings service.
        using (pending) pending?.Cancel();
        Changed?.Invoke();
    }

    private CancellationTokenSource? DetachRequestsIfOffline()
    {
        if (!_settings.OfflineMode) return null;
        var pending = _online;
        _online = null;
        return pending;
    }

    public CancellationTokenSource LinkOnlineRequest(CancellationToken token)
    {
        lock (_lock)
        {
            if (_settings.OfflineMode)
                throw new InvalidOperationException("已开启纯离线模式，联网请求已暂停。");
            _online ??= new CancellationTokenSource();
            return CancellationTokenSource.CreateLinkedTokenSource(token, _online.Token);
        }
    }

    public IReadOnlyList<AiSlot> RegisteredSlots
    {
        get { lock (_lock) return _slots.ToArray(); }
    }

    public void RegisterSlot(AiSlot slot)
    {
        ArgumentNullException.ThrowIfNull(slot);
        bool added = false;
        lock (_lock)
        {
            if (_slots.All(x => x.Id != slot.Id))
            {
                _slots.Add(slot);
                added = true;
            }
        }
        if (added) Changed?.Invoke();
    }

    public IReadOnlyList<AiProfile> Profiles
    {
        get { lock (_lock) return _settings.Connections.Select(x => x.Profile).ToArray(); }
    }

    public Guid? Selection(AiUse use) => SelectionForSlot(AiSlot.FromUse(use).Id);

    public Guid? SelectionForSlot(string slotId)
    {
        lock (_lock) return _settings.SlotSelections.GetValueOrDefault(slotId);
    }

    public AiProfile? Current(AiUse use) => CurrentForSlot(AiSlot.FromUse(use));

    public AiProfile? CurrentForSlot(AiSlot slot)
    {
        lock (_lock)
        {
            if (_settings.OfflineMode) return null;
            return Resolve(slot)?.Profile;
        }
    }

    public IReadOnlyList<AiSlot> AffectedSlots(Guid profileId)
    {
        lock (_lock)
        {
            return _slots
                .Where(s => _settings.SlotSelections.GetValueOrDefault(s.Id) == profileId)
                .ToArray();
        }
    }

    public bool IsImported(string source)
    {
        lock (_lock) return _settings.Imported.Contains(source);
    }

    public void Select(AiUse use, Guid? id) => SelectSlot(AiSlot.FromUse(use), id);

    public void SelectSlot(AiSlot slot, Guid? id)
    {
        lock (_lock)
        {
            if (id is Guid value && value != Guid.Empty &&
                !_settings.Connections.Any(x => x.Profile.Id == value && x.Profile.ModelForCapability(slot.Capability).Length != 0))
                throw new InvalidOperationException("所选连接没有配置此用途的模型。");

            if (_settings.SlotSelections.TryGetValue(slot.Id, out var previous) && previous == id)
                return;

            var slotSelections = new Dictionary<string, Guid?>(_settings.SlotSelections, StringComparer.Ordinal) { [slot.Id] = id };
            var legacySelections = new Dictionary<AiUse, Guid?>(_settings.Selections);
            foreach (var use in Enum.GetValues<AiUse>())
            {
                if (AiSlot.FromUse(use).Id == slot.Id) legacySelections[use] = id;
            }
            Commit(_settings with { Selections = legacySelections, SlotSelections = slotSelections });
        }
        Changed?.Invoke();
    }

    public AiProfile Save(AiProfile profile, string replacementKey)
    {
        profile = profile.Validate();
        lock (_lock)
        {
            var existing = Find(profile.Id);
            if (profile.Id != Guid.Empty && existing == null)
                throw new InvalidOperationException("连接已被移除，请重新添加。");
            if (profile.Id == Guid.Empty) profile = profile with { Id = Guid.NewGuid() };
            var key = NormalizeApiKey(replacementKey);
            var encrypted = key.Length == 0 ? SavedKey(profile, existing) : SecretVault.ProtectString(key, KeyPurpose);
            var connections = _settings.Connections.ToList();
            if (existing != null) connections[connections.IndexOf(existing)] = new(profile, encrypted);
            else connections.Add(new(profile, encrypted));
            Commit(_settings with { Connections = connections });
        }
        Changed?.Invoke();
        return profile;
    }

    public void Remove(Guid id)
    {
        lock (_lock)
        {
            // Keep explicit selections so a removed service never silently redirects requests to a different account.
            Commit(_settings with { Connections = _settings.Connections.Where(x => x.Profile.Id != id).ToList() });
        }
        Changed?.Invoke();
    }

    public bool ImportLegacy(AiProfile profile, string key, string source, params AiUse[] defaultUses)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        key = NormalizeApiKey(key);
        if (key.Length == 0) return false;
        lock (_lock)
        {
            if (_settings.Imported.Contains(source)) return false;
            profile = profile.Validate();
            var connections = _settings.Connections.ToList();
            var match = connections.FirstOrDefault(x =>
                x.Profile.Provider == profile.Provider &&
                x.Profile.Address == profile.Address &&
                x.Profile.TextModel == profile.TextModel &&
                x.Profile.ImageModel == profile.ImageModel &&
                x.Profile.SearchModel == profile.SearchModel &&
                SecretVault.UnprotectString(x.Key, KeyPurpose) == key);
            if (match != null) profile = match.Profile;
            else
            {
                profile = profile with { Id = Guid.NewGuid() };
                connections.Add(new(profile, SecretVault.ProtectString(key, KeyPurpose)));
            }
            var legacySelections = new Dictionary<AiUse, Guid?>(_settings.Selections);
            var slotSelections = new Dictionary<string, Guid?>(_settings.SlotSelections, StringComparer.Ordinal);
            foreach (var use in defaultUses)
            {
                if (profile.ModelFor(use).Length != 0)
                {
                    legacySelections.TryAdd(use, profile.Id);
                    slotSelections.TryAdd(AiSlot.FromUse(use).Id, profile.Id);
                }
            }
            Commit(new(connections, legacySelections, slotSelections, [.. _settings.Imported, source], _settings.OfflineMode));
        }
        Changed?.Invoke();
        return true;
    }

    internal AiConnection Connect(AiUse use) => ConnectSlot(AiSlot.FromUse(use));

    internal AiConnection ConnectSlot(AiSlot slot)
    {
        lock (_lock)
        {
            if (_settings.OfflineMode)
                throw new InvalidOperationException("已开启纯离线模式，AI 服务当前已暂停。");
            var entry = Resolve(slot) ?? throw new InvalidOperationException(
                "请在当前工具选择连接，或在「设置 → AI 服务」中添加支持此能力的模型。");
            return new(entry.Profile, entry.Profile.ModelForCapability(slot.Capability), ReadKey(entry.Key));
        }
    }

    internal AiConnection TestConnection(AiProfile candidate, string replacementKey)
    {
        var profile = candidate.Validate();
        lock (_lock)
        {
            if (_settings.OfflineMode)
                throw new InvalidOperationException("已开启纯离线模式，AI 服务当前已暂停。");
            var key = NormalizeApiKey(replacementKey);
            if (key.Length == 0) key = ReadKey(SavedKey(profile, Find(profile.Id)));
            AiCapability[] testOrder = [AiCapability.FastText, AiCapability.Vision, AiCapability.WebSearch];
            return new(profile, testOrder.Select(profile.ModelForCapability).First(x => x.Length != 0), key);
        }
    }

    internal IReadOnlyList<(AiCapability Capability, AiConnection Connection)> AllDraftConnections(AiProfile candidate, string replacementKey)
    {
        var profile = candidate.Validate();
        lock (_lock)
        {
            if (_settings.OfflineMode)
                throw new InvalidOperationException("已开启纯离线模式，AI 服务当前已暂停。");
            var key = NormalizeApiKey(replacementKey);
            if (key.Length == 0) key = ReadKey(SavedKey(profile, Find(profile.Id)));
            var list = new List<(AiCapability, AiConnection)>();
            foreach (var cap in Enum.GetValues<AiCapability>())
            {
                var model = profile.ModelForCapability(cap);
                if (model.Length > 0) list.Add((cap, new AiConnection(profile, model, key)));
            }
            return list;
        }
    }

    private static string NormalizeApiKey(string raw)
    {
        var key = (raw ?? "").Trim();
        if (key.Length == 0) return "";
        if (key.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            key = key["Bearer ".Length..].Trim();
        foreach (char c in key)
        {
            if (c < 0x21 || c > 0x7E)
                throw new ArgumentException("API Key 包含空格、换行或非 ASCII 字符，请检查后重新粘贴。");
        }
        return key;
    }

    private Entry? Find(Guid id) => _settings.Connections.FirstOrDefault(x => x.Profile.Id == id);

    private Entry? Resolve(AiSlot slot)
    {
        if (_settings.SlotSelections.TryGetValue(slot.Id, out var explicitId))
        {
            if (explicitId == Guid.Empty) return null;
            if (explicitId is Guid id)
            {
                var entry = Find(id);
                return entry != null && entry.Profile.ModelForCapability(slot.Capability).Length != 0 ? entry : null;
            }
        }
        var candidates = _settings.Connections.Where(x => x.Profile.ModelForCapability(slot.Capability).Length != 0).Take(2).ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static string SavedKey(AiProfile candidate, Entry? existing)
    {
        if (existing != null && existing.Profile.Provider == candidate.Provider &&
            new Uri(existing.Profile.Address).GetLeftPart(UriPartial.Authority) == new Uri(candidate.Address).GetLeftPart(UriPartial.Authority))
            return existing.Key;
        throw new ArgumentException("请填写适用于当前服务地址的 API Key。");
    }

    private void Commit(Configuration next)
    {
        if (SettingsReadFailed)
            throw new IOException("AI 服务设置读取失败。请恢复 AiServices.json 后重启，原文件未被覆盖。");
        if (!_store.TrySave(next, AiSettingsJson.Default.Configuration)) throw new IOException("AI 服务设置未能保存。");
        _settings = next;
    }

    private static string ReadKey(string value) => SecretVault.UnprotectString(value, KeyPurpose) ??
        throw new InvalidOperationException("当前 Windows 账户无法读取此 API Key。请在「AI 服务」重新填写。");

    internal sealed record Entry(AiProfile Profile, string Key);
    internal sealed record Configuration(
        List<Entry> Connections,
        Dictionary<AiUse, Guid?> Selections,
        Dictionary<string, Guid?> SlotSelections,
        HashSet<string> Imported,
        bool OfflineMode = false)
    {
        public Configuration() : this([], [], [], [], false) { }
    }
}

internal sealed class AiConnection(AiProfile profile, string model, string key)
{
    public AiProfile Profile { get; } = profile;
    public string Model { get; } = model;
    public string Key { get; } = key;
}
