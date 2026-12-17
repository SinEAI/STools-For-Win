using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace STools.Features.Search;

// MFT records supply the names. The ordinary caller's token must independently open
// each directory for FILE_LIST_DIRECTORY. No directory enumeration is needed.
internal sealed class NtfsCallerScope
{
    private readonly Dictionary<ulong, (ulong Parent, string Name)> directories = new();
    private readonly SafeAccessTokenHandle caller;
    private readonly string volumeRoot;
    private readonly ulong rootId;
    private const uint DirectoryAttribute = 0x10, ReparseAttribute = 0x400;

    internal NtfsCallerScope(SafeAccessTokenHandle caller, string volumeRoot)
    {
        this.caller = caller;
        this.volumeRoot = volumeRoot;
        rootId = WindowsIdentity.RunImpersonated(caller, () => ReadListableDirectoryId(volumeRoot));
    }

    private static bool SafeName(string name) =>
        !String.IsNullOrEmpty(name) && name != "." && name != ".." && name.AsSpan().IndexOfAny(":\\/\0") < 0;

    // Cache only for this batch. Every new USN batch rechecks the chain, even if
    // the journal has not delivered a concurrent DACL change yet.
    private string VisibleDirectory(ulong id, Dictionary<ulong, string> checkedPaths)
    {
        if (rootId == 0) return null;
        if (checkedPaths.TryGetValue(id, out var result)) return result;
        var chain = new List<ulong>();
        ulong next = id;
        while (!checkedPaths.TryGetValue(next, out result))
        {
            if (!directories.TryGetValue(next, out var node) || chain.Count >= 512 || chain.Contains(next))
            {
                result = null;
                break;
            }
            chain.Add(next);
            next = node.Parent;
        }
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            ulong child = chain[i];
            if (result != null)
            {
                string path = Path.Combine(result, directories[child].Name);
                result = path.Length < 32767 && ReadListableDirectoryId(path) == child ? path : null;
            }
            checkedPaths[child] = result;
        }
        return result;
    }

    private Dictionary<ulong, string> StartBatch()
    {
        var paths = new Dictionary<ulong, string>();
        if (rootId != 0) paths[rootId] = ReadListableDirectoryId(volumeRoot) == rootId ? volumeRoot : null;
        return paths;
    }

    internal void FilterSnapshot(CompactMftSnapshot snapshot, CancellationToken cancellation)
    {
        directories.Clear();
        for (int i = 0; i < snapshot.ActiveCount; i++)
        {
            ref var e = ref snapshot.Entries[i];
            if ((e.Attributes & (DirectoryAttribute | ReparseAttribute)) != DirectoryAttribute || e.Id == rootId) continue;
            string name = Encoding.UTF8.GetString(snapshot.NameArena, e.NameOffset, e.NameByteLen);
            if (SafeName(name)) directories[e.Id] = (e.ParentId, name);
        }

        WindowsIdentity.RunImpersonated(caller, () =>
        {
            var checkedPaths = StartBatch();
            int count = 0;
            for (int i = 0; i < snapshot.ActiveCount; i++)
            {
                if ((i & 255) == 0) cancellation.ThrowIfCancellationRequested();
                ref var e = ref snapshot.Entries[i];
                if (((e.Id & 0x0000ffffffffffffUL) < 16 && e.Id != rootId) || (e.Attributes & ReparseAttribute) != 0) continue;
                ulong directoryId = (e.Attributes & DirectoryAttribute) != 0 ? e.Id : e.ParentId;
                if (VisibleDirectory(directoryId, checkedPaths) == null) continue;
                snapshot.Entries[count++] = e;
            }
            snapshot.ActiveCount = count;
            // The serializer writes only selected entry slices, never the original name arena.
        });
    }

    internal List<NtfsEntryChange> FilterChanges(List<NtfsEntryChange> changes, CancellationToken cancellation)
    {
        return WindowsIdentity.RunImpersonated(caller, () =>
        {
            var checkedPaths = StartBatch();
            var allowed = new List<NtfsEntryChange>();
            foreach (var change in changes)
            {
                cancellation.ThrowIfCancellationRequested();
                var e = change.Entry;
                if ((e.Id & 0x0000ffffffffffffUL) < 16) continue;
                bool directory = (e.Attributes & DirectoryAttribute) != 0;
                bool hadDirectory = directory && directories.ContainsKey(e.Id);
                if (directory && change.Deleted) directories.Remove(e.Id);
                if (directory && !change.Deleted && SafeName(e.Name) && (e.Attributes & ReparseAttribute) == 0)
                    directories[e.Id] = (e.ParentId, e.Name);
                else if (directory && !change.Deleted)
                    directories.Remove(e.Id);
                checkedPaths.Remove(e.Id);
                if (VisibleDirectory(e.ParentId, checkedPaths) == null)
                {
                    if (hadDirectory)
                    {
                        directories.Remove(e.Id);
                        allowed.Add(new NtfsEntryChange { Deleted = true, Entry = new NtfsEntry { Id = e.Id } });
                    }
                    continue;
                }
                if (change.Deleted)
                {
                    // Tombstones need only an ID. Never put a historical/deleted name on the wire.
                    allowed.Add(new NtfsEntryChange { Deleted = true, Entry = new NtfsEntry { Id = e.Id } });
                }
                else if ((e.Attributes & ReparseAttribute) == 0 && SafeName(e.Name) &&
                    (!directory || VisibleDirectory(e.Id, checkedPaths) != null))
                {
                    allowed.Add(change);
                }
                else if (hadDirectory)
                {
                    directories.Remove(e.Id);
                    allowed.Add(new NtfsEntryChange { Deleted = true, Entry = new NtfsEntry { Id = e.Id } });
                }
            }
            return allowed;
        });
    }

    internal static ulong ReadListableDirectoryId(string path)
    {
        using var h = CreateFileW(path, 1 | 0x80 /* LIST_DIRECTORY | READ_ATTRIBUTES */, 7, 0, 3,
            0x02000000 | 0x00200000 /* BACKUP_SEMANTICS | OPEN_REPARSE_POINT */, 0);
        if (h.IsInvalid || !GetFileInformationByHandle(h, out var info) ||
            (info.Attributes & (DirectoryAttribute | ReparseAttribute)) != DirectoryAttribute) return 0;
        return ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME Created, Accessed, Written;
        public uint Serial, SizeHigh, SizeLow, Links, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);
}
