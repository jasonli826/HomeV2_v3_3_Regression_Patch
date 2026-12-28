using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using HomeV2.Search.Application;
using HomeV2.Search.Domain;
using HomeV2.Search.Infrastructure.Configuration;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace HomeV2.Search.Infrastructure.Azure
{
    /// <summary>Dedicated Azure REST adapter. No DELETE, PUT, unrelated-index write, or implicit fallback.</summary>
    public sealed class AzureSearchClient : ICloudSearch
    {
        private const string ApiVersion = AzureSearchPaging.ApiVersion;
        private static readonly string IndexPath = "/indexes('" + Settings.Index + "')";
        private static readonly string SearchPath = IndexPath + "/docs/search.post.search";
        private static readonly string MapPath = "/synonymmaps('" + Settings.Map + "')";
        private readonly HttpClient http;
        private readonly string initialToken;

        internal AzureSearchClient(HttpMessageHandler testHandler, string token)
        {
            http = new HttpClient(testHandler);
            initialToken = token;
        }

        /// <summary>Initializes an HTTPS-only client with no automatic redirects.</summary>
        public AzureSearchClient(Settings settings)
        {
            initialToken = settings.Token;
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(45) };
        }

        /// <summary>Executes an allowlisted REST operation and sanitizes service errors.</summary>
        private JObject Send(HttpMethod method, string path, JObject body = null, bool allowMissing = false, Uri continuation = null)
        {
            bool read = method == HttpMethod.Get && (path == IndexPath || path == MapPath);
            bool search = method == HttpMethod.Post && path == SearchPath;
            if (!read && !search) throw new InvalidOperationException("The web host is read-only.");
            if (continuation != null && !search) throw new InvalidOperationException("Only search can use a continuation URL.");
            Uri uri = continuation == null ? new Uri(Settings.Endpoint + path + "?api-version=" + ApiVersion)
                : AzureSearchPaging.ValidateContinuation(continuation.AbsoluteUri);
            // Retry a rejected token once for safe GET/search operations only.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool renewal = !String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("POC_AZURE_CLI_PATH")) &&
                    !String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("POC_AZURE_SUBSCRIPTION_ID"));
                string accessToken = renewal ? AzureSearchTokenProvider.GetToken(initialToken) : initialToken;
                using (var request = new HttpRequestMessage(method, uri))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                    if (body != null) request.Content = new StringContent(body.ToString(Formatting.None), Encoding.UTF8, "application/json");
                    using (var response = http.SendAsync(request).GetAwaiter().GetResult())
                    {
                        if (response.StatusCode == HttpStatusCode.Unauthorized)
                        {
                            // Invalidate on every 401, including a second 401 or a write failure.
                            if (renewal) AzureSearchTokenProvider.InvalidateToken(accessToken);
                            if (renewal && attempt == 0 && (read || search))
                            {
                                Console.WriteLine("[Azure Auth] HTTP 401 received. Attempting token renewal.");
                                continue;
                            }
                            throw new InvalidOperationException("Azure HTTP 401 at " + path + ". Authentication failed. Verify Azure authentication and permissions.");
                        }
                        if (allowMissing && response.StatusCode == HttpStatusCode.NotFound) return null;
                        if (response.StatusCode == HttpStatusCode.Forbidden)
                            throw new InvalidOperationException("Azure HTTP 403 at " + path + ". Verify Azure RBAC permissions.");
                        if (!response.IsSuccessStatusCode)
                            throw new InvalidOperationException("Azure HTTP " + (int)response.StatusCode + " at " + path + ". Verify quota, schema and permissions; no automatic retry.");
                        string content = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                        if (String.IsNullOrWhiteSpace(content)) throw new InvalidOperationException("Empty Azure response.");
                        using (var reader = new JsonTextReader(new System.IO.StringReader(content)))
                        {
                            reader.DateParseHandling = DateParseHandling.None;
                            return JObject.Load(reader);
                        }
                    }
                }
            }
            throw new InvalidOperationException("Azure Search authentication retry failed.");
        }

        public void Preflight()
        {
            CheckIndex(Send(HttpMethod.Get, IndexPath));
            CheckMap(Send(HttpMethod.Get, MapPath));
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

        /// <summary>Collects all bounded pages before returning any results to the caller.</summary>
        private JArray CompleteRows(JObject body, int maximum, ISet<string> allowed, bool showProgress = false)
        {
            Action<int, int> progress = null;
            if (showProgress) progress = (loaded, total) => Console.WriteLine("[Azure] Retrieved " + loaded + "/" + total + " documents.");
            return AzureSearchPaging.ReadAll(body, maximum, allowed,
                (uri, page) => Send(HttpMethod.Post, SearchPath, page, continuation: uri), progress);
        }

        // Verify every SQL page and always restrict search to current SQL IDs.
        public void Verify(Resource[] expected)
        {
            if (expected == null || expected.Length == 0 || expected.Length > ComparisonService.MaximumResources)
                throw new InvalidOperationException("Invalid authorized scope.");
            foreach (var page in expected.Select((item,n)=>new {item,n}).GroupBy(x=>x.n/500))
            {
                var sql = page.Select(x=>x.item).ToArray();
                var ids = sql.Select(r=>r.Id).ToArray();
                var allowed = new HashSet<string>(ids,StringComparer.Ordinal);
                var body = new JObject { ["search"]="*", ["orderby"]="id asc", ["minimumCoverage"]=100,
                    ["select"]="id," + String.Join(",",Metadata.Fields),
                    ["filter"]=BuildFilter(ids,new Dictionary<string,string>()) };
                var rows = CompleteRows(body,ids.Length,allowed);
                var actual = rows.Select(r=>new Resource { Id=(string)r["id"],
                    Fields=Metadata.Fields.ToDictionary(f=>f,f=>((JArray)r[f]).Values<string>().ToArray()) });
                if (!Metadata.Equal(sql,actual))
                    throw new InvalidOperationException("Global documents missing or outdated. Run global sync and retry.");
            }
        }

        private static string Quote(string value) { return "'" + value.Replace("'", "''") + "'"; }

        /// <summary>Constructs authorized-ID and exact collection filters from validated inputs.</summary>
        public static string BuildFilter(string[] allowed, IDictionary<string, string> filters)
        {
            if (allowed.Length == 0 || allowed.Length > ComparisonService.MaximumResources || allowed.Any(id => !Guid.TryParseExact(id, "D", out _)))
                throw new InvalidOperationException("No valid authorized channel scope.");
            var parts = new List<string> { "search.in(id," + Quote(String.Join(",", allowed)) + ",',')" };
            foreach (var f in filters)
            {
                if (!Metadata.FilterFields.Contains(f.Key)) throw new InvalidOperationException("Unknown Azure filter field.");
                parts.Add(f.Key + "/any(v: v eq " + Quote(f.Value) + ")");
            }
            return String.Join(" and ", parts);
        }

        /// <summary>Runs native precision-first Azure search; one-edit fuzzy fallback only on zero normal hits.</summary>
        public EngineResult Search(string[] allowedIds, SearchPlan plan)
        {
            if (plan.Invalid || allowedIds.Length == 0) return new EngineResult { Hits = new Hit[0], Strategy = "No query" };
            string filter = BuildFilter(allowedIds, plan.Filters);
            // Shared explicit alternatives ensure SQL and Azure receive the same synonym groups.
            string text = plan.Alternatives.Length == 0 ? "*" : String.Join(" AND ", plan.Alternatives.Select(g => "(" + String.Join(" OR ", g.Select(t => "\"" + t + "\"")) + ")"));
            var body = new JObject { ["search"] = text, ["queryType"] = "full", ["searchMode"] = "all", ["filter"] = filter,
                ["searchFields"] = String.Join(",", Metadata.Fields), ["scoringProfile"] = "library", ["select"] = "id",
                ["count"] = true, ["orderby"] = "search.score() desc,id asc", ["scoringStatistics"] = "global" };
            string fuzzy = FuzzyQuery(plan);
            string fuzzyFields = FuzzySearchFields(plan);
            bool subjectTypo = fuzzyFields == "subject";
            // An unrelated exact occurrence in title/keywords must not suppress subject recovery.
            if (subjectTypo) body["searchFields"] = "subject";
            var allowed = new HashSet<string>(allowedIds, StringComparer.Ordinal);
            var rows = CompleteRows(body, allowed.Count, allowed);
            string strategy = subjectTypo ? "Azure REST: exact subject check" : "Azure REST: BM25, explicit synonyms, exact filters";
            if (rows.Count == 0 && fuzzy != null)
            {
                body["search"] = fuzzy;
                // Known one-edit subject typos use the actual subject field; no fuzzy grade or code.
                body["searchFields"] = fuzzyFields;
                rows = CompleteRows(body, allowed.Count, allowed);
                strategy = "Azure REST: controlled one-edit fuzzy fallback";
            }
            return new EngineResult { Strategy = strategy, Hits = rows.Select(r => new Hit { Id = Guid.Parse((string)r["id"]).ToString("D"), Score = (double?)r["@search.score"] }).ToArray() };
        }

        /// <summary>Builds a single-term native fuzzy query; grade and edition constraints are never fuzzed.</summary>
        public static string FuzzyQuery(SearchPlan plan)
        {
            return !plan.Invalid && plan.Tokens.Length == 1 &&
                plan.Alternatives.Length == 1 && plan.Alternatives[0].Length == 1 &&
                !SearchScope.IsKnownSubject(plan.Tokens[0]) &&
                System.Text.RegularExpressions.Regex.IsMatch(plan.Tokens[0], "^[a-z]{4,}$")
                ? plan.Tokens[0] + "~1" : null;
        }

        /// <summary>Uses subject-only recovery for a probable subject typo with grade or school-level intent.
        /// Other fuzzy queries retain the normal text fields; exact known subjects never fuzz.</summary>
        public static string FuzzySearchFields(SearchPlan plan)
        {
            if (FuzzyQuery(plan) == null) return null;
            return (!String.IsNullOrEmpty(plan.RequestedGrade) || !String.IsNullOrEmpty(plan.RequestedLevel)) && SearchScope.IsPossibleSubjectTypo(plan.Tokens[0])
                ? "subject" : "title,home_title,display,subject,series,keywords";
        }

        /// <summary>Disposes the reusable HTTP client.</summary>
        public void Dispose() { http.Dispose(); }
    }
}
