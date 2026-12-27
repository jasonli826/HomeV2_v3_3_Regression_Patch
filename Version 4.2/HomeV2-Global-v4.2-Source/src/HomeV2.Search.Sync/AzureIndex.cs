using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using HomeV2.Search.Domain;
using HomeV2.Search.Application;
using HomeV2.Search.Infrastructure.Azure;
using HomeV2.Search.Infrastructure.Configuration;

namespace HomeV2.Search.Sync
{
    internal sealed class AzureIndex : IIndex
    {
        readonly Func<Uri,JObject,JObject> request;
        readonly Action<int> delay;
        readonly bool enabled;
        readonly string root = Settings.Endpoint + "/indexes('" + Settings.Index + "')";
        const string Version = "?api-version=" + AzureSearchPaging.ApiVersion;
        internal AzureIndex(Func<Uri,JObject,JObject> request, bool enabled, Action<int> delay = null)
        {
            this.request=request;
            this.enabled=enabled;
            this.delay=delay ?? Thread.Sleep;
        }

        // Only explicit setup/initialization can create the fixed global resources.
        internal bool Prepare(bool create)
        {
            var indexUri=new Uri(root+Version);
            var mapUri=new Uri(Settings.Endpoint+"/synonymmaps('"+Settings.Map+"')"+Version);
            var schema=request(indexUri,null);
            var map=request(mapUri,null);
            if(schema!=null)
            {
                if ((string)schema["name"]!=Settings.Index) throw new InvalidOperationException("Wrong index.");
                CheckIndex(schema);
                if(map==null) throw new InvalidOperationException("Existing index is missing its synonym map.");
            }
            if(map!=null)
            {
                if ((string)map["name"]!=Settings.Map) throw new InvalidOperationException("Wrong synonym map.");
                CheckMap(map);
            }
            if(schema!=null) return true;
            if(!create) return false;
            if(!enabled) throw new InvalidOperationException("Read-only run.");
            Settings.RequireWrite(false);
            if(map==null)
            {
                request(new Uri(Settings.Endpoint+"/synonymmaps"+Version),SearchIndexDefinition.SynonymMap());
                CheckMap(request(mapUri,null) ?? throw new InvalidOperationException("Map creation failed."));
            }
            request(new Uri(Settings.Endpoint+"/indexes"+Version),SearchIndexDefinition.Index());
            if(!Prepare(false)) throw new InvalidOperationException("Index creation failed.");
            return true;
        }

        public long Count()
        {
            var result=request(AzureSearchPaging.SearchUri,new JObject { ["search"]="*",["count"]=true,
                ["select"]="id",["top"]=0,["minimumCoverage"]=100 });
            var count=result["@odata.count"];
            if(count==null || count.Type!=JTokenType.Integer || (long)count<0)
                throw new InvalidOperationException("Missing Azure count.");
            return (long)count;
        }

        private static void CheckMap(JObject map)
        {
            if ((string)map["format"] != "solr" || ((string)map["synonyms"] ?? "").Replace("\r\n", "\n").Trim() != SearchIndexDefinition.Rules)
                throw new InvalidOperationException("Dedicated synonym map differs; stop.");
        }

        /// <summary>Checks every field and scoring weight, rejecting incompatible existing indexes.</summary>
        private static void CheckIndex(JObject index)
        {
            var expected = SearchIndexDefinition.Index();
            var actual = index["fields"] as JArray;
            if (actual == null || actual.Count != ((JArray)expected["fields"]).Count) throw new InvalidOperationException("Index field count differs.");
            foreach (var field in expected["fields"])
            {
                var found = actual.FirstOrDefault(f => (string)f["name"] == (string)field["name"]);
                if (found == null || new[] { "type", "key", "searchable", "filterable", "facetable", "sortable", "retrievable" }.Any(k => !JToken.DeepEquals(found[k], field[k])) ||
                    (field["analyzer"] != null && (string)found["analyzer"] != (string)field["analyzer"]) ||
                    !JToken.DeepEquals(found["synonymMaps"] as JArray ?? new JArray(), field["synonymMaps"] as JArray ?? new JArray()))
                    throw new InvalidOperationException("Index field differs: " + field["name"]);
            }
            var profile = index["scoringProfiles"]?.FirstOrDefault(p => (string)p["name"] == "library");
            if (profile == null || ((JObject)expected["scoringProfiles"][0]["text"]["weights"]).Properties().Any(p => (double?)profile["text"]?["weights"]?[p.Name] != (double)p.Value) ||
                (string)index["similarity"]?["@odata.type"] != "#Microsoft.Azure.Search.BM25Similarity")
                throw new InvalidOperationException("Index scoring or similarity differs; no overwrite.");
        }

        public Resource[] Read(string[] ids)
        {
            var allowed=new HashSet<string>(ids,StringComparer.Ordinal);
            if(ids.Length<1 || ids.Length>1000 || ids.Length!=allowed.Count || ids.Any(s=>!Guid.TryParseExact(s,"D",out _)))
                throw new InvalidOperationException("Invalid catalogue ID batch.");
            // Each query is bounded by its SQL page. No full-index skip limit.
            var query = new JObject { ["search"]="*", ["orderby"]="id asc", ["minimumCoverage"]=100,
                ["filter"]="search.in(id,'"+String.Join(",",ids)+"',',')",
                ["select"]="id," + String.Join(",", Metadata.Fields) };
            var rows=AzureSearchPaging.ReadAll(query,ids.Length,allowed,(uri,body)=>request(uri,body));
            return rows.Select(r=>new Resource {Id=(string)r["id"],
                Fields=Metadata.Fields.ToDictionary(f=>f,f=>ReadField(r[f]))}).ToArray();
        }

        static string[] ReadField(JToken token)
        {
            var values=token as JArray;
            if (values==null || values.Any(v=>v.Type!=JTokenType.String)) throw new InvalidOperationException("Incomplete Azure field.");
            return values.Values<string>().ToArray();
        }

        internal static bool Retryable(int code)
        {
            return code==408 || code==409 || code==422 || code==429 || code==500 || code==502 || code==503 || code==504;
        }

        public void Upload(Resource[] changes)
        {
            if(!enabled) throw new InvalidOperationException("Read-only run.");
            Settings.RequireWrite(true);
            // Plan every batch first. The Azure byte limit includes JSON escaping and the envelope.
            const int cap=12*1024*1024;
            var batches=new List<List<JObject>>();
            var batch=new List<JObject>();
            int bytes=32;
            foreach(var row in changes)
            {
                var doc=SearchIndexDefinition.Document(row);
                doc["@search.action"]="upload";
                int size=Encoding.UTF8.GetByteCount(doc.ToString(Formatting.None))+1;
                if(size>cap-32) throw new InvalidOperationException("Oversized document.");
                if(batch.Count==500 || bytes+size>cap)
                {
                    batches.Add(batch);
                    batch=new List<JObject>();
                    bytes=32;
                }
                batch.Add(doc);
                bytes+=size;
            }
            if(batch.Count>0) batches.Add(batch);
            foreach(var group in batches) SendBatch(group);
        }

        void SendBatch(List<JObject> pending)
        {
            for(int attempt=0;attempt<4;attempt++)
            {
                if(attempt>0) delay(1000 << (attempt-1));
                var reply=request(new Uri(root+"/docs/search.index"+Version),
                    new JObject { ["value"]=new JArray(pending) });
                var results=reply["value"] as JArray;
                if(results==null || results.Count!=pending.Count) throw new InvalidOperationException("Incomplete Azure upload response.");
                var byId=pending.ToDictionary(d=>(string)d["id"],StringComparer.Ordinal);
                var again=new List<JObject>();
                foreach(var status in results)
                {
                    string key=(string)status["key"];
                    JObject doc;
                    if(key==null || !byId.TryGetValue(key,out doc)) throw new InvalidOperationException("Unexpected or duplicate Azure acknowledgement.");
                    byId.Remove(key);
                    int code=(int?)status["statusCode"] ?? 0;
                    if((bool?)status["status"]==true && (code==200 || code==201)) continue;
                    if(!Retryable(code)) throw new InvalidOperationException("Document failed HTTP "+code+". Check partial writes.");
                    again.Add(doc);
                }
                if(again.Count==0) return;
                pending=again;
            }
            throw new InvalidOperationException("Azure document retries exhausted. Check partial writes.");
        }
    }
}
