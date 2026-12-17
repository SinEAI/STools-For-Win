#nullable disable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace STools.Features.Search
{
    public static class Version04Tests
    {
        private static void Check(bool value,string message,ref int count) { if(!value)throw new Exception("V0.4: "+message);count++; }
        private static SearchResult App(string name,string path) { return new SearchResult{Name=name,Path=path,Kind=ResultKind.App,Id=SearchResult.CreateId(ResultKind.App,path)}; }
        public static string Run()
        {
            int count=0;
            Check(InteractionPolicy.ApplicationQuery("w'x",true)=="wx","interim initials with separator",ref count);
            Check(InteractionPolicy.ApplicationQuery("w\u2019x",true)=="wx","curly syllable separator",ref count);
            Check(InteractionPolicy.ApplicationQuery("w'x",false)=="w'x","committed apostrophe literal",ref count);
            Check(InteractionPolicy.ApplicationQuery("C:\\O'Brien\\wx",true)=="C:\\O'Brien\\wx","composition must not alter paths",ref count);
            Check(InteractionPolicy.ApplicationQuery("微信",true)=="微信","Chinese preview untouched",ref count);
            Check(IndexAccess.ValidPipe("WinSearch.Ntfs.42."+new string('a',32),42),"well formed pipe",ref count);
            Check(IndexAccess.PrincipalMatches(System.Security.Principal.WindowsIdentity.GetCurrent().Name,IndexAccess.OwnerSid),"scheduler account-name normalization",ref count);
            Check(!IndexAccess.PrincipalMatches(System.Security.Principal.WindowsIdentity.GetCurrent().Name,"S-1-5-18"),"scheduler wrong identity rejected",ref count);
            foreach(string value in new[]{"WinSearch.Ntfs.42.a","WinSearch.Ntfs.43."+new string('a',32),"WinSearch.Ntfs.42."+new string('a',32)+" --setup-index-access","\\\\remote\\pipe"})
                Check(!IndexAccess.ValidPipe(value,42),"reject ambiguous/injected worker request",ref count);
            var schedule=new NtfsUpdateSchedule();Check(schedule.DelayMilliseconds(true)==2000,"foreground delay",ref count);
            for(int i=0;i<5;i++)schedule.Observe(false);
            Check(schedule.DelayMilliseconds(false)==30000,"quiet background backoff",ref count);
            schedule.Observe(true);Check(schedule.DelayMilliseconds(false)==5000,"changes reset backoff",ref count);
            schedule.Wake();Check(schedule.DelayMilliseconds(true)==2000,"wake foreground",ref count);
            SearchResult first=App("微信","shell:AppsFolder\\v04-wechat"),second=App("微信企业版","shell:AppsFolder\\v04-wecom");
            var added=App("微信测试","shell:AppsFolder\\v04-test");
            var stable=InteractionPolicy.StableResults(new[]{second,first},new List<SearchResult>{added,first,second});
            Check(stable[0].Id==second.Id && stable[1].Id==first.Id && stable[2].Id==added.Id,"navigation order stable when fresh candidates arrive",ref count);
            Check(!InteractionPolicy.StableResults(new[]{second,first},new List<SearchResult>{first}).Any(x=>x.Id==second.Id),"removed rows not retained",ref count);
            string fixture=Path.Combine(Path.GetTempPath(),"SSearch-v04-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(fixture);
            string files=Path.Combine(fixture,"files");Directory.CreateDirectory(files);
            File.WriteAllText(Path.Combine(files,"O'Brien.txt"),"fixture");
            using(var engine=new SearchEngine(Path.Combine(fixture,"state")))
            {
                engine.InitializeAsync().GetAwaiter().GetResult();
                var noisy=App("微信 更新程序","shell:AppsFolder\\v04-updater");
                var uninstall=App("卸载微信","shell:AppsFolder\\v04-uninstall");
                engine.ReplaceApplicationsAsync(new[]{second,noisy,uninstall,first}).GetAwaiter().GetResult();
                for(int i=0;i<10;i++)engine.RecordUsage(noisy);
                Check(engine.SearchAsync("微信","apps",1,CancellationToken.None,true).GetAwaiter().GetResult().Single().Id==first.Id,"auxiliary cannot consume top-k",ref count);
                Check(engine.SearchAsync("wx","apps",1,CancellationToken.None,true).GetAwaiter().GetResult().Single().Id==first.Id,"preview alias priority",ref count);
                Check(engine.SearchAsync("更新","apps",1,CancellationToken.None,true).GetAwaiter().GetResult().Single().Id==noisy.Id,"explicit update query keeps updater",ref count);
                Check(engine.SearchAsync("卸载","apps",1,CancellationToken.None,true).GetAwaiter().GetResult().Single().Id==uninstall.Id,"explicit uninstall query keeps uninstaller",ref count);
                Check(engine.NeedsReconciliation(new[]{files},TimeSpan.FromDays(1)),"unindexed volume scheduled",ref count);
                engine.ReindexAsync(new[]{files},null,CancellationToken.None).GetAwaiter().GetResult();
                Check(!engine.NeedsReconciliation(new[]{files},TimeSpan.FromDays(1)),"completed scan persists daily deadline",ref count);
                Check(engine.SearchAsync("O'Brien","files",10,CancellationToken.None,true).GetAwaiter().GetResult().Count==1,"file apostrophe remains searchable",ref count);
                engine.StartWatching(new[]{files},null);
                string old=Path.Combine(files,"v04-created.txt"),renamed=Path.Combine(files,"v04-renamed.txt");
                File.WriteAllText(old,"test");
                Wait(delegate{return engine.SearchAsync("v04-created","files",10,CancellationToken.None,true).GetAwaiter().GetResult().Count==1;});count++;
                File.Move(old,renamed);
                Wait(delegate{return engine.SearchAsync("v04-renamed","files",10,CancellationToken.None,true).GetAwaiter().GetResult().Count==1 && engine.SearchAsync("v04-created","files",10,CancellationToken.None,true).GetAwaiter().GetResult().Count==0;});count++;
                File.Delete(renamed);
                Wait(delegate{return engine.SearchAsync("v04-renamed","files",10,CancellationToken.None,true).GetAwaiter().GetResult().Count==0;});count++;
                for(int i=0;i<200;i++)File.WriteAllText(Path.Combine(files,"v04-burst-"+i+".txt"),"test");
                Wait(delegate{return engine.SearchAsync("v04-burst","files",200,CancellationToken.None,true).GetAwaiter().GetResult().Count==200;});count++;
                IndexMaintenance.SearchVisible=true;
                using(var cancel=new CancellationTokenSource())
                {
                    Task maintenance=engine.ReindexAsync(new[]{files},null,cancel.Token,true);
                    try
                    {
                        Wait(delegate{return engine.Status.IsIndexing;});
                        string paused=Path.Combine(files,"v04-paused-live.txt");
                        File.WriteAllText(paused,"live while reconciliation is paused");
                        Wait(delegate{return engine.SearchAsync("v04-paused-live","files",10,CancellationToken.None,true).GetAwaiter().GetResult().Count==1;});count++;
                        string moved=Path.Combine(files,"v04-paused-renamed.txt");File.Move(paused,moved);
                        Wait(delegate{return engine.SearchAsync("v04-paused-renamed","files",10,CancellationToken.None,true).GetAwaiter().GetResult().Count==1 && engine.SearchAsync("v04-paused-live","files",10,CancellationToken.None,true).GetAwaiter().GetResult().Count==0;});count++;
                        File.Delete(moved);
                        Wait(delegate{return engine.SearchAsync("v04-paused-renamed","files",10,CancellationToken.None,true).GetAwaiter().GetResult().Count==0;});count++;
                    }
                    finally
                    {
                        cancel.Cancel();
                        try{maintenance.GetAwaiter().GetResult();}catch(OperationCanceledException){}
                        IndexMaintenance.SearchVisible=false;
                    }
                    Check(maintenance.IsCanceled,"paused reconciliation remains cancellable",ref count);
                }
                engine.ReindexAsync(new[]{files},null,CancellationToken.None).GetAwaiter().GetResult();
            }
            using(var engine=new SearchEngine(Path.Combine(fixture,"state")))
            {
                engine.InitializeAsync().GetAwaiter().GetResult();
                Check(!engine.NeedsReconciliation(new[]{files},TimeSpan.FromDays(1)),"restart does not traverse already reconciled roots",ref count);
            }
            return count+" version 0.4 checks passed. Fixture: "+fixture;
        }
        private static void Wait(Func<bool> condition)
        {
            DateTime deadline=DateTime.UtcNow.AddSeconds(12);
            while(!condition()){if(DateTime.UtcNow>deadline)throw new Exception("V0.4 event-driven file updates timed out.");Thread.Sleep(80);}
        }
    }
}

