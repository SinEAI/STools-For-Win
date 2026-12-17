using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace STools.Features.Search
{
    // Only this broker starts an elevated process. The helper reads NTFS metadata
    // and writes to this authenticated pipe; it cannot launch search results.
    public sealed class NtfsBroker : IDisposable
    {
        private readonly CompactNtfsIndex index;
        private readonly CancellationTokenSource lifetime=new CancellationTokenSource();
        private readonly object lifecycle=new object();
        private NamedPipeServerStream pipe;
        private EventWaitHandle wakeEvent, visibleEvent;
        private volatile bool visible;
        private Task receiveTask;
        private readonly TaskCompletionSource<bool> initial=new TaskCompletionSource<bool>();
        private volatile bool connected;
        private volatile string[] activeRoots=new string[0];
        public event Action<string> StatusChanged;
        public event Action IndexChanged;
        public event Action RootsChanged;
        public event Action Disconnected;
        public bool IsConnected { get { return connected; } }
        public List<string> ActiveRoots { get { return activeRoots.ToList(); } }
        public Task InitialLoad { get { return initial.Task; } }
        public string LastMessage { get; private set; }
        private readonly string requestedRoot;
        public NtfsBroker(CompactNtfsIndex value, string requestedRoot = null)
        {
            index = value;
            if (requestedRoot != null && !ValidDriveRoot(requestedRoot)) throw new ArgumentException("需要本地卷根目录。", nameof(requestedRoot));
            this.requestedRoot = requestedRoot;
        }
        private static bool ValidDriveRoot(string value) => value.Length == 3 &&
            char.IsAsciiLetter(value[0]) && value[1] == ':' && value[2] == '\\';
        public void SetVisible(bool value) { visible=value;var e=visibleEvent;try{if(e!=null){if(value)e.Set();else e.Reset();}if(value)RequestRefresh();}catch(ObjectDisposedException){} }
        public void RequestRefresh() { var e=wakeEvent;try{if(e!=null)e.Set();}catch(ObjectDisposedException){} }

        public Task<bool> StartAsync()
        {
            return Task.Run(delegate
            {
                try
                {
                    lifetime.Token.ThrowIfCancellationRequested();
                    string name="WinSearch.Ntfs."+Environment.ProcessId+"."+Guid.NewGuid().ToString("N");
                    var security=new PipeSecurity();
                    using var owner = WindowsIdentity.GetCurrent();
                    SecurityIdentifier sid=owner.User;
                    security.SetAccessRuleProtection(true,false);
                    security.AddAccessRule(new PipeAccessRule(sid,PipeAccessRights.FullControl,AccessControlType.Allow));
                    security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null),PipeAccessRights.ReadWrite,AccessControlType.Allow));
                    var eventSecurity=new EventWaitHandleSecurity();eventSecurity.SetAccessRuleProtection(true,false);
                    eventSecurity.AddAccessRule(new EventWaitHandleAccessRule(sid,EventWaitHandleRights.FullControl,AccessControlType.Allow));
                    eventSecurity.AddAccessRule(new EventWaitHandleAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid,null),EventWaitHandleRights.Synchronize,AccessControlType.Allow));
                    Task wait;
                    lock (lifecycle)
                    {
                        lifetime.Token.ThrowIfCancellationRequested();
                        pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                            PipeOptions.Asynchronous, 65536, 65536, security);
                        wakeEvent = EventWaitHandleAcl.Create(false, EventResetMode.AutoReset, "Global\\" + name + ".Wake",
                            out bool newWake, eventSecurity);
                        visibleEvent = EventWaitHandleAcl.Create(visible, EventResetMode.ManualReset, "Global\\" + name + ".Visible",
                            out bool newVisible, eventSecurity);
                        if (!newWake || !newVisible) throw new IOException("索引会话已存在。");
                        wait = pipe.WaitForConnectionAsync(lifetime.Token);
                    }
                    Publish(IndexAccess.Status());
                    lifetime.Token.ThrowIfCancellationRequested();
                    IndexAccess.Ensure(lifetime.Token);
                    IndexAccess.StartWorker(name,Environment.ProcessId);
                    lifetime.Token.ThrowIfCancellationRequested();
                    Stopwatch timer=Stopwatch.StartNew();
                    while(!wait.IsCompleted)
                    {
                        lifetime.Token.ThrowIfCancellationRequested();
                        if(timer.Elapsed>TimeSpan.FromSeconds(25))throw new TimeoutException("NTFS 索引进程连接超时。");
                        Thread.Sleep(50);
                    }
                    wait.GetAwaiter().GetResult();
                    lifetime.Token.ThrowIfCancellationRequested();
                    // A non-elevated host cannot open a SYSTEM process token. Authenticate the
                    // connected kernel pipe client itself at identification level after its greeting.
                    var hello = new byte[1];
                    using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
                    {
                        deadline.CancelAfter(TimeSpan.FromSeconds(5));
                        if (pipe.ReadAsync(hello.AsMemory(), deadline.Token).AsTask().GetAwaiter().GetResult() != 1 ||
                            hello[0] != ProtocolVersion) throw new IOException("索引代理版本不匹配。");
                    }
                    bool system = false;
                    pipe.RunAsClient(() => { using var client = WindowsIdentity.GetCurrent(true); system = client?.IsSystem == true; });
                    if (!system) throw new IOException("索引代理身份不匹配。");
                    var writer=new BinaryWriter(pipe,Encoding.UTF8,true);
                    writer.Write(ProtocolVersion);
                    WriteText(writer, requestedRoot ?? "");
                    var checkpoints = index.GetCheckpoints();
                    writer.Write(checkpoints.Count);
                    foreach (var cp in checkpoints)
                    {
                        WriteText(writer, cp.Root);
                        WriteText(writer, cp.VolumeId);
                        writer.Write(cp.JournalId);
                        writer.Write(cp.NextUsn);
                    }
                    writer.Flush();lifetime.Token.ThrowIfCancellationRequested();connected=true;
                    receiveTask=Task.Run((Func<Task>)ReceiveAsync);
                    return true;
                }
                catch(Exception ex)
                {
                    connected=false;initial.TrySetResult(false);
                    Publish(ex is System.ComponentModel.Win32Exception && ((System.ComponentModel.Win32Exception)ex).NativeErrorCode==1223
                        ?"未授予 NTFS 快速索引权限。":"NTFS 快速索引启动失败："+ex.Message);
                    CloseTransport();
                    if(!(ex is OperationCanceledException))SearchEnvironment.Log(ex);
                    return false;
                }
            });
        }

        private async Task ReceiveAsync()
        {
            try
            {
                using(var reader=new BinaryReader(new BufferedStream(pipe,65536),Encoding.UTF8,true))
                {
                    while(!lifetime.IsCancellationRequested)
                    {
                        int message=reader.ReadInt32();
                        if(message==5)continue;
                        if(message==6)
                        {
                            string staleRoot = ReadText(reader);
                            activeRoots = activeRoots.Where(r => !String.Equals(r, staleRoot, StringComparison.OrdinalIgnoreCase)).ToArray();
                            await index.ReleaseCoveredRootsAsync(new[] {staleRoot}, lifetime.Token).ConfigureAwait(false);
                            IndexChanged?.Invoke();
                            continue;
                        }
                        if(message==3){Publish(ReadText(reader));continue;}
                        if(message==4)
                        {
                            int roots=reader.ReadInt32();if(roots<0 || roots>64)throw new IOException("卷数量无效。");
                            var readyRoots=new string[roots];for(int i=0;i<roots;i++)readyRoots[i]=ReadText(reader);
                            string fallbackNotes=ReadText(reader);
                            bool scopeChanged = !new HashSet<string>(activeRoots, StringComparer.OrdinalIgnoreCase).SetEquals(readyRoots);
                            activeRoots = readyRoots;
                            bool firstReport = initial.TrySetResult(roots > 0);
                            if (!firstReport && scopeChanged) RootsChanged?.Invoke();
                            Publish((roots>0?"NTFS 快速索引已就绪 · "+roots+" 个卷":"未检测到可读取的 NTFS 卷。")+(fallbackNotes.Length>0?"\n"+fallbackNotes:""));
                            Action updated=IndexChanged;if(updated!=null)updated();continue;
                        }
                        if(message!=1 && message!=2)throw new IOException("NTFS 消息类型无效。");
                        string root=ReadText(reader),volume=ReadText(reader);ulong journal=reader.ReadUInt64();long cursor=reader.ReadInt64();
                        bool contentsChanged=true;
                        if(message==1)
                        {
                            string warning=ReadText(reader);int count=ReadCount(reader);
                            Publish("正在整理 "+root+" 的 NTFS 索引 · "+count.ToString("N0")+" 项");
                            await index.ApplySnapshotFromPipeAsync(root,volume,journal,cursor,warning,count,reader,lifetime.Token).ConfigureAwait(false);
                        }
                        else
                        {
                            int count=ReadCount(reader);var changes=new List<NtfsEntryChange>(count);
                            contentsChanged=count>0;
                            for(int i=0;i<count;i++){bool deleted=reader.ReadBoolean();changes.Add(new NtfsEntryChange{Deleted=deleted,Entry=ReadEntry(reader)});}
                            await index.ApplyChangesAsync(root,volume,journal,cursor,changes,lifetime.Token).ConfigureAwait(false);
                        }
                        // Advance the helper cursor only after the ordinary process
                        // has durably committed the corresponding graph and cursor.
                        pipe.WriteByte(1);pipe.Flush();
                        Action changed=IndexChanged;if(contentsChanged && changed!=null)changed();
                    }
                }
            }
            catch(Exception ex)
            {
                if(!lifetime.IsCancellationRequested){SearchEnvironment.Log(ex);Publish("NTFS 快速索引同步已中断，点击刷新可重连。");}
            }
            finally
            {
                connected=false;initial.TrySetResult(false);CloseTransport();
                if(!lifetime.IsCancellationRequested){Action d=Disconnected;if(d!=null)try{d();}catch{}}
            }
        }

        private void Publish(string message) { LastMessage=message;Action<string> h=StatusChanged;if(h!=null)h(message); }
        public void Dispose()
        {
            lifetime.Cancel();connected=false;
            CloseTransport();
        }

        private void CloseTransport()
        {
            lock (lifecycle)
            {
                pipe?.Dispose();
                wakeEvent?.Dispose();
                visibleEvent?.Dispose();
            }
        }

        private const int ProtocolVersion=4;
        internal static int WorkerMain(string[] args)
        {
            string name=SearchEnvironment.GetArgument(args,"--ntfs-worker");int parentId;
            if(!int.TryParse(SearchEnvironment.GetArgument(args,"--parent-pid"),out parentId) || !IndexAccess.ValidPipe(name,parentId))return 2;
            using var workerIdentity = WindowsIdentity.GetCurrent();
            if (!workerIdentity.IsSystem) return 3;
            using(var cancel=new CancellationTokenSource())
            using(var parent=Process.GetProcessById(parentId))
            using(var client=new NamedPipeClientStream(".",name,PipeDirection.InOut,PipeOptions.None,TokenImpersonationLevel.Identification))
            {
                try
                {
                    using var caller = IndexAccess.OpenVerifiedCaller(parent, SearchEnvironment.GetArgument(args,"--registered-owner"));
                    if (caller == null || caller.IsInvalid) return 4;
                    IndexMaintenance.SetWorkerBackground();
                    client.Connect(15000);uint server;
                    if(!GetNamedPipeServerProcessId(client.SafePipeHandle,out server) || server!=(uint)parentId)return 5;
                    if (!GetNamedPipeServerSessionId(client.SafePipeHandle, out uint session) || session != parent.SessionId) return 5;
                    client.WriteByte(ProtocolVersion);
                    client.Flush();
                    var watcher=new Thread(delegate()
                    {
                        while(!cancel.IsCancellationRequested)
                        {
                            try
                            {
                                if(parent.WaitForExit(2000))
                                {
                                    cancel.Cancel();
                                    // Guarantee worker never hangs inside synchronous pipe ReadByte/Write after parent exits
                                    Thread.Sleep(800);
                                    Environment.Exit(0);
                                    return;
                                }
                            }
                            catch
                            {
                                cancel.Cancel();
                                Thread.Sleep(500);
                                Environment.Exit(0);
                                return;
                            }
                        }
                    }){IsBackground=true,Name="STools.NtfsParentWatchdog"};
                    watcher.Start();
                    var reader=new BinaryReader(client,Encoding.UTF8,true);
                    var writer=new BinaryWriter(new BufferedStream(client,65536),Encoding.UTF8,true);
                    if(reader.ReadInt32()!=ProtocolVersion)return 6;
                    string selected = ReadText(reader);
                    if (selected.Length != 0 && !ValidDriveRoot(selected)) return 6;
                    int checkpointCount = reader.ReadInt32();
                    if (checkpointCount < 0 || checkpointCount > 64) return 6;
                    var savedCheckpoints = new Dictionary<string, NtfsCheckpoint>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < checkpointCount; i++)
                    {
                        var cp = new NtfsCheckpoint
                        {
                            Root = ReadText(reader),
                            VolumeId = ReadText(reader),
                            JournalId = reader.ReadUInt64(),
                            NextUsn = reader.ReadInt64()
                        };
                        if (ValidDriveRoot(cp.Root)) savedCheckpoints[cp.Root] = cp;
                    }
                    bool filterForCaller = !IndexAccess.IsSplitOrFullAdmin(caller);
                    List<string> RootsInScope() => NtfsRoots().Where(r => selected.Length == 0 ||
                        String.Equals(r, selected, StringComparison.OrdinalIgnoreCase)).ToList();
                    var scopes = new Dictionary<string, NtfsCallerScope>(StringComparer.OrdinalIgnoreCase);
                    CompactMftSnapshot PublishSnapshot(string root)
                    {
                        for (int attempt = 0; ; attempt++)
                        {
                            var snapshot = NtfsNative.ReadCompactSnapshot(root, cancel.Token);
                            if (filterForCaller)
                            {
                                var scope = new NtfsCallerScope(caller, snapshot.VolumeId.Split('|')[0]);
                                scope.FilterSnapshot(snapshot, cancel.Token);
                                // ACL/ancestor changes during a lengthy filter invalidate cached checks.
                                // Keep the original cursor: ordinary file changes still need delivery.
                                long cursor = snapshot.NextUsn;
                                try
                                {
                                    NtfsNative.ReadChanges(root, snapshot.VolumeId, snapshot.JournalId,
                                        ref cursor, cancel.Token, filterForCaller: true);
                                }
                                catch (NtfsJournalResetException) when (attempt == 0) { continue; }
                                scopes[root] = scope;
                            }
                            SendCompactSnapshot(writer, reader, snapshot);
                            return snapshot;
                        }
                    }
                    void Invalidate(string root)
                    {
                        scopes.Remove(root);
                        writer.Write(6); WriteText(writer, root); writer.Flush();
                    }
                    var active=new Dictionary<string,NtfsCheckpoint>(StringComparer.OrdinalIgnoreCase);
                    var fallbackNotes=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
                    var knownRoots=RootsInScope();
                    foreach(string root in knownRoots)
                    {
                        cancel.Token.ThrowIfCancellationRequested();
                        try
                        {
                            if (!filterForCaller && savedCheckpoints.TryGetValue(root, out var cp))
                            {
                                try
                                {
                                    long cursor = cp.NextUsn;
                                    var delta = NtfsNative.ReadChanges(root, cp.VolumeId, cp.JournalId, ref cursor, cancel.Token, filterForCaller: false);
                                    if (delta.Count > 0)
                                        SendChanges(writer, reader, root, cp.VolumeId, cp.JournalId, cursor, delta);
                                    active[root] = new NtfsCheckpoint { Root = root, VolumeId = cp.VolumeId, JournalId = cp.JournalId, NextUsn = cursor };
                                    continue;
                                }
                                catch (OperationCanceledException) { throw; }
                                catch { /* Journal reset or volume changed: fall through to fresh MFT snapshot */ }
                            }
                            WriteStatus(writer,"正在读取 "+root+" 的 NTFS 文件记录…");
                            var snapshot = PublishSnapshot(root);
                            active[root]=new NtfsCheckpoint{Root=root,VolumeId=snapshot.VolumeId,JournalId=snapshot.JournalId,NextUsn=snapshot.NextUsn};
                            snapshot=null;
                            ReleaseWorkerMemory();
                        }
                        catch(OperationCanceledException){throw;}
                        catch(Exception){fallbackNotes[root]=root+" 的 NTFS 索引暂不可用。";WriteStatus(writer,fallbackNotes[root]);}
                    }
                    ReleaseWorkerMemory();
                    string lastReadyKey=null;
                    SendReady(writer,active.Keys,fallbackNotes.Values,ref lastReadyKey);
                    using(var wake=EventWaitHandleAcl.OpenExisting("Global\\"+name+".Wake",EventWaitHandleRights.Synchronize))
                    using(var visible=EventWaitHandleAcl.OpenExisting("Global\\"+name+".Visible",EventWaitHandleRights.Synchronize))
                    using(var power=new NtfsNative.PowerMonitor())
                    {
                      power.Reset(knownRoots);
                      var schedule=new NtfsUpdateSchedule();DateTime retryAfter=DateTime.UtcNow.AddMinutes(10),heartbeatAfter=DateTime.UtcNow.AddMinutes(1);
                      while(!cancel.IsCancellationRequested)
                      {
                        int reason=WaitHandle.WaitAny(new WaitHandle[]{cancel.Token.WaitHandle,wake},schedule.DelayMilliseconds(visible.WaitOne(0)));
                        if(reason==0)break;if(reason==1)
                        {
                            schedule.Wake();retryAfter=DateTime.MinValue;knownRoots=RootsInScope();power.Reset(knownRoots);
                            foreach(string root in active.Keys.Where(r=>!knownRoots.Contains(r,StringComparer.OrdinalIgnoreCase)).ToList()) { Invalidate(root); active.Remove(root); }
                            SendReady(writer,active.Keys,fallbackNotes.Values,ref lastReadyKey);
                        }
                        bool foreground=visible.WaitOne(0);
                        if(DateTime.UtcNow>=heartbeatAfter){writer.Write(5);writer.Flush();heartbeatAfter=DateTime.UtcNow.AddMinutes(1);}
                        if(DateTime.UtcNow>=retryAfter)
                        {
                            retryAfter=DateTime.UtcNow.AddMinutes(10);
                            foreach(string root in knownRoots.Where(r=>!active.ContainsKey(r) && (foreground || power.IsAwake(r))))try
                            {
                                var snapshot=PublishSnapshot(root);
                                active[root]=new NtfsCheckpoint{Root=root,VolumeId=snapshot.VolumeId,JournalId=snapshot.JournalId,NextUsn=snapshot.NextUsn};
                                snapshot=null;ReleaseWorkerMemory();
                                fallbackNotes.Remove(root);
                            }
                            catch(OperationCanceledException){throw;}
                            catch(Exception){fallbackNotes[root]=root+" 的 NTFS 索引暂不可用。";WriteStatus(writer,fallbackNotes[root]);}
                            SendReady(writer,active.Keys,fallbackNotes.Values,ref lastReadyKey);
                        }
                        bool nameChanges=false;
                        foreach(string root in active.Keys.ToList())
                        {
                            if(!foreground && !power.IsAwake(root))continue;
                            NtfsCheckpoint state=active[root];
                            try
                            {
                                long cursor=state.NextUsn;
                                var changes=NtfsNative.ReadChanges(root,state.VolumeId,state.JournalId,ref cursor,cancel.Token,filterForCaller: filterForCaller);
                                if (filterForCaller) changes = scopes[root].FilterChanges(changes, cancel.Token);
                                if(cursor==state.NextUsn)continue;
                                if(changes.Count>0){SendChanges(writer,reader,root,state.VolumeId,state.JournalId,cursor,changes);nameChanges=true;}
                                // Content-only activity needs no IPC or index writes. A
                                // restart safely replays it from the last durable cursor.
                                state.NextUsn=cursor;
                            }
                            catch(NtfsJournalResetException)
                            {
                                Invalidate(root);
                                lastReadyKey = null;
                                try
                                {
                                    WriteStatus(writer,root+" 的日志已失效，正在重建…");var snapshot=PublishSnapshot(root);
                                    active[root]=new NtfsCheckpoint{Root=root,VolumeId=snapshot.VolumeId,JournalId=snapshot.JournalId,NextUsn=snapshot.NextUsn};
                                    snapshot=null;ReleaseWorkerMemory();
                                    SendReady(writer, active.Keys, fallbackNotes.Values, ref lastReadyKey);
                                }
                                catch(OperationCanceledException){throw;}
                                catch(Exception){fallbackNotes[root]=root+" 的 NTFS 索引暂不可用。";WriteStatus(writer,fallbackNotes[root]);Invalidate(root);active.Remove(root);SendReady(writer,active.Keys,fallbackNotes.Values,ref lastReadyKey);}
                            }
                            catch(OperationCanceledException){throw;}
                            catch(Exception){fallbackNotes[root]=root+" 的 NTFS 索引暂不可用。";WriteStatus(writer,fallbackNotes[root]);Invalidate(root);active.Remove(root);SendReady(writer,active.Keys,fallbackNotes.Values,ref lastReadyKey);}
                        }
                        schedule.Observe(nameChanges);
                      }
                    }
                    return 0;
                }
                catch{return 1;}
                finally{cancel.Cancel();}
            }
        }
        internal static List<string> NtfsRoots()
        {
            var roots=new List<string>();
            foreach(var drive in DriveInfo.GetDrives())try
            {if(drive.IsReady && (drive.DriveType==DriveType.Fixed || drive.DriveType==DriveType.Removable) && string.Equals(drive.DriveFormat,"NTFS",StringComparison.OrdinalIgnoreCase))roots.Add(drive.RootDirectory.FullName);}
            catch(IOException){}catch(UnauthorizedAccessException){}
            return roots;
        }
        internal static void SendCompactSnapshot(BinaryWriter writer,BinaryReader ack,CompactMftSnapshot snapshot)
        {
            writer.Write(1);WriteText(writer,snapshot.Root);WriteText(writer,snapshot.VolumeId);writer.Write(snapshot.JournalId);writer.Write(snapshot.NextUsn);WriteText(writer,snapshot.Warning??"");writer.Write(snapshot.ActiveCount);
            CompactMftEntry[] entries=snapshot.Entries;byte[] arena=snapshot.NameArena;
            for(int i=0;i<snapshot.ActiveCount;i++)
            {
                ref CompactMftEntry e=ref entries[i];
                writer.Write(e.Id);writer.Write(e.ParentId);writer.Write(e.Attributes);
                writer.Write(e.NameByteLen);writer.Write(arena,e.NameOffset,e.NameByteLen);
            }
            writer.Flush();if(ack.ReadByte()!=1)throw new IOException("索引接收失败。");
        }
        private static void ReleaseWorkerMemory()
        {
            try
            {
                GCSettings.LargeObjectHeapCompactionMode=GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration,GCCollectionMode.Aggressive,true,true);
                GC.WaitForPendingFinalizers();
                GCSettings.LargeObjectHeapCompactionMode=GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration,GCCollectionMode.Aggressive,true,true);
                SetProcessWorkingSetSize(GetCurrentProcess(),(IntPtr)(-1),(IntPtr)(-1));
            }
            catch{}
        }
        private static void SendChanges(BinaryWriter writer,BinaryReader ack,string root,string volume,ulong journal,long cursor,List<NtfsEntryChange> changes)
        {
            writer.Write(2);WriteText(writer,root);WriteText(writer,volume);writer.Write(journal);writer.Write(cursor);writer.Write(changes.Count);
            foreach(var change in changes){writer.Write(change.Deleted);WriteEntry(writer,change.Entry);}writer.Flush();if(ack.ReadByte()!=1)throw new IOException("增量接收失败。");
        }
        private static void WriteStatus(BinaryWriter writer,string status){writer.Write(3);WriteText(writer,status);writer.Flush();}
        private static void SendReady(BinaryWriter writer,IEnumerable<string> roots,IEnumerable<string> fallbackNotes,ref string lastKey)
        {
            var ready=roots.OrderBy(r=>r,StringComparer.OrdinalIgnoreCase).ToList();
            string notes=string.Join("\n",fallbackNotes.OrderBy(n=>n,StringComparer.OrdinalIgnoreCase));
            string key=string.Join("|",ready)+"\u0000"+notes;
            if(key==lastKey)return;
            lastKey=key;
            writer.Write(4);writer.Write(ready.Count);foreach(string root in ready)WriteText(writer,root);WriteText(writer,notes);writer.Flush();
        }
        private static void WriteEntry(BinaryWriter writer,NtfsEntry entry){writer.Write(entry.Id);writer.Write(entry.ParentId);writer.Write(entry.Attributes);WriteText(writer,entry.Name);}
        private static NtfsEntry ReadEntry(BinaryReader reader){return new NtfsEntry{Id=reader.ReadUInt64(),ParentId=reader.ReadUInt64(),Attributes=reader.ReadUInt32(),Name=ReadText(reader)};}
        private static void WriteText(BinaryWriter writer,string value){byte[] bytes=Encoding.UTF8.GetBytes(value??"");if(bytes.Length>65535)throw new IOException("NTFS 文本过长。");writer.Write((ushort)bytes.Length);writer.Write(bytes);}
        private static string ReadText(BinaryReader reader){int length=reader.ReadUInt16();byte[] bytes=reader.ReadBytes(length);if(bytes.Length!=length)throw new EndOfStreamException();return Encoding.UTF8.GetString(bytes);}
        private static int ReadCount(BinaryReader reader){int count=reader.ReadInt32();if(count<0 || count>20000000)throw new IOException("NTFS 记录数量无效。");return count;}
        [DllImport("kernel32.dll",SetLastError=true)]private static extern bool GetNamedPipeServerSessionId(SafePipeHandle pipe,out uint sessionId);
        [DllImport("kernel32.dll",SetLastError=true)]private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe,out uint processId);
        [DllImport("kernel32.dll",SetLastError=true)]private static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll",SetLastError=true)]private static extern bool SetProcessWorkingSetSize(IntPtr process,IntPtr minSize,IntPtr maxSize);
    }
}

