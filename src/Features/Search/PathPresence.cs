using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace STools.Features.Search
{
    /// <summary>
    /// Presence checks for search. Local metadata calls stay synchronous.
    /// UNC and remote drives are not probed on the caller thread: a black-holed
    /// share (for example 192.0.2.1) keeps File.Exists blocked well past 2.5s,
    /// which freezes empty-query recents and every keystroke that awaits a direct path.
    /// </summary>
    internal static class PathPresence
    {
        private const uint DriveUnknown = 0;
        private const uint DriveNoRoot = 1;
        private const uint DriveRemote = 4;
        private const int MaxProbes = 2;
        private const long CacheTtlMs = 60_000;

        private static readonly uint[] DriveTypes = new uint[26];
        private static readonly int[] DriveKnown = new int[26];
        private static readonly ConcurrentDictionary<string, Probe> RemoteCache =
            new ConcurrentDictionary<string, Probe>(StringComparer.OrdinalIgnoreCase);
        private static readonly ConcurrentDictionary<string, byte> Pending =
            new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private static int _inflight;

        internal readonly struct Probe
        {
            internal Probe(bool present, long ticks)
            {
                Present = present;
                Ticks = ticks;
            }

            internal bool Present { get; }
            internal long Ticks { get; }
        }

        internal static bool MayStall(string path)
        {
            if (IsUnc(path)) return true;
            return TryDriveType(path, out uint type) && type is DriveUnknown or DriveRemote;
        }

        /// <summary>
        /// False when the path is known missing. True when it exists, or when a remote
        /// probe has not finished yet (so a live share is not hidden behind an SMB timeout).
        /// </summary>
        internal static bool Exists(string path, bool directory)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (TryDriveType(path, out uint type) && type == DriveNoRoot) return false;
            if (!MayStall(path))
            {
                try { return directory ? Directory.Exists(path) : File.Exists(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    return false;
                }
            }

            if (RemoteCache.TryGetValue(path, out Probe hit) && Environment.TickCount64 - hit.Ticks < CacheTtlMs)
            {
                if (Environment.TickCount64 - hit.Ticks > CacheTtlMs / 2)
                    ScheduleProbe(path, directory);
                return hit.Present;
            }

            ScheduleProbe(path, directory);
            return !RemoteCache.TryGetValue(path, out hit) || hit.Present;
        }

        private static void ScheduleProbe(string path, bool directory)
        {
            if (!Pending.TryAdd(path, 0)) return;
            if (Interlocked.Increment(ref _inflight) > MaxProbes)
            {
                Interlocked.Decrement(ref _inflight);
                Pending.TryRemove(path, out _);
                return;
            }

            var thread = new Thread(() =>
            {
                bool present = false;
                try { present = directory ? Directory.Exists(path) : File.Exists(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    present = false;
                }
                finally
                {
                    RemoteCache[path] = new Probe(present, Environment.TickCount64);
                    Pending.TryRemove(path, out _);
                    Interlocked.Decrement(ref _inflight);
                }
            })
            {
                IsBackground = true,
                Name = "STools.PathPresence"
            };
            thread.Start();
        }

        private static bool IsUnc(string path) =>
            !string.IsNullOrEmpty(path) &&
            (path.StartsWith("\\\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal));

        private static bool TryDriveType(string path, out uint type)
        {
            type = DriveUnknown;
            if (string.IsNullOrEmpty(path) || path.Length < 2 || path[1] != ':' || !char.IsLetter(path[0]))
                return false;
            int index = char.ToUpperInvariant(path[0]) - 'A';
            if ((uint)index >= 26) return false;
            if (Volatile.Read(ref DriveKnown[index]) == 0)
            {
                uint probed = GetDriveTypeW(char.ToUpperInvariant(path[0]) + ":\\");
                DriveTypes[index] = probed;
                Volatile.Write(ref DriveKnown[index], 1);
            }
            type = DriveTypes[index];
            return true;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveTypeW(string root);
    }
}
