using System.Text;
using System.Text.Json;
using STools.Contracts;

namespace STools.Ai;

public sealed record AiHistoryEntry(string Question, AiAnswer Answer, DateTimeOffset CompletedAt);

public sealed class AiSearchHistory(string directory)
{
    private const string SecretPurpose = "STools.AI.SearchHistory.v1";
    private const int MaxFileBytes = 16 * 1024 * 1024;
    private const int MaxPlainBytes = 2 * 1024 * 1024;

    internal sealed record ProtectedHistory(int Version, string Payload);

    private readonly ModuleSettingsStore _store = new("ai-history", directory);
    private readonly object _lock = new();

    public IReadOnlyList<AiHistoryEntry> Read()
    {
        lock (_lock)
        {
            if (File.Exists(_store.FilePath) && new FileInfo(_store.FilePath).Length > MaxFileBytes)
                throw new InvalidDataException("随手搜历史文件过大。");

            string? json = ReadFileTextWithRetry(_store.FilePath);
            if (json == null) return [];

            ReadOnlySpan<char> trimmed = json.AsSpan().TrimStart();
            if (trimmed.IsEmpty)
                throw new InvalidDataException("随手搜历史文件为空或已损坏，原文件已保留。");

            if (trimmed[0] == '{')
            {
                ProtectedHistory? envelope;
                try
                {
                    envelope = JsonSerializer.Deserialize(json, AiSettingsJson.Default.ProtectedHistory);
                }
                catch (JsonException ex)
                {
                    throw new InvalidDataException("随手搜历史文件已损坏，原文件已保留。", ex);
                }

                if (envelope is not { Version: 1 } || string.IsNullOrWhiteSpace(envelope.Payload))
                    throw new InvalidDataException("随手搜历史格式无效或版本不受支持，原文件已保留。");

                string? plain = SecretVault.UnprotectString(envelope.Payload, SecretPurpose);
                if (plain == null)
                    throw new IOException("无法解密本机问答历史（可能来自其他 Windows 账户或文件已损坏），原文件已保留。");

                return DeserializeEntries(plain);
            }

            if (trimmed[0] == '[')
            {
                // Legacy plaintext array migration: readable as-is, upgraded to DPAPI on next Add().
                return DeserializeEntries(json);
            }

            throw new InvalidDataException("随手搜历史文件格式无效，原文件已保留。");
        }
    }

    public void Add(string question, AiAnswer answer, CancellationToken token = default)
    {
        lock (_lock)
        {
            token.ThrowIfCancellationRequested();
            var existing = Read();
            var entries = new List<AiHistoryEntry>();
            int bytes = 2;
            foreach (var item in existing.Prepend(new(question, answer, DateTimeOffset.Now)).Take(100))
            {
                // A one-element indented array also accounts for nesting, escaping, and separators.
                int itemBytes = JsonSerializer.SerializeToUtf8Bytes(new[] { item }, AiSettingsJson.Default.AiHistoryEntryArray).Length;
                if (bytes + itemBytes > MaxPlainBytes) break;
                bytes += itemBytes;
                entries.Add(item);
            }
            if (entries.Count == 0)
                throw new InvalidDataException("本次问答过大，未保存。原历史记录已保留。");
            token.ThrowIfCancellationRequested();
            string plainJson = JsonSerializer.Serialize(entries, AiSettingsJson.Default.ListAiHistoryEntry);
            var envelope = new ProtectedHistory(1, SecretVault.ProtectString(plainJson, SecretPurpose));
            token.ThrowIfCancellationRequested();
            if (!_store.TrySave(envelope, AiSettingsJson.Default.ProtectedHistory))
                throw new IOException("本机问答历史未能保存。");
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            if (File.Exists(_store.FilePath)) File.Delete(_store.FilePath);
        }
    }

    private static List<AiHistoryEntry> DeserializeEntries(string json)
    {
        try
        {
            var entries = JsonSerializer.Deserialize(json, AiSettingsJson.Default.ListAiHistoryEntry)
                ?? throw new InvalidDataException("随手搜历史内容为空，原文件已保留。");
            foreach (var entry in entries)
            {
                if (entry?.Question == null || entry.Answer is not { Text: not null, CopyItems: not null, Sources: not null } answer ||
                    answer.CopyItems.Any(item => item?.Text == null || item.Label == null) ||
                    answer.Sources.Any(source => source?.Url == null || source.Title == null))
                    throw new InvalidDataException("随手搜历史记录不完整，原文件已保留。");
            }
            return entries;
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("随手搜历史文件已损坏，原文件已保留。", ex);
        }
    }

    private static string? ReadFileTextWithRetry(string path)
    {
        ReadOnlySpan<int> retryDelaysMs = [30, 60, 100, 150, 200];
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
            catch (IOException) when (attempt < retryDelaysMs.Length)
            {
                Thread.Sleep(retryDelaysMs[attempt]);
            }
        }
    }
}
