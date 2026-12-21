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
        private const string IndexPath = "/indexes('" + Settings.Index + "')";
        private const string SearchPath = IndexPath + "/docs/search.post.search";
        private const string WritePath = IndexPath + "/docs/search.index";
        private const string MapPath = "/synonymmaps('" + Settings.Map + "')";
        private readonly HttpClient http;
        private readonly string initialToken;

        /// <summary>Initializes an HTTPS-only client with no automatic redirects.</summary>
        public AzureSearchClient(Settings settings)
        {
            initialToken = settings.Token;
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(45) };
        }

        /// <summary>Executes an allowlisted REST operation and sanitizes service errors.</summary>
        private JObject Send(HttpMethod method, string path, JObject body = null, bool allowMissing = false, Uri continuation = null)
        {
            bool read = method == HttpMethod.Get && new[] { IndexPath, MapPath, "/servicestats" }.Contains(path);
            bool search = method == HttpMethod.Post && path == SearchPath;
            if (!read && !search)
            {
                Settings.RequireWrite(path == WritePath);
                if (method != HttpMethod.Post || body == null || !(path == "/indexes" && (string)body["name"] == Settings.Index ||
                    path == "/synonymmaps" && (string)body["name"] == Settings.Map || path == WritePath))
                    throw new InvalidOperationException("Unapproved Azure mutation.");
            }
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
                        return String.IsNullOrWhiteSpace(content) ? new JObject() : JObject.Parse(content);
                    }
                }
            }
            throw new InvalidOperationException("Azure Search authentication retry failed.");
        }

        /// <summary>Checks existing schema and quota, then optionally creates only missing dedicated resources.</summary>
        public void Setup(bool preflightOnly)
        {
            var index = Send(HttpMethod.Get, IndexPath, allowMissing: true);
            var map = Send(HttpMethod.Get, MapPath, allowMissing: true);
            if (index != null) CheckIndex(index);
            if (map != null) CheckMap(map);
            if (index != null && map == null) throw new InvalidOperationException("Dedicated index exists without its synonym map.");
            var stats = Send(HttpMethod.Get, "/servicestats");
            CheckQuota(stats, "indexesCount", index == null);
            CheckQuota(stats, "synonymMaps", map == null);
            CheckQuota(stats, "storageSize", true);
            if (preflightOnly) { Console.WriteLine("PASS: Azure read-only preflight."); return; }
            Settings.RequireWrite(false);
            if (map == null) Send(HttpMethod.Post, "/synonymmaps", SearchIndexDefinition.SynonymMap());
            if (index == null) Send(HttpMethod.Post, "/indexes", SearchIndexDefinition.Index());
            CheckIndex(Send(HttpMethod.Get, IndexPath));
            CheckMap(Send(HttpMethod.Get, MapPath));
            Console.WriteLine("Dedicated v3 index ready. No documents uploaded by setup.");
        }

        /// <summary>Rejects absent, malformed or exhausted service quota counters.</summary>
        private static void CheckQuota(JObject stats, string key, bool required)
        {
            long? used = (long?)stats["counters"]?[key]?["usage"], quota = (long?)stats["counters"]?[key]?["quota"];
            if (!used.HasValue || !quota.HasValue || used < 0 || quota < 0) throw new InvalidOperationException("Cannot verify Azure quota: " + key);
            Console.WriteLine(key + ": " + used + " / " + quota);
            if (required && used >= quota) throw new InvalidOperationException("CAPACITY BLOCKED: " + key + ". Do not delete any index automatically.");
        }

        /// <summary>Validates the actual synonym rule set without overwriting it.</summary>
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

        /// <summary>Reads every document from the dedicated bounded index for exact corpus verification.</summary>
        private Resource[] ReadCorpus()
        {
            var body = new JObject { ["search"] = "*", ["count"] = true,
                ["orderby"] = "id asc", ["select"] = "id," + String.Join(",", Metadata.Fields) };
            var rows = CompleteRows(body, ComparisonService.MaximumResources, null, true);
            return rows.Select(r => new Resource { Id = Guid.Parse((string)r["id"]).ToString("D"),
                Fields = Metadata.Fields.ToDictionary(f => f, f => ((JArray)r[f]).Values<string>().ToArray()) }).ToArray();
        }

        /// <summary>Collects all bounded pages before returning any results to the caller.</summary>
        private JArray CompleteRows(JObject body, int maximum, ISet<string> allowed, bool showProgress = false)
        {
            Action<int, int> progress = null;
            if (showProgress) progress = (loaded, total) => Console.WriteLine("[Azure] Retrieved " + loaded + "/" + total + " documents.");
            return AzureSearchPaging.ReadAll(body, maximum, allowed,
                (uri, page) => Send(HttpMethod.Post, SearchPath, page, continuation: uri), progress);
        }

        /// <summary>Verifies exact metadata equivalence and schema before a live session starts.</summary>
        public void Verify(Resource[] expected)
        {
            CheckIndex(Send(HttpMethod.Get, IndexPath));
            CheckMap(Send(HttpMethod.Get, MapPath));
            if (!Metadata.Equal(expected, ReadCorpus())) throw new InvalidOperationException("Azure corpus differs from SQL. No live comparison; reconcile approved index first.");
        }

        /// <summary>Uploads only missing approved documents in bounded batches; never overwrites changed metadata.</summary>
        public void Seed(Resource[] expected)
        {
            Settings.RequireWrite(true);
            Setup(true);
            CheckIndex(Send(HttpMethod.Get, IndexPath));
            CheckMap(Send(HttpMethod.Get, MapPath));
            var current = ReadCorpus();
            var ids = new HashSet<string>(current.Select(r => r.Id), StringComparer.Ordinal);
            if (!Metadata.Equal(current, expected.Where(r => ids.Contains(r.Id)))) throw new InvalidOperationException("Existing index has different or unexpected data. No overwrite.");
            var pending = expected.Where(r => !ids.Contains(r.Id)).Select(r => SearchIndexDefinition.Document(r)).ToArray();
            // Validate the entire batch plan before sending any documents.
            var batches = new List<JArray>();
            var batch = new JArray();
            int size = 0;
            foreach (var document in pending)
            {
                document["@search.action"] = "upload";
                int bytes = Encoding.UTF8.GetByteCount(document.ToString(Formatting.None));
                if (bytes > 250000) throw new InvalidOperationException("One resource exceeds the approved POC document size limit.");
                if (batch.Count >= 100 || size + bytes > 2000000) { batches.Add(batch); batch = new JArray(); size = 0; }
                batch.Add(document); size += bytes + 1;
            }
            if (batch.Count > 0) batches.Add(batch);
            int uploaded = 0;
            int batchNumber = 0;
            foreach (var part in batches)
            {
                var result = Send(HttpMethod.Post, WritePath, new JObject { ["value"] = part });
                var statuses = result["value"] as JArray;
                if (statuses == null || statuses.Count != part.Count || statuses.Any(s => (bool?)s["status"] != true) ||
                    !statuses.Select(s => (string)s["key"]).OrderBy(x => x).SequenceEqual(part.Select(d => (string)d["id"]).OrderBy(x => x)))
                    throw new InvalidOperationException("Partial indexing failure. Inspect the dedicated index; do not overwrite or delete other resources.");
                uploaded += part.Count;
                Console.WriteLine("[Azure] Upload batch " + (++batchNumber) + "/" + batches.Count + ": " + uploaded + "/" + pending.Length + " acknowledged.");
            }
            Console.WriteLine("Submitted " + pending.Length + " new approved documents. Run verify after indexing becomes visible.");
        }

        /// <summary>Escapes a string literal for an OData filter.</summary>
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
