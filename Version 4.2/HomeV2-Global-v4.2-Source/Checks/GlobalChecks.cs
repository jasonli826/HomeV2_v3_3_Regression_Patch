using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using HomeV2.Search.Application;
using HomeV2.Search.Domain;
using HomeV2.Search.Infrastructure.Azure;
using HomeV2.Search.Infrastructure.Configuration;
using HomeV2.Search.Sync;

class GlobalChecks
{
    static int tests;
    static void Check(bool ok,string name)
    {
        if(!ok) throw new Exception("FAIL "+name);
        Console.WriteLine("PASS "+(++tests)+" "+name);
    }
    static void Reject(Action action,string name)
    {
        try { action(); } catch(InvalidOperationException) { Check(true,name); return; }
        Check(false,name);
    }
    static Resource Row(int i)
    {
        var fields=Metadata.Fields.ToDictionary(f=>f,f=>new string[0]);
        fields["title"]=new[]{"数学 "+i,"2026-12-22T12:00:00Z"};
        fields["grade"]=new[]{"Kindergarten 2"};
        return new Resource { Id="00000000-0000-0000-0000-"+i.ToString("D12"), Fields=fields };
    }
    class Fake : HttpMessageHandler
    {
        public Dictionary<string,JObject> docs=new Dictionary<string,JObject>();
        public JObject schema,map;
        public int writes,failure;
        public bool leak;
        public JObject Request(Uri uri,JObject body)
        {
            string path=uri.AbsolutePath;
            if(body==null) return path.Contains("synonymmaps")?map:schema;
            if(path=="/indexes") return schema=body;
            if(path=="/synonymmaps") return map=body;
            var values=new JArray();
            if(path.EndsWith("search.index"))
            {
                foreach(JObject d in body["value"])
                {
                    string id=(string)d["id"];
                    if((string)d["@search.action"]!="upload") throw new Exception("Wrong action");
                    int code=failure==0?201:failure;
                    failure=0;
                    if(code==201) { writes++; docs[id]=(JObject)d.DeepClone(); docs[id].Remove("@search.action"); }
                    values.Add(new JObject{["key"]=id,["status"]=code==201,["statusCode"]=code});
                }
                return new JObject{["value"]=values};
            }
            if((int)body["top"]==0) return new JObject{["@odata.count"]=docs.Count,["value"]=values};
            string filter=(string)body["filter"];
            if(filter==null || !filter.StartsWith("search.in(id,")) throw new Exception("Missing mandatory scope");
            var ids=filter.Split((char)39)[1].Split(',').Where(docs.ContainsKey).OrderBy(x=>x).ToList();
            if(leak) ids[0]=docs.Keys.First(x=>!ids.Contains(x));
            foreach(string id in ids.Skip((int?)body["skip"]??0).Take((int)body["top"])) values.Add(docs[id].DeepClone());
            return new JObject{["@odata.count"]=ids.Count,["value"]=values};
        }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            var body=request.Content==null?null:JObject.Parse(await request.Content.ReadAsStringAsync());
            return new HttpResponseMessage(HttpStatusCode.OK){Content=new StringContent(Request(request.RequestUri,body).ToString())};
        }
    }
    class School:ISchoolLibrary
    {
        public Resource[] scope;
        public int reads, revokeAt;
        public string lastPhrase;
        public string[] SearchPhrase(string[] ids,string phrase) { lastPhrase=phrase; return ids; }
        public IEnumerable<Resource[]> ReadCatalogue(int size)
        {
            if(++reads==revokeAt) scope=scope.Skip(1).ToArray();
            return scope.Select((r,i)=>new {r,i}).GroupBy(x=>x.i/size).Select(g=>g.Select(x=>x.r).ToArray());
        }
        public EngineResult SearchEnhanced(string[] ids,SearchPlan plan) { return new EngineResult{Hits=ids.Select(id=>new Hit{Id=id}).ToArray()}; }
    }
    static void Main()
    {
        Environment.SetEnvironmentVariable("POC_AZURE_CLI_PATH",null);
        Environment.SetEnvironmentVariable("POC_ALLOW_WRITES","YES");
        Environment.SetEnvironmentVariable("POC_APPROVED_METADATA_UPLOAD","YES");
        Environment.SetEnvironmentVariable("HOMEV2_SQL_USER","simulated");
        Environment.SetEnvironmentVariable("HOMEV2_SQL_PASSWORD","mock;password");
        Environment.SetEnvironmentVariable("POC_SCHOOL_ID",null);
        Environment.SetEnvironmentVariable("POC_USER_ID",null);
        using(var con=new Connection("Environment"))
        {
            var config=con.LoadSql(false);
            var b=new System.Data.SqlClient.SqlConnectionStringBuilder(config.SqlConnection);
            Check(b.Encrypt && !b.TrustServerCertificate && b.Password=="mock;password","ID-free encrypted configuration");
            Check(new System.Data.SqlClient.SqlConnectionStringBuilder(con.LoadSql(true).SqlConnection).TrustServerCertificate,"explicit staging certificate switch");
            Environment.SetEnvironmentVariable("POC_APPROVED_STAGING_READ","YES");
            Environment.SetEnvironmentVariable("POC_APPROVED_SQL_SERVER",b.DataSource);
            Environment.SetEnvironmentVariable("POC_SQL_CONNECTION_STRING",config.SqlConnection);
            Environment.SetEnvironmentVariable("AZURE_SEARCH_TOKEN","test");
            var hostSettings=Settings.Load(true,true);
            Check(hostSettings.Token=="test" && hostSettings.SqlConnection==config.SqlConnection,"ID-free host with SQL and Search");
            Environment.SetEnvironmentVariable("POC_SCHOOL_ID","invalid-old-id");
            Environment.SetEnvironmentVariable("POC_USER_ID","invalid-old-id");
            Check(Settings.Load(true,true).Token=="test","stale identity ignored");
            Environment.SetEnvironmentVariable("POC_SCHOOL_ID",null);
            Environment.SetEnvironmentVariable("POC_USER_ID",null);
        }
        var options=new Options{Index=Settings.Index,PageSize=500,MaxChanges=250,MaxInitialDocuments=6000};
        Reject(()=>options.Validate("--initialize"),"creation off by default");
        Reject(()=>options.Validate("--sync"),"upload off by default");
        options.Index="homev2-library-compare-poc-v3";
        Reject(()=>options.Validate("--dry-run"),"legacy target blocked");
        Environment.SetEnvironmentVariable("POC_SEARCH_REGION","obsolete");
        Environment.SetEnvironmentVariable("AZURE_SEARCH_TOKEN","mock");
        var host=Settings.Load(false,true);
        Check(host.Token=="mock" && Settings.Index=="homev2-library-compare-poc-global-v4","one global host target despite old environment");
        Environment.SetEnvironmentVariable("POC_SEARCH_REGION",null);
        var f=new Fake();
        var idx=new AzureIndex(f.Request,true,n=>{});
        var rows=Enumerable.Range(1,5501).Select(Row).ToArray();
        Func<IEnumerable<Resource[]>> pages=()=>rows.Select((r,n)=>new{r,n}).GroupBy(x=>x.n/500).Select(g=>g.Select(x=>x.r).ToArray());
        var job=new SyncService(pages,idx,Console.WriteLine,n=>{});
        Check(!idx.Prepare(false) && job.Run("--dry-run",false,6000)==0 && f.schema==null && f.map==null,"dry run on missing index");
        Check(idx.Prepare(true) && f.docs.Count==0,"create map and schema only");
        Check(job.Run("--initialize",true,5000)==2 && f.writes==0,"initial size cap");
        f.failure=429;
        Check(job.Run("--initialize",true,6000)==0 && f.writes==5501,"5501 documents and retry failed item only");
        Check(job.Run("--sync",true,250)==0 && f.writes==5501,"unchanged rerun");
        rows[0].Fields["title"]=new[]{"New book"};
        f.docs.Remove(rows[1].Id);
        Check(job.Run("--sync",true,1)==2 && f.writes==5501,"limit blocks before upload");
        Check(job.Run("--sync",true,2)==0 && f.writes==5503,"update plus missing document");
        var small=new SyncService(()=>new[]{rows.Take(5).ToArray()},idx,Console.WriteLine);
        Check(small.Run("--sync",true,250)==2 && f.docs.Count==5501,"extra rows trigger review without deletion");
        Reject(()=>new SyncService(()=>new Resource[0][],idx,Console.WriteLine).Run("--sync",true,10),"empty source");
        Reject(()=>new SyncService(()=>new[]{new[]{Row(1)},new[]{Row(1)}},idx,Console.WriteLine).Run("--dry-run",true,10),"duplicate across pages");
        f.failure=400;
        Reject(()=>idx.Upload(new[]{Row(1)}),"permanent item failure");
        Reject(()=>new AzureIndex(f.Request,false).Upload(new[]{Row(1)}),"read only");
        Check(SearchScope.MatchesGradeLabel("Kindergarten 2","K") && !SearchScope.MatchesGradeLabel("Kindergarten 2","2"),"K alias independent of school");
        Reject(()=>ComparisonService.ReadScope(new School{scope=new Resource[0]}),"empty catalogue");
        Reject(()=>ComparisonService.ReadScope(new School{scope=new[]{Row(1),Row(1)}}),"duplicate catalogue");
        using(var cloud=new AzureSearchClient(f,"mock"))
        {
            cloud.Preflight();
            var mixed=new School{scope=rows};
            var service=new ComparisonService(mixed,cloud);
            Check(service.Corpus.Length==5501,"global host above former 5000 limit");
            var grades=new[]{"Kindergarten 2","Primary 1","Grade 1","Grade 2","Grade 3","Grade 4","Grade 5","Secondary 1","Grade K","Grade 10"};
            for(int j=0;j<grades.Length;j++) rows[j].Fields["grade"]=new[]{grades[j]};
            idx.Upload(rows.Take(grades.Length).ToArray());
            mixed.scope=rows.Take(3848).ToArray();
            foreach(var test in new Dictionary<string,int>{{"K",3840},{"kindergarten",3840},{"Grade K",3840},{"Kindergarten 2",3840},{"1",2},{"grade 2",1},{"grade 3",1},{"4",1},{"grade 5",1},{"sec 1",1},{"pri 1",1},{"grade 10",1},{"grade 6",0}})
            {
                var response=service.Compare(new SearchRequest{Keyword=test.Key});
                Check(response.CorpusCount==3848 && !response.Plan.Invalid && response.Outcomes.All(x=>x.Error==null && x.Hits.Length==test.Value)
                    && mixed.lastPhrase=="","combined catalogue: "+test.Key);
            }
            var all=service.Compare(new SearchRequest{Keyword=""});
            Check(all.Outcomes.All(o=>o.Error==null && o.Hits.Length==3848),"unfiltered comparison across all pages");
            var filtered=service.Compare(new SearchRequest{Keyword="K",Filters=new Dictionary<string,string>{{"grade","Grade K"}}});
            Check(filtered.Outcomes.All(x=>x.Hits.Length==1 && x.Hits[0].Id==rows[8].Id),"K with explicit filter");
            mixed.scope=rows.Take(10).ToArray();
            service.Compare(new SearchRequest{Keyword="My pals are here"});
            Check(mixed.lastPhrase=="My pals are here","literal phrase kept intact");
            service.Compare(new SearchRequest{Keyword="K My pals are here"});
            Check(mixed.lastPhrase=="My pals are here","mixed grade and phrase");
            mixed.revokeAt=mixed.reads+3;
            Reject(()=>service.Compare(new SearchRequest{Keyword="K"}),"catalogue changed during search");
            service.GetFilterOptions();
            Check(service.Corpus.Length==9,"removed catalogue row hidden");
            mixed.revokeAt=mixed.reads+2;
            Reject(()=>service.GetFilterOptions(),"catalogue changed during filter refresh");
            f.leak=true;
            Reject(()=>cloud.Verify(rows.Take(2).ToArray()),"out of scope Azure ID");
            f.leak=false;
            Reject(()=>cloud.Verify(new[]{Row(1)}),"changed metadata");
            Reject(()=>cloud.Verify(new[]{Row(9999)}),"missing document");
        }
        var books=new[]{Row(1),Row(2),Row(3)};
        books[0].Fields["title"]=new[]{"Mathematics Pupil Book 1A"};
        books[1].Fields["title"]=new[]{"Mathematics Pupil Book 1B"};
        books[2].Fields["title"]=new[]{"Mathematics Pupil Book 1"};
        books[1].Fields["keywords"]=new[]{"pupil book 1a"};
        foreach(var q in new[]{"pupil book 1a","1A pupil book","pupil book 1 A"})
        {
            var p=QueryParser.Parse(new SearchRequest{Keyword=q},books);
            Check(!p.Invalid && SearchScope.CandidateIds(books,p).SequenceEqual(new[]{books[0].Id}),"volume isolation "+q);
        }
        var mpah=QueryParser.Parse(new SearchRequest{Keyword="MPAH"},books);
        Check(mpah.Alternatives.Any(a=>a.Contains("my pals are here")),"series abbreviation");
        Check(QueryParser.Parse(new SearchRequest{Keyword="grade 4 grade 5"},books).Invalid,"conflicting grades");
        var partial=new Fake();
        var target=new AzureIndex(partial.Request,true,n=>{});
        var job2=new SyncService(()=>new[]{books},target,Console.WriteLine,n=>{});
        partial.docs.Add(books[0].Id,SearchIndexDefinition.Document(books[0]));
        Check(job2.Run("--initialize",true,3)==0 && partial.writes==2,"resume interrupted first load");
        books[0].Fields["title"]=new[]{"Updated"};
        Check(job2.Run("--initialize",true,3)==2 && partial.writes==2,"initialization cannot replace existing documents");
        int calls=0;
        var unstable=new SyncService(()=>{if(++calls==2) books[1].Fields["title"]=new[]{"Changed during run"}; return new[]{books};},target,Console.WriteLine);
        Reject(()=>unstable.Run("--sync",true,3),"source changed before write");
        Check(partial.writes==2,"unstable page never uploaded");
        Reject(()=>AzureSearchPaging.ValidateContinuation("https://outside.invalid/docs/search"),"unapproved page destination");
        f.map["synonyms"]="wrong";
        Reject(()=>idx.Prepare(true),"incompatible map preserved");
        Console.WriteLine("Completed "+tests+" checks.");
    }
}
