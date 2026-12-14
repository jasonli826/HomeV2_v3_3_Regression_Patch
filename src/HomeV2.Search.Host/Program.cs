using System;
using System.IO;
using System.Linq;
using HomeV2.Search.Application;
using HomeV2.Search.Domain;
using HomeV2.Search.Infrastructure.Azure;
using HomeV2.Search.Infrastructure.Configuration;
using HomeV2.Search.Infrastructure.Sql;
using Newtonsoft.Json;

namespace HomeV2.Search.Host
{
    /// <summary>Composition root; no infrastructure work is performed without an explicit command.</summary>
    internal static class Program
    {
        /// <summary>Dispatches supported commands and reports failures through a nonzero exit code.</summary>
        private static int Main(string[] args)
        {
            try
            {
                if (args.Length == 0 || args[0] == "help")
                {
                    Console.WriteLine("inspect-sql | preflight | setup | seed | verify | compare <keyword> | serve | benchmark <cases.json> [1..10]");
                    return 0;
                }
                string command = args[0];
                if (!new[] { "inspect-sql", "preflight", "setup", "seed", "verify", "compare", "serve", "benchmark" }.Contains(command))
                    throw new ArgumentException("Unknown command; run help.");
                if (command == "compare" ? args.Length != 2 : command == "benchmark" ? args.Length < 2 || args.Length > 3 : args.Length != 1)
                    throw new ArgumentException("Invalid arguments; run help.");
                bool needSql = command != "preflight" && command != "setup";
                bool needAzure = command != "inspect-sql";
                var settings = Settings.Load(needSql, needAzure);
                var sql = needSql ? new SchoolLibrary(settings) : null;
                if (command == "inspect-sql")
                {
                    var resources = ComparisonService.ReadScope(sql);
                    Console.WriteLine("PASS: Table SP and approved metadata SELECT. Main channels: " + resources.Length);
                    foreach (string field in Metadata.Fields) Console.WriteLine(field + ": " + resources.Count(r => r.Fields[field].Length > 0) + " populated channels");
                    Console.WriteLine("No Azure access or SQL writes. Data owner must separately approve exact metadata upload.");
                    return 0;
                }
                using (var cloud = new AzureSearchClient(settings))
                {
                    switch (command)
                    {
                        case "preflight": cloud.Setup(true); return 0;
                        case "setup": cloud.Setup(false); return 0;
                        case "seed":
                            Settings.RequireWrite(true);
                            var scope = ComparisonService.ReadScope(sql);
                            cloud.Seed(scope);
                            if (!Metadata.Equal(scope, ComparisonService.ReadScope(sql))) throw new InvalidOperationException("SQL scope changed during indexing. Stop and reconcile with owner.");
                            return 0;
                    }
                    var service = new ComparisonService(sql, cloud);
                    Console.WriteLine("PASS: live SQL scope and Azure corpus verified. Channels: " + service.Corpus.Length);
                    if (command == "verify") return 0;
                    if (command == "serve") { new DemoServer(service).Run(); return 0; }
                    if (command == "compare")
                    {
                        var result = service.Compare(new SearchRequest { Keyword = args[1] });
                        Console.WriteLine(JsonConvert.SerializeObject(result, Formatting.Indented));
                        return result.Plan.Invalid || result.Outcomes.Any(o => o.Error != null) ? 1 : 0;
                    }
                    int reps = args.Length == 3 ? Int32.Parse(args[2]) : 1;
                    return Benchmark.Run(service, args[1], reps);
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("FAILED: " + ex.Message);
                return 1;
            }
        }
    }
}
