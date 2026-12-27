using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using Newtonsoft.Json;
using HomeV2.Search.Domain;
using HomeV2.Search.Infrastructure.Azure;

namespace HomeV2.Search.Sync
{
    internal interface IIndex
    {
        long Count();
        Resource[] Read(string[] ids);
        void Upload(Resource[] changes);
    }

    internal sealed class SyncService
    {
        private readonly Func<IEnumerable<Resource[]>> readSql;
        private readonly IIndex index;
        private readonly Action<string> log;
        private readonly Action<int> delay;

        internal SyncService(Func<IEnumerable<Resource[]>> readSql, IIndex index, Action<string> log, Action<int> delay=null)
        {
            this.readSql=readSql;
            this.index=index;
            this.log=log;
            this.delay=delay ?? Thread.Sleep;
        }

        // Retain only page signatures between passes, never a full catalogue of document bodies.
        private sealed class Plan
        {
            internal long Total, Existing, Added, Changed, Matched;
            internal long Extra { get { return Existing-Matched; } }
            internal readonly List<string> Sql=new List<string>(), Azure=new List<string>();
        }

        static string Signature(IEnumerable<Resource> rows)
        {
            using (var sha=SHA256.Create())
            {
                foreach(var row in rows.OrderBy(x=>x.Id,StringComparer.Ordinal))
                {
                    var data=Encoding.UTF8.GetBytes(SearchIndexDefinition.Document(row).ToString(Formatting.None)+"\n");
                    sha.TransformBlock(data,0,data.Length,data,0);
                }
                sha.TransformFinalBlock(new byte[0],0,0);
                return Convert.ToBase64String(sha.Hash);
            }
        }

        Plan Scan(bool exists,Plan approved=null)
        {
            var result=new Plan { Existing=exists?index.Count():0 };
            if(approved!=null && approved.Existing!=result.Existing)
                throw new InvalidOperationException("Azure count changed. Recheck the catalogue.");
            System.Data.SqlTypes.SqlGuid? previous=null;
            foreach(var page in readSql())
            {
                if(page==null || page.Length==0 || page.Length>1000) throw new InvalidOperationException("Bad SQL page.");
                var ids=page.Select(r=>r.Id).ToArray();
                foreach(var row in page)
                {
                    Guid key;
                    if(!Guid.TryParseExact(row.Id,"D",out key) || key==Guid.Empty || row.Id!=key.ToString("D") ||
                       Metadata.Fields.Any(f=>!row.Fields.ContainsKey(f) || row.Fields[f]==null || row.Fields[f].Any(v=>v==null)))
                        throw new InvalidOperationException("Invalid SQL document.");
                    var next=new System.Data.SqlTypes.SqlGuid(key);
                    if(previous.HasValue && next.CompareTo(previous.Value)<=0)
                        throw new InvalidOperationException("Repeated or unordered SQL channel.");
                    previous=next;
                }
                if(ids.Distinct(StringComparer.Ordinal).Count()!=ids.Length) throw new InvalidOperationException("Duplicate SQL document.");
                var stored=exists?index.Read(ids):new Resource[0];
                var current=stored.ToDictionary(r=>r.Id,StringComparer.Ordinal);
                var sqlHash=Signature(page);
                var azureHash=Signature(stored);
                int n=result.Sql.Count;
                if(approved!=null && (n>=approved.Sql.Count || approved.Sql[n]!=sqlHash || approved.Azure[n]!=azureHash))
                    throw new InvalidOperationException("Page changed after planning. Check for partial writes and rerun.");
                result.Sql.Add(sqlHash);
                result.Azure.Add(azureHash);
                result.Total+=page.Length;
                result.Matched+=stored.Length;
                var pending=new List<Resource>();
                foreach(var row in page)
                {
                    Resource old;
                    if(!current.TryGetValue(row.Id,out old)) result.Added++;
                    else if(!Metadata.Equal(new[]{row},new[]{old})) result.Changed++;
                    else continue;
                    pending.Add(row);
                }
                if(approved!=null && pending.Count>0) index.Upload(pending.ToArray());
            }
            if(result.Total==0) throw new InvalidOperationException("Empty SQL catalogue. No deletion permitted.");
            if(approved!=null && result.Total!=approved.Total) throw new InvalidOperationException("SQL size changed during write.");
            if(approved==null && exists && index.Count()!=result.Existing)
                throw new InvalidOperationException("Azure count changed during comparison. Rerun dry run.");
            return result;
        }

        internal int Run(string mode,bool exists,int limit)
        {
            bool dry=mode=="--dry-run";
            if(!dry && mode!="--sync" && mode!="--initialize") throw new InvalidOperationException("Unknown mode.");
            if(!exists && !dry) throw new InvalidOperationException("Missing global index. Use --initialize.");
            var plan=Scan(exists);
            log(String.Format("SQL={0} Azure={1} new={2} changed={3} AzureOnlyEstimate={4} unchanged={5}",
                plan.Total,plan.Existing,plan.Added,plan.Changed,plan.Extra,plan.Matched-plan.Changed));
            if(!exists) log("Global index absent. First load required.");
            if((mode=="--initialize" && (plan.Total>limit || plan.Changed>0)) || plan.Extra!=0 || plan.Added+plan.Changed>limit || limit<1)
            {
                log("REVIEW: check Azure-only rows, first-load conflicts or limits. No document writes.");
                return 2;
            }
            if(dry) { log("Dry run completed. No writes."); return 0; }
            if(mode=="--sync" && plan.Existing==0) throw new InvalidOperationException("Empty target. Use --initialize.");
            if(plan.Added+plan.Changed==0) { log("Already aligned."); return 0; }
            Scan(true,plan);
            for(int attempt=0;attempt<6;attempt++)
            {
                if(attempt>0) delay(5000);
                if(index.Count()!=plan.Total) continue;
                var verify=Scan(true);
                if(!verify.Sql.SequenceEqual(plan.Sql)) throw new InvalidOperationException("SQL changed during verification. Rerun.");
                if(verify.Extra==0 && verify.Added+verify.Changed==0)
                {
                    log("Verified full catalogue. Uploaded="+(plan.Added+plan.Changed)+" deleted=0");
                    return 0;
                }
            }
            throw new InvalidOperationException("Post-write verification failed. Check partial writes and rerun dry run.");
        }
    }
}
