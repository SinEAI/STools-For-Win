#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace STools.Features.Search
{
    public static class Version03Tests
    {
        public static string Run()
        {
            int checks=0;
            string root = STools.Rebuild.Tests.TestEnvironment.SearchFixturePath("v03-tests");
            try
            {
            string fixture=Path.Combine(root,"fixture"),state=Path.Combine(root,"state");Directory.CreateDirectory(fixture);
            foreach(string name in new[]{"报告-a.txt","报告-z.txt","wx.txt"})File.WriteAllText(Path.Combine(fixture,name),"fixture");
            Directory.CreateDirectory(Path.Combine(fixture,"notes"));Directory.CreateDirectory(Path.Combine(fixture,"notes2"));
            File.WriteAllText(Path.Combine(fixture,"notes","boundary.txt"),"");File.WriteAllText(Path.Combine(fixture,"notes2","boundary.txt"),"");
            using(var engine=new SearchEngine(state))
            {
                engine.InitializeAsync().GetAwaiter().GetResult();
                engine.ReplaceApplicationsAsync(new[]{App("微信"),App("网易云音乐"),App("QQ音乐"),App("重庆银行"),App("微软 Edge"),App("wx"),App("𠀀测试")}).GetAwaiter().GetResult();
                engine.ReindexAsync(new[]{fixture},new string[0],CancellationToken.None).GetAwaiter().GetResult();
                var wx=Find(engine,"WX","apps");
                Check(wx.Count==2 && wx[0].Name=="wx" && wx[1].Name=="微信","exact name before case-insensitive initials",ref checks);
                Check(Find(engine,"wxy","apps").Count==0,"initials do not invent characters",ref checks);
                Check(Find(engine,"wyyyy","all").Single().Name=="网易云音乐","long initials bypass file trigram without losing apps",ref checks);
                Check(Find(engine,"qqyy","apps").Single().Name=="QQ音乐","mixed Latin/Chinese and music reading",ref checks);
                Check(Find(engine,"c q y h","apps").Single().Name=="重庆银行","common polyphonic phrase and multiple tokens",ref checks);
                Check(Find(engine,"wredge","apps").Single().Name=="微软 Edge","Latin run preserved in initials",ref checks);
                Check(AppNameMatcher.Alias("𠀀测试").Length==3 && Find(engine,AppNameMatcher.Alias("𠀀测试"),"apps").Single().Name=="𠀀测试","supplementary Han characters handled",ref checks);
                Check(Find(engine,"年度","files").Count==0 && Find(engine,"wx","files").Single().Name=="wx.txt","initials limited to apps",ref checks);
                Check(Find(engine,"weixin","apps").Single().Name=="微信","localized app alias uses the same catalog",ref checks);
                var opened=Find(engine,"报告-z","files").Single();engine.RecordUsage(opened);engine.RecordUsage(opened);
                Check(Find(engine,"报告","files").First().Name=="报告-z.txt","usage ranks equal-tier SQLite results",ref checks);
                var snapshot=engine.UsageSnapshot;engine.RecordUsage(opened);
                Check(snapshot[opened.Id].Count==2 && engine.UsageSnapshot[opened.Id].Count==3,"usage snapshot immutable during searches",ref checks);
                var hidden=new[]{new HiddenResult{Name=opened.Name,Path=opened.Path,Kind=opened.Kind}};
                Check(engine.SearchAsync("报告","files",1,CancellationToken.None,false,null,hidden).GetAwaiter().GetResult().Single().Name=="报告-a.txt","hidden items excluded before limit",ref checks);
                Check(engine.SearchAsync(opened.Path,"files",10,CancellationToken.None,true,null,hidden).GetAwaiter().GetResult().Count==0,"explicit path does not undo manual hide",ref checks);
                var folder=new[]{new HiddenResult{Name="notes",Path=Path.Combine(fixture,"notes"),Kind=ResultKind.Folder,IncludeChildren=true}};
                Check(engine.SearchAsync("boundary","files",10,CancellationToken.None,false,null,folder).GetAwaiter().GetResult().Single().Path.Contains("notes2"),"manual folder hide respects boundaries",ref checks);
                var hiddenApp=new[]{new HiddenResult{Name="微信",Path=App("微信").Path,Kind=ResultKind.App}};
                Check(engine.SearchAsync("wx","apps",10,CancellationToken.None,true,null,hiddenApp).GetAwaiter().GetResult().All(x=>x.Name!="微信"),"app hide covers initials queries",ref checks);
                var settings=new AppSettings();settings.HiddenResults.AddRange(hidden);settings.HiddenResults.AddRange(folder);
                string settingsFile=Path.Combine(root,"settings.json");settings.Save(settingsFile);var loaded=AppSettings.Load(settingsFile);
                Check(loaded.HiddenResults.Count==2 && loaded.HiddenResults[1].IncludeChildren,"hidden rules persist and restore",ref checks);
                var clone=loaded.Clone();clone.HiddenResults[0].Name="modified";clone.HiddenResults.Clear();
                Check(loaded.HiddenResults.Count==2 && loaded.HiddenResults[0].Name==opened.Name,"settings draft does not mutate active rules",ref checks);
                loaded.HiddenResults.Clear();Check(Find(engine,"报告","files").Count==2,"restored results need no rescan",ref checks);
            }
            using(var reopened=new SearchEngine(state)) { reopened.InitializeAsync().GetAwaiter().GetResult();Check(Find(reopened,"wx","apps").Count==2 && reopened.UsageSnapshot.Values.Single().Count==3,"aliases and usage survive restart",ref checks); }
            foreach(string query in new[]{"蓝牙","网络","分辨率","音量","卸载","输入法","开机","更新"})
                Check(SystemSettingsCatalog.Search(query,20).Any(x=>x.Kind==ResultKind.Setting && SystemSettingsCatalog.IsSupportedUri(x.Path)),"common setting: "+query,ref checks);
            Check(SystemSettingsCatalog.Search("蓝牙 配对",20).Single().Path=="ms-settings:bluetooth","setting multi-token AND",ref checks);
            Check(SystemSettingsCatalog.Search("",20).Count==0 && SystemSettingsCatalog.Search("Q:\\",20).Count==0,"settings do not pollute empty/path queries",ref checks);
            Check(!SystemSettingsCatalog.IsSupportedUri("ms-settings:unknown") && SystemSettingsCatalog.Search("random-not-in-catalog",20).Count==0,"setting URIs allowlisted",ref checks);
            Check(SearchRanking.Group(ResultKind.App)<SearchRanking.Group(ResultKind.Setting) && SearchRanking.Group(ResultKind.Setting)<SearchRanking.Group(ResultKind.File),"apps retain strict priority",ref checks);
            using(var index=new CompactNtfsIndex(Path.Combine(root,"ntfs")))
            {
                var entries=new List<NtfsEntry>{E(5,5,".",true),E(10,5,"Projects",true),E(11,10,"notes",true),E(12,10,"notes2",true)};
                for(int i=0;i<1000;i++)entries.Add(E((ulong)(100+i),10,"报告-"+i.ToString("D4")+".txt",false));
                entries.Add(E(2000,11,"boundary.txt",false));entries.Add(E(2001,12,"boundary.txt",false));
                index.ApplySnapshotAsync(new NtfsVolumeSnapshot{Root="Q:\\",VolumeId="v03",JournalId=1,NextUsn=1,Entries=entries},CancellationToken.None).GetAwaiter().GetResult();
                string path="Q:\\Projects\\报告-0999.txt",id=SearchResult.CreateId(ResultKind.File,path);
                var usage=new Dictionary<string,UsageStats>{{id,new UsageStats(10,123)}};
                var results=index.SearchAsync("报告","items",1,CancellationToken.None,false,null,null,usage).GetAwaiter().GetResult();
                Check(results.Single().Path==path && results[0].UsageCount==10,"NTFS usage applied before top-k pruning",ref checks);
                Check(index.SearchAsync("","items",1,CancellationToken.None,false,null,null,usage).GetAwaiter().GetResult().Single().Path==path,"NTFS recent item on empty query",ref checks);
                var hidden=new[]{new HiddenResult{Name="hidden",Path=path,Kind=ResultKind.File}};
                Check(index.SearchAsync("报告","items",1,CancellationToken.None,false,null,null,usage,hidden).GetAwaiter().GetResult().Single().Path!=path,"NTFS hidden used item cannot consume limit",ref checks);
                hidden=new[]{new HiddenResult{Name="notes",Path="Q:\\Projects\\notes",Kind=ResultKind.Folder,IncludeChildren=true}};
                Check(index.SearchAsync("boundary","items",10,CancellationToken.None,false,null,null,usage,hidden).GetAwaiter().GetResult().Single().Path.Contains("notes2"),"NTFS folder hide boundary",ref checks);
                Check(index.SearchAsync("Projects\\notes2\\boundary","items",10,CancellationToken.None,false,null).GetAwaiter().GetResult().Count==1,"optimized query keeps cross-boundary paths",ref checks);
                Check(index.SearchAsync(String.Join(" ",Enumerable.Repeat("Projects",70).Concat(new[]{"报告-0999"})),"items",10,CancellationToken.None,false,null).GetAwaiter().GetResult().Count==1,"long multi-token query keeps path coverage",ref checks);
                using(var cancelled=new CancellationTokenSource()) {
                    var tasks=new List<Task<List<SearchResult>>>();for(int i=0;i<20;i++)tasks.Add(index.SearchAsync("报告","items",60,cancelled.Token,false,null));cancelled.Cancel();
                    foreach(var task in tasks)try{task.GetAwaiter().GetResult();}catch(OperationCanceledException){}
                    Check(index.SearchAsync("报告-0999","items",60,CancellationToken.None,false,null).GetAwaiter().GetResult().Single().Path==path,"latest query proceeds after cancelled queue",ref checks);
                }
                index.ApplyChangesAsync("Q:\\","v03",1,2,new List<NtfsEntryChange>{new NtfsEntryChange{Entry=E(12,10,"moved",true)}},CancellationToken.None).GetAwaiter().GetResult();
                Check(index.SearchAsync("moved boundary","items",10,CancellationToken.None,false,null).GetAwaiter().GetResult().Single().Path.Contains("moved"),"query parent cache never survives directory rename",ref checks);
                index.ApplyChangesAsync("Q:\\","v03",1,3,new List<NtfsEntryChange>{new NtfsEntryChange{Entry=E(3000,10,"报告",false)}},CancellationToken.None).GetAwaiter().GetResult();
                Check(index.SearchAsync("报告","items",1,CancellationToken.None,false,null,null,usage).GetAwaiter().GetResult().Single().Name=="报告","usage never outranks exact filename",ref checks);
            }
            return checks+" version 0.3 checks passed. Fixture: "+root;
            }
            finally
            {
                try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch { }
            }
        }
        private static SearchResult App(string name) { return new SearchResult{Name=name,Path="shell:AppsFolder\\fixture-"+name,Kind=ResultKind.App}; }
        private static NtfsEntry E(ulong id,ulong parent,string name,bool directory) { return new NtfsEntry{Id=id,ParentId=parent,Name=name,Attributes=directory?0x10u:0x20u}; }
        private static List<SearchResult> Find(SearchEngine engine,string text,string filter) { return engine.SearchAsync(text,filter,100,CancellationToken.None).GetAwaiter().GetResult(); }
        private static void Check(bool condition,string name,ref int checks) { if(!condition)throw new InvalidOperationException("0.3 check failed: "+name);checks++; }
    }
}

