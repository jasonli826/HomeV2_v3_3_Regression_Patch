using System;
using System.IO;
using System.Diagnostics;
using System.Threading;
using System.Net;
using System.Data.SqlClient;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using HomeV2.Search.Application;
using HomeV2.Search.Infrastructure.Configuration;
using HomeV2.Search.Infrastructure.Sql;

[assembly: InternalsVisibleTo("HomeV2.Search.Sync.Tests")]
namespace HomeV2.Search.Sync
{
    internal sealed class Profile
    {
        public string SchoolId { get; set; }
        public string UserId { get; set; }
        public string Index { get; set; }
        public bool AllowUpload { get; set; }
        public int MaxChanges { get; set; }

        public void Check(string region,bool write,out Guid school,out Guid teacher)
        {
            if(!Guid.TryParse(SchoolId,out school)||school==Guid.Empty||!Guid.TryParse(UserId,out teacher)||teacher==Guid.Empty)
                throw new InvalidOperationException("Configure the original school and user GUIDs in sync.json for "+region);
            var usSchool=new Guid("714F2A3B-3637-40EE-A8C9-9199B9246618");
            var usTeacher=new Guid("F151EA3D-341F-46C5-A3F8-46183BE9AA56");
            if(region=="US" ? school!=usSchool||teacher!=usTeacher : school==usSchool||teacher==usTeacher)
                throw new InvalidOperationException("Region and account mismatch.");
            if(region!=Settings.Region || Index!=Settings.Index) throw new InvalidOperationException("Incorrect region or index binding.");
            if(write && !AllowUpload) throw new InvalidOperationException("Upload disabled in sync.json for "+region);
        }
    }

    internal sealed class Options
    {
        public string Authentication { get; set; }
        public bool AllowUntrustedCertificate { get; set; }
        public Profile SG { get; set; }
        public Profile US { get; set; }
    }

    internal static class Program
    {
        static StreamWriter writer;
        static void Log(string text)
        {
            var line=DateTime.UtcNow.ToString("o")+" "+text;
            Console.WriteLine(line);
            if(writer!=null) writer.WriteLine(line);
        }

        static int Main(string[] args)
        {
            if((args.Length!=2 && args.Length!=3) || args[0]!="--region" ||
               (args.Length==3 && args[2]!="--sync" && args[2]!="--dry-run") ||
               (args[1]!="SG" && args[1]!="US" && args[1]!="ALL"))
            {
                Console.WriteLine("HomeV2.Search.Sync.exe --region SG|US|ALL [--dry-run|--sync]");
                return 64;
            }
            bool write=args.Length==3 && args[2]=="--sync";
            string region=args[1];
            try
            {
                // Settings caches the region. ALL therefore runs two isolated processes.
                if(region=="ALL")
                {
                    int exit=0;
                    foreach(var name in new[]{"SG","US"})
                    {
                        var start=new ProcessStartInfo(typeof(Program).Assembly.Location,"--region "+name+(write?" --sync":" --dry-run")){UseShellExecute=false};
                        using(var child=Process.Start(start)) { child.WaitForExit(); exit=Math.Max(exit,child.ExitCode); }
                    }
                    return exit;
                }
                Environment.SetEnvironmentVariable("POC_SEARCH_REGION",region);
                using(var mutex=new Mutex(false,@"Global\HomeV2SearchPOC_Initialization"))
                {
                    try { if(!mutex.WaitOne(0)) { Console.Error.WriteLine("Another job is running."); return 3; } }
                    catch(AbandonedMutexException) { mutex.ReleaseMutex(); Console.Error.WriteLine("Interrupted run. Check state before retry."); return 3; }
                    try { return Execute(region,write); }
                    finally { mutex.ReleaseMutex(); }
                }
            }
            catch(Exception ex) { Console.Error.WriteLine("Launcher error: "+ex.GetType().Name); return 1; }
        }

        static int Execute(string region,bool write)
        {
            var folder=AppDomain.CurrentDomain.BaseDirectory;
            var logs=Path.Combine(folder,"Logs");
            Directory.CreateDirectory(logs);
            foreach(var old in Directory.GetFiles(logs,region+"-????????.log"))
            {
                if(File.GetLastWriteTimeUtc(old)<DateTime.UtcNow.AddDays(-30) &&
                   System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(old),@"^(SG|US)-[0-9]{8}\.log$"))
                    File.Delete(old);
            }
            using(writer=new StreamWriter(Path.Combine(logs,region+"-"+DateTime.UtcNow.ToString("yyyyMMdd")+".log"),true){AutoFlush=true})
            {
                var clock=Stopwatch.StartNew();
                string phase="configuration";
                try
                {
                    Log(region+" "+(write?"SYNC":"DRY RUN")+" target="+Settings.Index);
                    var options=JsonConvert.DeserializeObject<Options>(File.ReadAllText(Path.Combine(folder,"sync.json")),
                        new JsonSerializerSettings { MissingMemberHandling=MissingMemberHandling.Error });
                    Profile p=region=="SG"?options.SG:options.US;
                    if(p==null) throw new InvalidOperationException("Missing region profile.");
                    Guid school,user;
                    p.Check(region,write,out school,out user);
                    if(options.AllowUntrustedCertificate) Log("WARNING: SQL server certificate validation bypassed on staging.");
                    Environment.SetEnvironmentVariable("POC_ALLOW_WRITES",write?"YES":null);
                    Environment.SetEnvironmentVariable("POC_APPROVED_METADATA_UPLOAD",write?"YES":null);
                    ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
                    using(var connection=new Connection(options.Authentication))
                    {
                        phase="identity and Key Vault";
                        var settings=connection.LoadSql(school,user,options.AllowUntrustedCertificate);
                        var sql=new SchoolLibrary(settings);
                        phase="schema and map";
                        var index=new AzureIndex(connection.Request,write);
                        index.Preflight();
                        phase="comparison and sync";
                        var result=new SyncService(()=>ComparisonService.ReadScope(sql),index,Log).Run(write,p.MaxChanges);
                        Log("Exit="+result+" elapsedMs="+clock.ElapsedMilliseconds);
                        return result;
                    }
                }
                catch(SqlException ex) { Log("FAILED SQL number="+ex.Number+" in "+phase); }
                catch(InvalidOperationException ex) { Log("FAILED "+phase+": "+ex.Message); }
                catch(Exception ex) { Log("FAILED "+phase+" ("+ex.GetType().Name+")"); }
                finally
                {
                    Environment.SetEnvironmentVariable("POC_ALLOW_WRITES",null);
                    Environment.SetEnvironmentVariable("POC_APPROVED_METADATA_UPLOAD",null);
                }
                return 1;
            }
        }
    }
}
