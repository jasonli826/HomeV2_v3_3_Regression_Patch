using System;
using System.Data.SqlClient;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Net;
using Newtonsoft.Json;
using HomeV2.Search.Infrastructure.Configuration;
using HomeV2.Search.Infrastructure.Sql;

[assembly: InternalsVisibleTo("HomeV2.Search.Sync.Tests")]
namespace HomeV2.Search.Sync
{
    internal sealed class Options
    {
        public string Authentication { get; set; }
        public bool AllowUntrustedCertificate { get; set; }
        public string Index { get; set; }
        public bool AllowUpload { get; set; }
        public bool AllowCreate { get; set; }
        public int PageSize { get; set; }
        public int MaxChanges { get; set; }
        public int MaxInitialDocuments { get; set; }

        internal void Validate(string mode)
        {
            if (Index!=Settings.Index) throw new InvalidOperationException("Incorrect index. Only global v4 is allowed.");
            if (PageSize<1 || PageSize>1000 || MaxInitialDocuments<1 || MaxChanges<1)
                throw new InvalidOperationException("Check page size and change limits.");
            if ((mode=="--initialize" || mode=="--setup") && !AllowCreate)
                throw new InvalidOperationException("Resource creation disabled in sync.json.");
            if ((mode=="--initialize" || mode=="--sync") && !AllowUpload)
                throw new InvalidOperationException("Metadata upload disabled in sync.json.");
        }
    }

    internal static class Program
    {
        static StreamWriter writer;
        static void Log(string message)
        {
            string line=DateTime.UtcNow.ToString("o")+" "+message;
            Console.WriteLine(line);
            writer.WriteLine(line);
        }

        static int Main(string[] args)
        {
            if(args.Length>1 || (args.Length==1 && Array.IndexOf(new[]{"--dry-run","--initialize","--setup","--sync"},args[0])<0))
            {
                Console.WriteLine("HomeV2.Search.Sync.exe [--dry-run | --setup | --initialize | --sync]");
                return 64;
            }
            var mode=args.Length==0?"--dry-run":args[0];
            try
            {
                using(var mutex=new Mutex(false,@"Global\HomeV2SearchPOC_Initialization"))
                {
                    try { if(!mutex.WaitOne(0)) { Console.Error.WriteLine("Another job is running."); return 3; } }
                    catch(AbandonedMutexException) { mutex.ReleaseMutex(); Console.Error.WriteLine("Interrupted run. Review first."); return 3; }
                    try { return Execute(mode); }
                    finally { mutex.ReleaseMutex(); }
                }
            }
            catch(Exception ex) { Console.Error.WriteLine("Launcher error: "+ex.GetType().Name); return 1; }
        }

        static int Execute(string mode)
        {
            string folder=AppDomain.CurrentDomain.BaseDirectory;
            var logs=Path.Combine(folder,"Logs");
            Directory.CreateDirectory(logs);
            foreach(var old in Directory.GetFiles(logs,"Global-????????.log"))
                if(File.GetLastWriteTimeUtc(old)<DateTime.UtcNow.AddDays(-30) &&
                   System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(old),@"^Global-[0-9]{8}\.log$")) File.Delete(old);
            using(writer=new StreamWriter(Path.Combine(logs,"Global-"+DateTime.UtcNow.ToString("yyyyMMdd")+".log"),true){AutoFlush=true})
            {
                var clock=Stopwatch.StartNew();
                string phase="configuration";
                try
                {
                    Log(mode+" target="+Settings.Index);
                    var options=JsonConvert.DeserializeObject<Options>(File.ReadAllText(Path.Combine(folder,"sync.json")),
                        new JsonSerializerSettings { MissingMemberHandling=MissingMemberHandling.Error });
                    options.Validate(mode);
                    options.AllowUntrustedCertificate |= Environment.GetEnvironmentVariable("HOMEV2_STAGING_CERT_EXCEPTION")=="YES";
                    bool create=mode=="--initialize" || mode=="--setup";
                    bool upload=mode=="--initialize" || mode=="--sync";
                    Environment.SetEnvironmentVariable("POC_ALLOW_WRITES",create||upload?"YES":null);
                    Environment.SetEnvironmentVariable("POC_APPROVED_METADATA_UPLOAD",upload?"YES":null);
                    ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
                    using(var connection=new Connection(options.Authentication))
                    {
                        phase="schema and map";
                        var index=new AzureIndex(connection.Request,create||upload);
                        bool exists=index.Prepare(create);
                        if(mode=="--setup") { Log("Schema ready. No metadata uploaded."); return 0; }
                        if(mode=="--sync" && !exists) throw new InvalidOperationException("Run --initialize first.");
                        phase="identity and Key Vault";
                        if(options.AllowUntrustedCertificate) Log("WARNING: SQL certificate validation bypassed on staging.");
                        var sql=new SchoolLibrary(connection.LoadSql(options.AllowUntrustedCertificate));
                        phase="global catalogue";
                        var job=new SyncService(()=>sql.ReadCatalogue(options.PageSize),index,Log);
                        int limit=mode=="--initialize" || (mode=="--dry-run" && (!exists || index.Count()==0))
                            ? options.MaxInitialDocuments : options.MaxChanges;
                        int code=job.Run(mode,exists,limit);
                        Log("Exit="+code+" elapsedMs="+clock.ElapsedMilliseconds);
                        return code;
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
