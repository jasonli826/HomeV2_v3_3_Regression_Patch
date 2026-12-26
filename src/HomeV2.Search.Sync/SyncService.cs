using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using HomeV2.Search.Domain;
using HomeV2.Search.Application;

namespace HomeV2.Search.Sync
{
    internal interface IIndex
    {
        Resource[] Read();
        void Upload(Resource[] changes);
    }

    internal sealed class SyncService
    {
        readonly Func<Resource[]> readSql;
        readonly IIndex index;
        readonly Action<string> log;
        readonly Action<int> delay;

        internal SyncService(Func<Resource[]> readSql, IIndex index, Action<string> log, Action<int> delay = null)
        {
            this.readSql = readSql;
            this.index = index;
            this.log = log;
            this.delay = delay ?? Thread.Sleep;
        }

        static Dictionary<string,Resource> Validate(Resource[] rows)
        {
            if (rows == null || rows.Length == 0 || rows.Length > ComparisonService.MaximumResources)
                throw new InvalidOperationException("Expected a populated POC scope of 1 to 5000 channels.");
            var result = new Dictionary<string,Resource>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                Guid id;
                if (row == null || !Guid.TryParseExact(row.Id,"D",out id) || id == Guid.Empty ||
                    id.ToString("D") != row.Id || result.ContainsKey(row.Id) || row.Fields == null ||
                    Metadata.Fields.Any(f => !row.Fields.ContainsKey(f) || row.Fields[f] == null || row.Fields[f].Any(v => v == null)))
                    throw new InvalidOperationException("Invalid, duplicate or incomplete document.");
                result.Add(row.Id,row);
            }
            return result;
        }

        void Recheck(Resource[] source)
        {
            if (!Metadata.Equal(source, readSql()))
                throw new InvalidOperationException("SQL scope changed during sync. Review and rerun.");
        }

        internal int Run(bool write, int limit)
        {
            var source = readSql();
            var sql = Validate(source);
            var current = index.Read();
            var azure = Validate(current);
            var added = source.Where(r => !azure.ContainsKey(r.Id)).ToArray();
            var changed = source.Where(r => azure.ContainsKey(r.Id) &&
                !Metadata.Equal(new[]{r},new[]{azure[r.Id]})).ToArray();
            int extra = current.Count(r => !sql.ContainsKey(r.Id));
            int count = added.Length + changed.Length;
            log(String.Format("SQL={0} Azure={1} new={2} changed={3} AzureOnly={4} unchanged={5}",
                source.Length,current.Length,added.Length,changed.Length,extra,source.Length-count));
            // Single-account SQL visibility cannot prove a catalogue deletion.
            if (extra != 0 || count > limit || limit < 1 || limit > ComparisonService.MaximumResources)
            {
                log("REVIEW: Azure-only documents or change limit exceeded. No writes.");
                return 2;
            }
            if (!write || count == 0)
            {
                log(write ? "Already aligned." : "Dry run. No writes.");
                return 0;
            }
            Recheck(source);
            if (!Metadata.Equal(current,index.Read()))
                throw new InvalidOperationException("Azure changed during planning. No writes.");
            index.Upload(added.Concat(changed).ToArray());
            for (int i=0; i<6; i++)
            {
                if (i>0) delay(5000);
                if (Metadata.Equal(source,index.Read()))
                {
                    Recheck(source);
                    log("Verified full SQL and Azure metadata. Uploaded=" + count + " deleted=0");
                    return 0;
                }
            }
            throw new InvalidOperationException("Verification failed after upload. Run a fresh dry run.");
        }
    }
}
