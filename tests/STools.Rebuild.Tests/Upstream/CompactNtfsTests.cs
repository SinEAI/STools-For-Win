#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace STools.Features.Search
{
    public static class CompactNtfsTests
    {
        public static string Run()
        {
            int checks = 0;
            string root = STools.Rebuild.Tests.TestEnvironment.SearchFixturePath("compact-ntfs-tests");
            string storage = Path.Combine(root, "ntfs");
            try
            {
            var snapshot = new NtfsVolumeSnapshot
            {
                Root = "R:\\", VolumeId = "fixture-volume", JournalId = 42, NextUsn = 100,
                Entries = new List<NtfsEntry>
                {
                    Entry(5,5,".",true), Entry(10,5,"Projects",true), Entry(11,10,"Plan",true),
                    Entry(100,11,"年度计划.docx",false), Entry(101,11,"README.md",false), Entry(102,11,"helper.dll",false),
                    Entry(20,5,"Windows",true), Entry(21,20,"System32",true), Entry(103,21,"system-guide.txt",false),
                    Entry(30,10,".git",true), Entry(104,30,"policy-config",false),
                    new NtfsEntry { Id=40,ParentId=5,Name="junction",Attributes=0x410 }, Entry(105,40,"through-junction.txt",false),
                    Entry(50,51,"cycle-a",true), Entry(51,50,"cycle-b",true), Entry(106,50,"cycle-child.txt",false),
                    Entry(107,999,"orphan-child.txt",false), Entry(12,10,"Renamed2",true), Entry(108,12,"boundary-note.txt",false)
                }
            };
            using (var index = new CompactNtfsIndex(storage))
            {
                index.LoadAsync().GetAwaiter().GetResult();
                index.ApplySnapshotAsync(snapshot, CancellationToken.None).GetAwaiter().GetResult();
                Check(index.Roots.SequenceEqual(new[] { "R:\\" }) && index.Count == snapshot.Entries.Count, "volume state and count", ref checks);
                Check(Find(index,"年度").Single().Path == "R:\\Projects\\Plan\\年度计划.docx", "parent graph resolves Chinese filename", ref checks);
                Check(Find(index,"Projects Plan README").Count == 1, "multi-token path and name matching", ref checks);
                Check(Find(index,"Projects\\Plan\\README").Count == 1, "query crosses directory and filename boundary", ref checks);
                Check(Find(index,"helper").Count == 0 && Find(index,"helper",true).Count == 1, "everyday filter and complete mode", ref checks);
                Check(Find(index,"system-guide").Count == 0 && Find(index,"system-guide",true).Count == 1, "system root filtering", ref checks);
                Check(Find(index,"R:\\Windows\\System32\\system-guide.txt").Count == 1, "explicit absolute path bypasses filtering", ref checks);
                Check(Find(index,"policy-config").Count == 0 && Find(index,"policy-config",true).Count == 1, "dependency directories hidden by boundary", ref checks);
                Check(Find(index,"through-junction",true).Count == 0, "reparse subtree excluded", ref checks);
                Check(Find(index,"cycle-child",true).Count == 0 && Find(index,"orphan-child",true).Count == 0, "cycles and missing parents cannot fabricate paths", ref checks);
                Check(index.SearchAsync("Plan","folders",20,CancellationToken.None,false,new string[0]).GetAwaiter().GetResult().All(x=>x.Kind==ResultKind.Folder), "folder filter", ref checks);
                Check(index.SearchAsync("README","apps",20,CancellationToken.None,false,new string[0]).GetAwaiter().GetResult().Count==0, "compact graph never returns applications", ref checks);
                Check(index.SearchAsync("README","items",20,CancellationToken.None,false,new[]{"R:\\Projects\\Plan"}).GetAwaiter().GetResult().Count==0, "explicit directory exclusions", ref checks);
                var changes = new List<NtfsEntryChange>
                {
                    new NtfsEntryChange { Entry=Entry(11,10,"Renamed",true) },
                    new NtfsEntryChange { Entry=Entry(109,11,"new-note.txt",false) }
                };
                index.ApplyChangesAsync("R:\\","fixture-volume",42,200,changes,CancellationToken.None).GetAwaiter().GetResult();
                Check(Find(index,"README").Single().Path == "R:\\Projects\\Renamed\\README.md" && Find(index,"Projects Plan README").Count==0, "folder rename immediately updates child paths", ref checks);
                Check(index.Count==snapshot.Entries.Count+1 && index.GetCheckpoints().Single().NextUsn==200, "delta insert and durable checkpoint", ref checks);
                Check(index.SearchAsync("boundary-note","items",20,CancellationToken.None,false,new[]{"R:\\Projects\\Renamed"}).GetAwaiter().GetResult().Count==1, "exclusion boundary preserves similarly named folder", ref checks);
                index.ApplyChangesAsync("R:\\","fixture-volume",42,300,new List<NtfsEntryChange>{new NtfsEntryChange {Entry=Entry(100,11,"年度计划.docx",false),Deleted=true}},CancellationToken.None).GetAwaiter().GetResult();
                Check(Find(index,"年度",true).Count==0 && index.Count==snapshot.Entries.Count, "child delete updates overlay", ref checks);
                index.ApplyChangesAsync("R:\\","fixture-volume",42,999,new List<NtfsEntryChange>(),CancellationToken.None).GetAwaiter().GetResult();
                Check(index.GetCheckpoints().Single().NextUsn==300, "empty USN batch performs no durable cursor write", ref checks);
                Check(Rejects(delegate { index.ApplyChangesAsync("R:\\","other-volume",42,400,changes,CancellationToken.None).GetAwaiter().GetResult(); }), "volume identity mismatch rejects incremental update", ref checks);
                Check(Rejects(delegate { index.ApplyChangesAsync("R:\\","fixture-volume",43,400,changes,CancellationToken.None).GetAwaiter().GetResult(); }), "journal reset rejects incremental update", ref checks);
                Check(Rejects(delegate { index.ApplyChangesAsync("R:\\","fixture-volume",42,100,changes,CancellationToken.None).GetAwaiter().GetResult(); }), "cursor regression rejects update", ref checks);
                using(var cancellation=new CancellationTokenSource())
                {
                    cancellation.Cancel();bool cancelled=false;
                    try { index.SearchAsync("README","all",20,cancellation.Token,false,new string[0]).GetAwaiter().GetResult(); } catch(OperationCanceledException){cancelled=true;}
                    Check(cancelled,"compact search cancellation",ref checks);
                    cancelled=false;
                    try { index.ApplySnapshotAsync(snapshot,cancellation.Token).GetAwaiter().GetResult(); } catch(OperationCanceledException){cancelled=true;}
                    Check(cancelled && index.GetCheckpoints().Single().NextUsn==300,"cancelled snapshot preserves committed checkpoint",ref checks);
                }
            }
            string journalFile=Directory.GetFiles(storage,"*.wal").Single();
            long validLength=new FileInfo(journalFile).Length;
            using(var tail=new FileStream(journalFile,FileMode.Append,FileAccess.Write)){tail.Write(new byte[]{1,2,3,4,5},0,5);}
            using(var restored=new CompactNtfsIndex(storage))
            {
                restored.LoadAsync().GetAwaiter().GetResult();
                Check(Find(restored,"README").Single().Path=="R:\\Projects\\Renamed\\README.md" && Find(restored,"年度",true).Count==0,"snapshot plus delta replay survives restart",ref checks);
                Check(restored.GetCheckpoints().Single().NextUsn==300 && new FileInfo(journalFile).Length==validLength,"truncated tail discarded without advancing cursor",ref checks);
                Check(!String.IsNullOrEmpty(restored.LastWarning),"journal recovery is reported",ref checks);
                restored.ApplyChangesAsync("R:\\","fixture-volume",42,400,new List<NtfsEntryChange>{new NtfsEntryChange{Entry=Entry(11,10,"Renamed",true),Deleted=true}},CancellationToken.None).GetAwaiter().GetResult();
                Check(Find(restored,"README",true).Count==0 && Find(restored,"new-note",true).Count==0,"deleted parent hides descendants without stale paths",ref checks);
            }
            using(var restored=new CompactNtfsIndex(storage))
            {
                restored.LoadAsync().GetAwaiter().GetResult();
                Check(restored.GetCheckpoints().Single().NextUsn==400 && Find(restored,"README",true).Count==0,"new updates remain replayable after tail recovery",ref checks);
                restored.ApplySnapshotAsync(new NtfsVolumeSnapshot{Root="S:\\",VolumeId="second-fixture",JournalId=7,NextUsn=1,Entries=new List<NtfsEntry>{Entry(5,5,".",true),Entry(100,5,"boundary",false)}},CancellationToken.None).GetAwaiter().GetResult();
                var scoped=restored.SearchAsync("boundary","items",1,CancellationToken.None,false,new string[0],new[]{"R:\\"}).GetAwaiter().GetResult();
                Check(scoped.Count==1 && scoped[0].Path.StartsWith("R:\\",StringComparison.OrdinalIgnoreCase),"offline volume cannot consume limit before online root filtering",ref checks);
                Check(restored.SearchAsync("boundary","items",1,CancellationToken.None,false,new string[0],new string[0]).GetAwaiter().GetResult().Count==0,"empty active volume scope yields no stale results",ref checks);
            }
            return checks+" compact NTFS checks passed. Fixture: "+storage;
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
        }
        private static NtfsEntry Entry(ulong id,ulong parent,string name,bool directory){return new NtfsEntry{Id=id,ParentId=parent,Name=name,Attributes=directory?0x10u:0u};}
        private static List<SearchResult> Find(CompactNtfsIndex index,string query,bool include=false){return index.SearchAsync(query,"all",100,CancellationToken.None,include,new string[0]).GetAwaiter().GetResult();}
        private static bool Rejects(Action action){try{action();return false;}catch(InvalidOperationException){return true;}}
        private static void Check(bool condition,string description,ref int count){if(!condition)throw new InvalidOperationException("Compact NTFS test failed: "+description);count++;}
    }
}

