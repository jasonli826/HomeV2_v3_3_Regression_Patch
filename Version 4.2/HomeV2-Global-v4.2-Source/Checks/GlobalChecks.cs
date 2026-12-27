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
        public string[] SearchCurrent(string keyword)
        {
            if(++reads==revokeAt) scope=scope.Skip(1).ToArray();
            return scope.Select(x=>x.Id).ToArray();
        }
        public Resource[] ReadMetadata(string[] ids) { return scope.Where(r=>ids.Contains(r.Id)).ToArray(); }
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
            Check(config.UserId==Guid.Empty && config.SchoolId==Guid.Empty && b.Encrypt && !b.TrustServerCertificate && b.Password=="mock;password","ID-free encrypted configuration");
            Check(new System.Data.SqlClient.SqlConnectionStringBuilder(con.LoadSql(true).SqlConnection).TrustServerCertificate,"explicit staging certificate switch");
            var reader=new HomeV2.Search.Infrastructure.Sql.SchoolLibrary(config);
            Reject(()=>reader.SearchCurrent(""),"global reader cannot search as a user");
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
        Check(SearchScope.MatchesGradeLabel("Kindergarten 2","K",true) && !SearchScope.MatchesGradeLabel("Kindergarten 2","K",false),"US kindergarten alias isolated");
        using(var cloud=new AzureSearchClient(f,"mock"))
        {
            cloud.Preflight();
            var school=new School{scope=rows.Take(3608).ToArray()};
            var sg=new ComparisonService(school,cloud);
            Check(sg.Corpus.Length==3608,"SG authorized subset");
            var usSql=new School{scope=rows.Skip(4000).Take(152).ToArray()};
            var us=new ComparisonService(usSql,cloud,true);
            Check(us.Corpus.Length==152 && !us.Corpus.Intersect(sg.Corpus).Any(),"US subset in same global index");
            var response=us.Compare(new SearchRequest{Keyword="K"});
            Check(response.Outcomes.All(x=>x.Error==null && x.Hits.Length==152),"US K returns authorized Kindergarten 2 rows across three simulated paths");
            usSql.revokeAt=usSql.reads+6;
            Reject(()=>us.Compare(new SearchRequest{Keyword="K"}),"permission change during final SQL check");
            usSql.scope=rows.Skip(4000).Take(152).ToArray();
            usSql.scope=usSql.scope.Skip(1).ToArray();
            us.GetFilterOptions();
            Check(us.Corpus.Length==151,"removed access refreshed");
            usSql.revokeAt=usSql.reads+3;
            Reject(()=>us.GetFilterOptions(),"revocation during request");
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
