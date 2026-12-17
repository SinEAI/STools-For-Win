using System;
using System.IO;

namespace STools.Contracts;

/// <summary>显式实例化的应用数据路径集合，支持并行测试隔离与自定义数据目录。</summary>
public sealed record DataPaths(string SettingsDirectory, string LocalDataDirectory, string LogDirectory)
{
    public static string DefaultDataRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SinE", "STools");

    public static DataPaths Create(string? dataRoot = null)
    {
        var normalized = string.IsNullOrWhiteSpace(dataRoot) ? null : Path.GetFullPath(dataRoot.Trim());
        var root = normalized ?? DefaultDataRoot;
        var local = Ensure(root);
        var settings = Ensure(Path.Combine(local, "Settings"));
        var logs = Ensure(Path.Combine(local, "Logs"));
        return new DataPaths(settings, local, logs);
    }

    public string SubSettings(string folder) => Ensure(Path.Combine(SettingsDirectory, folder));
    public string SubLocal(string folder) => Ensure(Path.Combine(LocalDataDirectory, folder));

    private static string Ensure(string path)
    {
        Directory.CreateDirectory(path);
        return path;
    }
}

public static class AppPaths
{
    private static readonly object Gate = new();
    private static string? _explicitRoot;
    private static (string? Key, DataPaths Paths)? _cached;

    public static void Configure(string? dataRoot)
    {
        lock (Gate)
        {
            _explicitRoot = string.IsNullOrWhiteSpace(dataRoot) ? null : Path.GetFullPath(dataRoot.Trim());
            _cached = null;
        }
    }

    public static DataPaths Current
    {
        get
        {
            lock (Gate)
            {
                // _explicitRoot is written under Gate. Reading it outside the lock let a
                // concurrent Configure lose to a stale cache write.
                var envRoot = Environment.GetEnvironmentVariable("STOOLS_DATA_DIR");
                var effective = _explicitRoot ?? (string.IsNullOrWhiteSpace(envRoot) ? null : Path.GetFullPath(envRoot.Trim()));
                if (_cached is { } hit && string.Equals(hit.Key, effective, StringComparison.OrdinalIgnoreCase))
                    return hit.Paths;
                var created = DataPaths.Create(effective);
                _cached = (effective, created);
                return created;
            }
        }
    }

    public static string SettingsDirectory => Current.SettingsDirectory;
    public static string LocalDataDirectory => Current.LocalDataDirectory;
    public static string LogDirectory => Current.LogDirectory;

    public static bool UsesDefaultDataRoot
    {
        get
        {
            lock (Gate)
                return _explicitRoot == null && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("STOOLS_DATA_DIR"));
        }
    }
}
