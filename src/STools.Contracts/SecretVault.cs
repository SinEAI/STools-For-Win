using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace STools.Contracts;

/// <summary>统一封装当前 Windows 账户 DPAPI 加密保护，确保明文字节用后清零。</summary>
public sealed class SecretVault
{
    private readonly ModuleSettingsStore _store;
    private readonly object _lock = new();

    public SecretVault(string? directory = null)
    {
        _store = new ModuleSettingsStore("Secrets", directory);
    }

    private bool TryReadEntries(out Dictionary<string, string> entries) =>
        _store.Read(out entries, ContractsJson.Default.DictionaryStringString, copyCorruptFile: false) != SettingsReadStatus.Failed;

    private string? ReadEntry(string key)
    {
        lock (_lock)
        {
            if (!TryReadEntries(out var entries))
                throw new IOException("无法读取凭据库，请检查文件内容或访问权限后重试。");
            if (!entries.TryGetValue(key, out var raw)) return null;
            if (string.IsNullOrEmpty(raw)) throw new IOException("已保存的凭据为空。");
            return raw;
        }
    }

    public string? ReadString(string key, string purpose) =>
        ReadEntry(key) is { } raw ? UnprotectString(raw, purpose) : null;

    /// <summary>仅在密钥不存在时返回 null，禁止用新身份覆盖无法读取的旧身份。</summary>
    public byte[]? ReadBytes(string key, string purpose)
    {
        if (ReadEntry(key) is not { } raw) return null;
        return UnprotectBytes(raw, purpose) ?? throw new IOException("无法解密已保存的凭据，请检查当前 Windows 帐户。");
    }

    public bool WriteString(string key, string plaintext, string purpose) =>
        WriteEntry(key, ProtectString(plaintext, purpose));

    public bool WriteBytes(string key, ReadOnlySpan<byte> plaintext, string purpose) =>
        WriteEntry(key, ProtectBytes(plaintext, purpose));

    public bool TryAddBytes(string key, ReadOnlySpan<byte> plaintext, string purpose) =>
        WriteEntry(key, ProtectBytes(plaintext, purpose), onlyIfMissing: true);

    private bool WriteEntry(string key, string protectedValue, bool onlyIfMissing = false)
    {
        lock (_lock)
        {
            if (!TryReadEntries(out var entries) || (onlyIfMissing && entries.ContainsKey(key))) return false;
            entries[key] = protectedValue;
            return _store.TrySave(entries, ContractsJson.Default.DictionaryStringString);
        }
    }

    public bool Remove(string key)
    {
        lock (_lock)
        {
            if (!TryReadEntries(out var entries)) return false;
            return !entries.Remove(key) || _store.TrySave(entries, ContractsJson.Default.DictionaryStringString);
        }
    }

    public static string ProtectString(string plaintext, string purpose)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(plaintext);
        try { return ProtectBytes(bytes, purpose); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static string ProtectBytes(ReadOnlySpan<byte> plaintext, string purpose)
    {
        return Convert.ToBase64String(CurrentUserDataProtection.Protect(plaintext, Encoding.UTF8.GetBytes(purpose)));
    }

    public static string? UnprotectString(string ciphertextBase64, string purpose)
    {
        var bytes = UnprotectBytes(ciphertextBase64, purpose);
        if (bytes == null) return null;
        try { return Encoding.UTF8.GetString(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static byte[]? UnprotectBytes(string ciphertextBase64, string purpose)
    {
        try
        {
            var cipher = Convert.FromBase64String(ciphertextBase64);
            var entropy = Encoding.UTF8.GetBytes(purpose);
            return CurrentUserDataProtection.Unprotect(cipher, entropy);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}
