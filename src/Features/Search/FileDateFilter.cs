using System;
using System.IO;

namespace STools.Features.Search;

public readonly record struct FileDateFilter(long FromUtc, long UntilUtc, bool Modified)
{
    internal bool Active => UntilUtc > FromUtc;
    internal bool Includes(string path, long opened)
    {
        if (!Active) return true;
        long ticks = opened;
        if (Modified)
        {
            // GetLastWriteTimeUtc on an unreachable share blocks for the SMB timeout.
            if (PathPresence.MayStall(path)) return false;
            try { ticks = File.GetLastWriteTimeUtc(path).Ticks; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
        }
        return ticks >= FromUtc && ticks < UntilUtc;
    }

    internal static bool TryParse(string text, out string subject, out FileDateFilter filter)
    {
        subject = text;
        filter = default;
        if (text.Length < 5) return false;
        var today = DateTime.Today;
        var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
        var start = text[..2] switch { "昨天" => today.AddDays(-1), "今天" => today, "上周" => monday.AddDays(-7), "本周" => monday, _ => default };
        if (start == default) return false;
        foreach (var verb in Verbs)
        {
            if (!text.AsSpan(2).StartsWith(verb.Text, StringComparison.Ordinal)) continue;
            subject = text[(2 + verb.Text.Length)..].Trim();
            if (subject.Length == 0) return false;
            int days = text[1] == '周' ? 7 : 1;
            filter = new(start.ToUniversalTime().Ticks, start.AddDays(days).ToUniversalTime().Ticks, verb.Modified);
            return true;
        }
        return false;
    }

    private static readonly (string Text, bool Modified)[] Verbs =
        [("打开过的", false), ("打开的", false), ("修改过的", true), ("修改的", true), ("改过的", true)];
}
