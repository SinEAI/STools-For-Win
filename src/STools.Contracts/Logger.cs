using System;
using System.Globalization;
using System.IO;

namespace STools.Contracts;

/// <summary>按天滚动的简单文件日志：%LOCALAPPDATA%\SinE\STools\Logs\stools-yyyyMMdd.log 。</summary>
public sealed class Logger
{
    private const int RetentionDays = 14;
    private static readonly object FileLock = new();
    private static int _lastPruneDay = -1;

    private static int _errorCount;
    public static int ErrorCount => System.Threading.Volatile.Read(ref _errorCount);

    private readonly string _category;

    private Logger(string category) => _category = category;

    public static Logger For(string category) => new(category);

    public void Info(string message) => Write("INFO", message, null);

    public void Warn(string message, Exception? ex = null) => Write("WARN", message, ex);

    public void Error(string message, Exception? ex = null)
    {
        System.Threading.Interlocked.Increment(ref _errorCount);
        Write("ERROR", message, ex);
    }

    private void Write(string level, string message, Exception? ex)
    {
        var now = DateTime.Now;
        var line = $"{now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture)} [{level}] [{_category}] {message}";
        if (ex != null)
        {
            line += Environment.NewLine + ex;
        }

        System.Diagnostics.Debug.WriteLine(line);
        try
        {
            lock (FileLock)
            {
                string logDir = AppPaths.LogDirectory;
                int dayKey = now.Year * 1000 + now.DayOfYear;
                if (_lastPruneDay != dayKey)
                {
                    _lastPruneDay = dayKey;
                    PruneOldLogsLocked(logDir, now.AddDays(-RetentionDays));
                }
                File.AppendAllText(
                    Path.Combine(logDir, $"stools-{now:yyyyMMdd}.log"),
                    line + Environment.NewLine);
            }
        }
        catch
        {
            // 日志写入失败不应影响功能
        }
    }

    private static void PruneOldLogsLocked(string logDir, DateTime cutoff)
    {
        try
        {
            if (!Directory.Exists(logDir)) return;
            foreach (string file in Directory.EnumerateFiles(logDir, "stools-*.log"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                        File.Delete(file);
                }
                catch { }
            }
        }
        catch { }
    }
}
