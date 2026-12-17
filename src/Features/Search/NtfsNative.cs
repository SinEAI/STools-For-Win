using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace STools.Features.Search
{
    public sealed class NtfsEntry
    {
        public ulong Id, ParentId;
        public string Name;
        public uint Attributes;
    }

    public sealed class NtfsEntryChange
    {
        public NtfsEntry Entry;
        public bool Deleted;
    }

    public sealed class NtfsVolumeSnapshot
    {
        public string Root, VolumeId;
        public ulong JournalId;
        public long NextUsn;
        public List<NtfsEntry> Entries;
        public string Warning;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    internal struct CompactMftEntry
    {
        public ulong Id;
        public ulong ParentId;
        public int NameOffset;
        public ushort NameByteLen;
        public uint Attributes;
        public bool Deleted;
    }

    internal sealed class CompactMftSnapshot
    {
        public string Root, VolumeId, Warning;
        public ulong JournalId;
        public long NextUsn;
        public CompactMftEntry[] Entries;
        public int ActiveCount;
        public byte[] NameArena;
    }

    /// <summary>The caller must discard its old cursor and obtain a new snapshot or fall back.</summary>
    public sealed class NtfsJournalResetException : IOException
    {
        public NtfsJournalResetException(string message) : base(message) { }
        public NtfsJournalResetException(string message, Exception inner) : base(message, inner) { }
    }

    /// <summary>
    /// NTFS metadata access via an already elevated broker.
    /// All MFT/USN scans are read-only, except that QueryOrActivateJournal initializes a standard
    /// Windows USN change journal (32 MiB max / 8 MiB allocation delta) once via FSCTL_CREATE_USN_JOURNAL
    /// when a volume reports ERROR_JOURNAL_NOT_ACTIVE (1179). No raw-sector reads, privilege changes,
    /// or file data writes occur here.
    /// API contracts: FSCTL_CREATE_USN_JOURNAL, FSCTL_ENUM_USN_DATA, FSCTL_READ_USN_JOURNAL, USN_RECORD_V2 on Microsoft Learn.
    /// </summary>
    public static class NtfsNative
    {
        private const uint CreateJournal = 0x000900e7;
        private const uint QueryJournal = 0x000900f4;
        private const uint EnumUsnData = 0x000900b3;
        private const uint ReadJournal = 0x000900bb;
        private const uint FileCreate = 0x00000100;
        private const uint FileDelete = 0x00000200;
        private const uint RenameOld = 0x00001000;
        private const uint RenameNew = 0x00002000;
        private const uint SecurityChange = 0x800, ReparseChange = 0x100000;
        private const uint ChangeReasons = FileCreate | FileDelete | RenameNew;
        private const int BufferSize = 1024 * 1024;
        private static readonly UnicodeEncoding StrictUnicode = new UnicodeEncoding(false, false, true);

        public sealed class PowerMonitor : IDisposable
        {
            private readonly Dictionary<string,SafeFileHandle> handles=new Dictionary<string,SafeFileHandle>(StringComparer.OrdinalIgnoreCase);
            public void Reset(IEnumerable<string> roots)
            {
                Dispose();
                foreach(string root in roots)
                {
                    // Zero-access device handles: no directory enumeration or file reads.
                    var handle=CreateFile("\\\\.\\"+NormalizeRoot(root).Substring(0,2),0,7,IntPtr.Zero,3,0,IntPtr.Zero);
                    if(handle.IsInvalid)handle.Dispose();else handles[root]=handle;
                }
            }
            public bool IsAwake(string root)
            {
                SafeFileHandle handle;bool on;
                // Unknown power state is conservatively deferred while hidden.
                return handles.TryGetValue(root,out handle) && GetDevicePowerState(handle,out on) && on;
            }
            public void Dispose() { foreach(var handle in handles.Values)handle.Dispose();handles.Clear(); }
        }

        public static NtfsVolumeSnapshot ReadSnapshot(string root, CancellationToken token)
        {
            string normalized = NormalizeRoot(root);
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try { return ReadSnapshotOnce(normalized, token); }
                catch (NtfsJournalResetException)
                {
                    if (attempt != 0) throw;
                    // One fresh attempt is sufficient; never spin while a journal is being deleted.
                }
            }
        }

        internal static CompactMftSnapshot ReadCompactSnapshot(string root, CancellationToken token)
        {
            string normalized = NormalizeRoot(root);
            for (int attempt = 0; ; attempt++)
            {
                token.ThrowIfCancellationRequested();
                try { return ReadCompactSnapshotOnce(normalized, token); }
                catch (NtfsJournalResetException)
                {
                    if (attempt != 0) throw;
                }
            }
        }

        private static CompactMftSnapshot ReadCompactSnapshotOnce(string root, CancellationToken token)
        {
            using (Volume volume = OpenVolume(root, token))
            {
                JournalState before = QueryOrActivateJournal(volume, token);
                var idToSlot = new Dictionary<ulong, int>(65536);
                var entries = new CompactMftEntry[65536];
                int slotCount = 0;
                byte[] nameArena = new byte[1024 * 1024];
                int nameLenTotal = 0;

                void AppendUtf8(ReadOnlySpan<byte> utf8, out int offset, out ushort byteLen)
                {
                    if (utf8.Length > 65535) throw new InvalidDataException("NTFS 文本过长。");
                    if ((long)nameLenTotal + utf8.Length > Int32.MaxValue) throw new InvalidDataException("NTFS 文件名缓冲区溢出。");
                    if (nameLenTotal + utf8.Length > nameArena.Length)
                    {
                        long next = Math.Min((long)Int32.MaxValue, Math.Max((long)nameArena.Length * 2, (long)nameLenTotal + utf8.Length));
                        Array.Resize(ref nameArena, (int)next);
                    }
                    offset = nameLenTotal;
                    byteLen = (ushort)utf8.Length;
                    utf8.CopyTo(nameArena.AsSpan(offset));
                    nameLenTotal += utf8.Length;
                }

                void Upsert(ulong fileId, ulong parentId, uint attributes, ReadOnlySpan<byte> utf8Name)
                {
                    AppendUtf8(utf8Name, out int off, out ushort blen);
                    if (idToSlot.TryGetValue(fileId, out int idx))
                    {
                        entries[idx].ParentId = parentId;
                        entries[idx].Attributes = attributes;
                        entries[idx].NameOffset = off;
                        entries[idx].NameByteLen = blen;
                        entries[idx].Deleted = false;
                        return;
                    }
                    if (slotCount >= entries.Length)
                        Array.Resize(ref entries, entries.Length * 2);
                    idToSlot[fileId] = slotCount;
                    entries[slotCount++] = new CompactMftEntry
                    {
                        Id = fileId,
                        ParentId = parentId,
                        NameOffset = off,
                        NameByteLen = blen,
                        Attributes = attributes,
                        Deleted = false
                    };
                }

                byte[] input = new byte[24]; // MFT_ENUM_DATA_V0
                byte[] output = new byte[BufferSize];
                byte[] utf8Scratch = new byte[2048];
                char[] charScratch = new char[1024];
                WriteInt64(input, 8, 0);
                WriteInt64(input, 16, Int64.MaxValue);
                ulong cursor = 0;

                for (;;)
                {
                    token.ThrowIfCancellationRequested();
                    WriteUInt64(input, 0, cursor);
                    int returned;
                    bool success = DeviceIoControl(volume.Handle, EnumUsnData, input, input.Length, output, output.Length, out returned, IntPtr.Zero);
                    if (!success)
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error == 38) break;
                        ThrowNative("枚举 NTFS 文件记录", error);
                    }
                    if (returned < 8 || returned > output.Length)
                        throw new InvalidDataException("NTFS 返回的缓冲区长度无效。");

                    int offset = 8;
                    int parsedInChunk = 0;
                    while (offset < returned)
                    {
                        if ((parsedInChunk++ & 255) == 0) token.ThrowIfCancellationRequested();
                        int remaining = returned - offset;
                        if (remaining < 8) throw new InvalidDataException("NTFS 日志记录头被截断。");
                        uint size = BitConverter.ToUInt32(output, offset);
                        if (size < 8 || size > (uint)remaining || (size & 7) != 0)
                            throw new InvalidDataException("NTFS 日志记录长度越界或未对齐。");
                        ushort major = BitConverter.ToUInt16(output, offset + 4);
                        ulong fileId, parentId;
                        long usn;
                        uint attributes;
                        ushort nameLength, nameOffset;
                        int minHeaderSize;

                        if (major == 2)
                        {
                            minHeaderSize = 60;
                            if (size < minHeaderSize) throw new InvalidDataException("NTFS V2 记录被截断。");
                            fileId = BitConverter.ToUInt64(output, offset + 8);
                            parentId = BitConverter.ToUInt64(output, offset + 16);
                            usn = BitConverter.ToInt64(output, offset + 24);
                            attributes = BitConverter.ToUInt32(output, offset + 52);
                            nameLength = BitConverter.ToUInt16(output, offset + 56);
                            nameOffset = BitConverter.ToUInt16(output, offset + 58);
                        }
                        else if (major == 3)
                        {
                            minHeaderSize = 76;
                            if (size < minHeaderSize) throw new InvalidDataException("NTFS V3 记录被截断。");
                            if (BitConverter.ToUInt64(output, offset + 16) != 0 || BitConverter.ToUInt64(output, offset + 32) != 0)
                                throw new NotSupportedException("此卷使用 128 位扩展文件标识，暂不支持快速索引。");
                            fileId = BitConverter.ToUInt64(output, offset + 8);
                            parentId = BitConverter.ToUInt64(output, offset + 24);
                            usn = BitConverter.ToInt64(output, offset + 40);
                            attributes = BitConverter.ToUInt32(output, offset + 68);
                            nameLength = BitConverter.ToUInt16(output, offset + 72);
                            nameOffset = BitConverter.ToUInt16(output, offset + 74);
                        }
                        else
                        {
                            throw new NotSupportedException("此卷返回 USN_RECORD_V" + major + "；当前快速索引仅支持 NTFS V2/V3 记录。");
                        }

                        if (nameLength == 0 || (nameLength & 1) != 0 || nameOffset < minHeaderSize || (nameOffset & 1) != 0 ||
                            (uint)nameOffset + nameLength > size)
                            throw new InvalidDataException("NTFS 文件名长度或偏移量无效。");
                        if (usn < 0) throw new InvalidDataException("NTFS 记录包含负 USN。");

                        int charCount = nameLength >> 1;
                        if (charCount > charScratch.Length) charScratch = new char[Math.Max(charCount, charScratch.Length * 2)];
                        int decodedChars;
                        try { decodedChars = StrictUnicode.GetChars(output, offset + nameOffset, nameLength, charScratch, 0); }
                        catch (DecoderFallbackException ex) { throw new InvalidDataException("NTFS 文件名不是有效的 UTF-16。", ex); }
                        if (decodedChars == 2 && charScratch[0] == '.' && charScratch[1] == '.')
                            throw new InvalidDataException("NTFS 记录包含无效的名称组成部分。");
                        for (int c = 0; c < decodedChars; c++)
                        {
                            char ch = charScratch[c];
                            if (ch == '\0' || ch == '\\' || ch == '/')
                                throw new InvalidDataException("NTFS 记录包含无效的名称组成部分。");
                        }

                        int maxUtf8 = Encoding.UTF8.GetMaxByteCount(decodedChars);
                        if (maxUtf8 > utf8Scratch.Length) utf8Scratch = new byte[Math.Max(maxUtf8, utf8Scratch.Length * 2)];
                        int utf8Len = Encoding.UTF8.GetBytes(charScratch, 0, decodedChars, utf8Scratch, 0);
                        Upsert(fileId, parentId, attributes, utf8Scratch.AsSpan(0, utf8Len));
                        offset += (int)size;
                    }

                    ulong next = BitConverter.ToUInt64(output, 0);
                    if (next <= cursor) throw new InvalidDataException("NTFS 枚举游标没有前进。");
                    cursor = next;
                }

                long nextUsn = before.Next;
                List<NtfsEntryChange> changes = ReadChangesOnVolume(volume, before.Id, ref nextUsn, token);
                foreach (NtfsEntryChange change in changes)
                {
                    token.ThrowIfCancellationRequested();
                    if (change.Deleted)
                    {
                        if (idToSlot.TryGetValue(change.Entry.Id, out int idx))
                            entries[idx].Deleted = true;
                    }
                    else
                    {
                        string cname = change.Entry.Name ?? String.Empty;
                        int maxUtf8 = Encoding.UTF8.GetMaxByteCount(cname.Length);
                        if (maxUtf8 > utf8Scratch.Length) utf8Scratch = new byte[Math.Max(maxUtf8, utf8Scratch.Length * 2)];
                        int utf8Len = Encoding.UTF8.GetBytes(cname, 0, cname.Length, utf8Scratch, 0);
                        Upsert(change.Entry.Id, change.Entry.ParentId, change.Entry.Attributes, utf8Scratch.AsSpan(0, utf8Len));
                    }
                }
                idToSlot = null;

                int activeCount = 0;
                for (int i = 0; i < slotCount; i++)
                {
                    if (!entries[i].Deleted)
                    {
                        if (activeCount != i) entries[activeCount] = entries[i];
                        activeCount++;
                    }
                }
                if (activeCount < entries.Length) Array.Resize(ref entries, activeCount);
                if (nameLenTotal < nameArena.Length) Array.Resize(ref nameArena, nameLenTotal);

                token.ThrowIfCancellationRequested();
                return new CompactMftSnapshot
                {
                    Root = root,
                    VolumeId = volume.Identity,
                    JournalId = before.Id,
                    NextUsn = nextUsn,
                    Entries = entries,
                    ActiveCount = activeCount,
                    NameArena = nameArena,
                    Warning = "NTFS 快速索引按文件 ID 保留一个名称；同一文件的其他硬链接名称可能不显示，硬链接变更需重新扫描。当前搜索跳过重解析点本身及其子路径，不跟随其目标。"
                };
            }
        }

        private static NtfsVolumeSnapshot ReadSnapshotOnce(string root, CancellationToken token)
        {
            using (Volume volume = OpenVolume(root, token))
            {
                JournalState before = QueryOrActivateJournal(volume, token);
                Dictionary<ulong, NtfsEntry> entries = new Dictionary<ulong, NtfsEntry>();
                byte[] input = new byte[24]; // MFT_ENUM_DATA_V0
                byte[] output = new byte[BufferSize];
                WriteInt64(input, 8, 0);
                // Do not cap at before.NextUsn: a mere content write during enumeration would
                // otherwise omit an existing file, which a name-only replay could not restore.
                WriteInt64(input, 16, Int64.MaxValue);
                ulong cursor = 0;
                for (;;)
                {
                    token.ThrowIfCancellationRequested();
                    WriteUInt64(input, 0, cursor);
                    int returned;
                    bool success = DeviceIoControl(volume.Handle, EnumUsnData, input, input.Length, output, output.Length, out returned, IntPtr.Zero);
                    if (!success)
                    {
                        int error = Marshal.GetLastWin32Error();
                        if (error == 38) break; // ERROR_HANDLE_EOF is the documented MFT enumeration end.
                        ThrowNative("枚举 NTFS 文件记录", error);
                    }
                    List<UsnRecord> records = ParseRecords(output, returned, token);
                    ulong next = BitConverter.ToUInt64(output, 0);
                    if (next <= cursor) throw new InvalidDataException("NTFS 枚举游标没有前进。");
                    foreach (UsnRecord record in records) entries[record.Entry.Id] = record.Entry;
                    cursor = next;
                }

                // Replay in journal order to reconcile files created, renamed, moved or deleted
                // while the MFT was being enumerated. Capture one end rather than chasing writes.
                long nextUsn = before.Next;
                List<NtfsEntryChange> changes = ReadChangesOnVolume(volume, before.Id, ref nextUsn, token);
                foreach (NtfsEntryChange change in changes)
                {
                    token.ThrowIfCancellationRequested();
                    if (change.Deleted) entries.Remove(change.Entry.Id);
                    else entries[change.Entry.Id] = change.Entry;
                }
                token.ThrowIfCancellationRequested();
                return new NtfsVolumeSnapshot {
                    Root = root, VolumeId = volume.Identity, JournalId = before.Id, NextUsn = nextUsn,
                    Entries = new List<NtfsEntry>(entries.Values),
                    Warning = "NTFS 快速索引按文件 ID 保留一个名称；同一文件的其他硬链接名称可能不显示，硬链接变更需重新扫描。当前搜索跳过重解析点本身及其子路径，不跟随其目标。"
                };
            }
        }

        public static List<NtfsEntryChange> ReadChanges(string root, string expectedVolumeId, ulong journalId,
            ref long nextUsn, CancellationToken token, bool filterForCaller = false)
        {
            if (String.IsNullOrWhiteSpace(expectedVolumeId)) throw new ArgumentException("缺少卷标识。", "expectedVolumeId");
            using (Volume volume = OpenVolume(NormalizeRoot(root), token))
            {
                if (!String.Equals(expectedVolumeId, volume.Identity, StringComparison.OrdinalIgnoreCase))
                    throw new NtfsJournalResetException("驱动器对应的卷已改变，需要重建索引。");
                return ReadChangesOnVolume(volume, journalId, ref nextUsn, token, filterForCaller);
            }
        }

        private static List<NtfsEntryChange> ReadChangesOnVolume(Volume volume, ulong journalId,
            ref long nextUsn, CancellationToken token, bool filterForCaller = false)
        {
            long original = nextUsn;
            JournalState initial = Query(volume.Handle, token);
            ValidateJournal(initial, journalId, original);
            long end = initial.Next;
            long cursor = original;
            List<NtfsEntryChange> changes = new List<NtfsEntryChange>();
            byte[] input = new byte[40]; // READ_USN_JOURNAL_DATA_V0; close/timeout/bytes-to-wait all zero.
            byte[] output = new byte[BufferSize];
            WriteUInt32(input, 8, filterForCaller ? ChangeReasons | RenameOld | SecurityChange | ReparseChange : ChangeReasons);
            WriteUInt64(input, 32, journalId);
            while (cursor < end)
            {
                token.ThrowIfCancellationRequested();
                WriteInt64(input, 0, cursor);
                int returned;
                if (!DeviceIoControl(volume.Handle, ReadJournal, input, input.Length, output, output.Length, out returned, IntPtr.Zero))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (error == 87)
                    {
                        // A journal-ID mismatch can be surfaced as INVALID_PARAMETER by NTFS.
                        ValidateJournal(Query(volume.Handle, token), journalId, original);
                    }
                    ThrowNative("读取 NTFS 变更日志", error);
                }
                List<UsnRecord> records = ParseRecords(output, returned, token);
                long continuation = BitConverter.ToInt64(output, 0);
                if (continuation <= cursor)
                    throw new NtfsJournalResetException("NTFS 日志在预期末尾之前停止，需重新读取快照。");
                AppendChanges(records, cursor, end, changes, filterForCaller);
                cursor = Math.Min(continuation, end);
            }
            // Check again before committing the caller's cursor, including a drive-letter remap.
            ValidateJournal(Query(volume.Handle, token), journalId, original);
            if (!String.Equals(GetVolumeGuid(volume.Root), volume.Guid, StringComparison.OrdinalIgnoreCase))
                throw new NtfsJournalResetException("读取期间驱动器对应的卷已改变。");
            token.ThrowIfCancellationRequested();
            nextUsn = end;
            return changes;
        }

        internal sealed class UsnRecord
        {
            internal NtfsEntry Entry;
            internal long Usn;
            internal uint Reason;
        }

        /// <summary>Parses either IOCTL output format, both of which begin with an 8-byte cursor.</summary>
        internal static List<UsnRecord> ParseRecords(byte[] buffer, int bytesReturned, CancellationToken token)
        {
            if (buffer == null || bytesReturned < 8 || bytesReturned > buffer.Length)
                throw new InvalidDataException("NTFS 返回的缓冲区长度无效。");
            List<UsnRecord> records = new List<UsnRecord>();
            int offset = 8;
            while (offset < bytesReturned)
            {
                if ((records.Count & 255) == 0) token.ThrowIfCancellationRequested();
                int remaining = bytesReturned - offset;
                if (remaining < 8) throw new InvalidDataException("NTFS 日志记录头被截断。");
                uint size = BitConverter.ToUInt32(buffer, offset);
                if (size < 8 || size > (uint)remaining || (size & 7) != 0)
                    throw new InvalidDataException("NTFS 日志记录长度越界或未对齐。");
                ushort major = BitConverter.ToUInt16(buffer, offset + 4);
                ulong fileId, parentId;
                long usn;
                uint reason, attributes;
                ushort nameLength, nameOffset;
                int minHeaderSize;

                if (major == 2)
                {
                    minHeaderSize = 60;
                    if (size < minHeaderSize) throw new InvalidDataException("NTFS V2 记录被截断。");
                    fileId = BitConverter.ToUInt64(buffer, offset + 8);
                    parentId = BitConverter.ToUInt64(buffer, offset + 16);
                    usn = BitConverter.ToInt64(buffer, offset + 24);
                    reason = BitConverter.ToUInt32(buffer, offset + 40);
                    attributes = BitConverter.ToUInt32(buffer, offset + 52);
                    nameLength = BitConverter.ToUInt16(buffer, offset + 56);
                    nameOffset = BitConverter.ToUInt16(buffer, offset + 58);
                }
                else if (major == 3)
                {
                    minHeaderSize = 76;
                    if (size < minHeaderSize) throw new InvalidDataException("NTFS V3 记录被截断。");
                    if (BitConverter.ToUInt64(buffer, offset + 16) != 0 || BitConverter.ToUInt64(buffer, offset + 32) != 0)
                        throw new NotSupportedException("此卷使用 128 位扩展文件标识，暂不支持快速索引。");
                    fileId = BitConverter.ToUInt64(buffer, offset + 8);
                    parentId = BitConverter.ToUInt64(buffer, offset + 24);
                    usn = BitConverter.ToInt64(buffer, offset + 40);
                    reason = BitConverter.ToUInt32(buffer, offset + 56);
                    attributes = BitConverter.ToUInt32(buffer, offset + 68);
                    nameLength = BitConverter.ToUInt16(buffer, offset + 72);
                    nameOffset = BitConverter.ToUInt16(buffer, offset + 74);
                }
                else
                {
                    throw new NotSupportedException("此卷返回 USN_RECORD_V" + major + "；当前快速索引仅支持 NTFS V2/V3 记录。");
                }

                if (nameLength == 0 || (nameLength & 1) != 0 || nameOffset < minHeaderSize || (nameOffset & 1) != 0 ||
                    (uint)nameOffset + nameLength > size)
                    throw new InvalidDataException("NTFS 文件名长度或偏移量无效。");
                string name;
                try { name = StrictUnicode.GetString(buffer, offset + nameOffset, nameLength); }
                catch (DecoderFallbackException ex) { throw new InvalidDataException("NTFS 文件名不是有效的 UTF-16。", ex); }
                if (name.IndexOf('\0') >= 0 || name.IndexOf('\\') >= 0 || name.IndexOf('/') >= 0 || name == "..")
                    throw new InvalidDataException("NTFS 记录包含无效的名称组成部分。");
                if (usn < 0) throw new InvalidDataException("NTFS 记录包含负 USN。");
                records.Add(new UsnRecord {
                    Entry = new NtfsEntry {
                        Id = fileId, ParentId = parentId,
                        Name = name, Attributes = attributes
                    },
                    Usn = usn, Reason = reason
                });
                offset += (int)size;
            }
            token.ThrowIfCancellationRequested();
            return records;
        }

        internal static void AppendChanges(List<UsnRecord> records, long start, long end, List<NtfsEntryChange> changes, bool filterForCaller = false)
        {
            long previous = start;
            foreach (UsnRecord record in records)
            {
                if (record.Usn < previous) throw new InvalidDataException("NTFS 日志记录未按 USN 排序。");
                previous = record.Usn;
                if (record.Usn >= end) continue;
                if (filterForCaller && (record.Entry.Attributes & 0x10) != 0 &&
                    (record.Reason & (SecurityChange | ReparseChange)) != 0)
                    throw new NtfsJournalResetException("目录权限或层级已变化，正在重新验证索引。");
                // Deletion wins when a close record accumulates several reason bits.
                bool deleted = (record.Reason & FileDelete) != 0 ||
                    (filterForCaller && (record.Reason & RenameOld) != 0 && (record.Reason & RenameNew) == 0);
                if (!deleted)
                {
                    if ((record.Reason & RenameOld) != 0 && (record.Reason & RenameNew) == 0) continue;
                    if ((record.Reason & (FileCreate | RenameNew)) == 0) continue;
                }
                changes.Add(new NtfsEntryChange { Entry = record.Entry, Deleted = deleted });
            }
        }

        private sealed class JournalState
        {
            internal ulong Id;
            internal long First, Next, Lowest;
        }

        /// <summary>新建数据盘（如 D:/E:）在 Windows 下可能尚未初始化 USN 日志（ERROR_JOURNAL_NOT_ACTIVE / 1179）；仅在此状态下按系统标准（32 MiB 上限 / 8 MiB 步进）单次初始化 USN 日志后再只读查询。</summary>
        private static JournalState QueryOrActivateJournal(Volume volume, CancellationToken token)
        {
            byte[] data = new byte[128];
            int returned;
            if (!DeviceIoControl(volume.Handle, QueryJournal, null, 0, data, data.Length, out returned, IntPtr.Zero))
            {
                int error = Marshal.GetLastWin32Error();
                if (error == 1179 /* ERROR_JOURNAL_NOT_ACTIVE */)
                {
                    TryActivateUsnJournal(volume.Guid);
                    return Query(volume.Handle, token);
                }
                ThrowNative("查询 NTFS 变更日志", error);
            }
            return ParseJournalState(data, returned);
        }

        private static void TryActivateUsnJournal(string volumeGuid)
        {
            using (SafeFileHandle rw = CreateFile(volumeGuid.TrimEnd('\\'), 0x80000000u | 0x40000000u, 1 | 2 | 4, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (rw.IsInvalid) return;
                byte[] createData = new byte[16]; // CREATE_USN_JOURNAL_DATA: MaximumSize = 32 MB, AllocationDelta = 8 MB
                WriteUInt64(createData, 0, 32UL * 1024 * 1024);
                WriteUInt64(createData, 8, 8UL * 1024 * 1024);
                int ignored;
                DeviceIoControl(rw, CreateJournal, createData, createData.Length, null, 0, out ignored, IntPtr.Zero);
            }
        }

        private static JournalState Query(SafeFileHandle handle, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            byte[] data = new byte[128];
            int returned;
            if (!DeviceIoControl(handle, QueryJournal, null, 0, data, data.Length, out returned, IntPtr.Zero))
                ThrowNative("查询 NTFS 变更日志", Marshal.GetLastWin32Error());
            return ParseJournalState(data, returned);
        }

        private static JournalState ParseJournalState(byte[] data, int returned)
        {
            if (returned < 56 || returned > data.Length) throw new InvalidDataException("NTFS 日志状态被截断。");
            JournalState state = new JournalState {
                Id = BitConverter.ToUInt64(data, 0), First = BitConverter.ToInt64(data, 8),
                Next = BitConverter.ToInt64(data, 16), Lowest = BitConverter.ToInt64(data, 24)
            };
            if (state.First < 0 || state.Next < 0 || state.Lowest < 0 || state.First > state.Next || state.Lowest > state.Next)
                throw new InvalidDataException("NTFS 日志范围无效。");
            return state;
        }

        private static void ValidateJournal(JournalState state, ulong expectedId, long cursor)
        {
            if (state.Id != expectedId) throw new NtfsJournalResetException("NTFS 变更日志已被替换，需要重建索引。");
            if (cursor < Math.Max(state.First, state.Lowest)) throw new NtfsJournalResetException("所需的 NTFS 变更日志已被裁剪，需要重建索引。");
            if (cursor < 0 || cursor > state.Next) throw new NtfsJournalResetException("NTFS 日志游标超出当前范围，需要重建索引。");
        }

        private sealed class Volume : IDisposable
        {
            internal SafeFileHandle Handle;
            internal string Root, Guid, Identity;
            public void Dispose() { if (Handle != null) Handle.Dispose(); }
        }

        private static Volume OpenVolume(string root, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            uint type = GetDriveType(root);
            if (type != 2 && type != 3) throw new NotSupportedException("NTFS 快速索引仅支持就绪的本地固定或可移动磁盘。");
            string guid = GetVolumeGuid(root);
            // Open the GUID rather than the drive letter so a remount cannot silently retarget I/O.
            SafeFileHandle handle = CreateFile(guid.TrimEnd('\\'), 0x80000000, 1 | 2 | 4, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                int error = Marshal.GetLastWin32Error(); handle.Dispose();
                ThrowNative("以只读方式打开 NTFS 卷", error);
            }
            try
            {
                uint serial, maxName, flags;
                StringBuilder fileSystem = new StringBuilder(32);
                if (!GetVolumeInformationByHandle(handle, null, 0, out serial, out maxName, out flags, fileSystem, fileSystem.Capacity))
                    ThrowNative("读取卷标识", Marshal.GetLastWin32Error());
                if (!String.Equals(fileSystem.ToString(), "NTFS", StringComparison.OrdinalIgnoreCase))
                    throw new NotSupportedException("卷 " + root + " 不是 NTFS。");
                token.ThrowIfCancellationRequested();
                return new Volume { Handle = handle, Root = root, Guid = guid, Identity = guid.ToUpperInvariant() + "|" + serial.ToString("X8", CultureInfo.InvariantCulture) };
            }
            catch { handle.Dispose(); throw; }
        }

        private static string NormalizeRoot(string root)
        {
            if (String.IsNullOrWhiteSpace(root)) throw new ArgumentException("磁盘根目录为空。", "root");
            string text = root.Trim().Replace('/', '\\');
            if (text.Length < 2 || !((text[0] >= 'A' && text[0] <= 'Z') || (text[0] >= 'a' && text[0] <= 'z')) || text[1] != ':')
                throw new ArgumentException("需要盘符根目录，例如 C:\\。", "root");
            for (int i = 2; i < text.Length; i++) if (text[i] != '\\') throw new ArgumentException("快速索引必须从盘符根目录开始。", "root");
            return Char.ToUpperInvariant(text[0]) + ":\\";
        }

        private static string GetVolumeGuid(string root)
        {
            StringBuilder buffer = new StringBuilder(64);
            if (!GetVolumeNameForVolumeMountPoint(root, buffer, buffer.Capacity))
                ThrowNative("读取卷 GUID", Marshal.GetLastWin32Error());
            string guid = buffer.ToString();
            if (!guid.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) || !guid.EndsWith("}\\", StringComparison.Ordinal))
                throw new InvalidDataException("Windows 返回的卷 GUID 格式无效。");
            return guid;
        }

        private static void ThrowNative(string operation, int error)
        {
            Win32Exception cause = new Win32Exception(error);
            string message = operation + "失败（" + error + "）：" + cause.Message;
            if (error == 1178 || error == 1179 || error == 1181)
                throw new NtfsJournalResetException(message, cause);
            if (error == 5 || error == 1314) throw new UnauthorizedAccessException(message, cause);
            throw new IOException(message, cause);
        }

        private static void WriteUInt32(byte[] target, int offset, uint value) { Buffer.BlockCopy(BitConverter.GetBytes(value), 0, target, offset, 4); }
        private static void WriteUInt64(byte[] target, int offset, ulong value) { Buffer.BlockCopy(BitConverter.GetBytes(value), 0, target, offset, 8); }
        private static void WriteInt64(byte[] target, int offset, long value) { Buffer.BlockCopy(BitConverter.GetBytes(value), 0, target, offset, 8); }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll",SetLastError=true)] private static extern bool GetDevicePowerState(SafeFileHandle handle,out bool on);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputLength,
            [Out] byte[] output, int outputLength, out int returned, IntPtr overlapped);
        [DllImport("kernel32.dll", EntryPoint = "GetVolumeNameForVolumeMountPointW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeNameForVolumeMountPoint(string root, StringBuilder name, int size);
        [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetVolumeInformationByHandle(SafeFileHandle handle, StringBuilder volumeName, int volumeNameSize,
            out uint serial, out uint maxName, out uint flags, StringBuilder fileSystem, int fileSystemSize);
        [DllImport("kernel32.dll", EntryPoint = "GetDriveTypeW", CharSet = CharSet.Unicode)]
        private static extern uint GetDriveType(string root);
    }
}

