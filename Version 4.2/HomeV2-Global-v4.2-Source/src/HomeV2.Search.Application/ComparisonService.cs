using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using HomeV2.Search.Domain;

namespace HomeV2.Search.Application
{
    /// <summary>Orchestrates three real engines and rejects results if the approved scope changes.</summary>
    public sealed class ComparisonService
    {
        public const int MaximumResources = 5000;
        private readonly ISchoolLibrary sql;
        private readonly ICloudSearch cloud;
        private Resource[] corpus;
        private readonly bool usSchool;
        private int sequence;

        /// <summary>Captures and verifies a bounded live corpus before accepting requests.</summary>
        public ComparisonService(ISchoolLibrary sql, ICloudSearch cloud, bool usSchool = false)
        {
            this.sql = sql ?? throw new ArgumentNullException(nameof(sql));
            this.cloud = cloud ?? throw new ArgumentNullException(nameof(cloud));
            this.usSchool = usSchool;
            Refresh();
        }

        /// <summary>Reads the approved account's scope and rejects missing, excessive or inconsistent metadata.</summary>
        public static Resource[] ReadScope(ISchoolLibrary sql)
        {
            var ids = sql.SearchCurrent("").Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (ids.Length == 0 || ids.Length > MaximumResources)
                throw new InvalidOperationException("Approved scope contains " + ids.Length + " main channels; expected 1–" + MaximumResources + ".");
            var resources = sql.ReadMetadata(ids);
            if (!resources.Select(r => r.Id).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(ids, StringComparer.Ordinal))
                throw new InvalidOperationException("Metadata does not cover the exact approved channel scope.");
            if (!sql.SearchCurrent("").Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).SequenceEqual(ids, StringComparer.Ordinal))
                throw new InvalidOperationException("Entitlement changed while reading the corpus. No results returned.");
            return resources;
        }

        /// <summary>Returns the verified metadata for rendering and exact filter options.</summary>
        public Resource[] Corpus { get { return corpus; } }

        /// <summary>Checks scope before exposing filter choices to the browser.</summary>
        public Dictionary<string, string[]> GetFilterOptions()
        {
            Refresh();
            return Metadata.FilterFields.ToDictionary(f => f, f => Metadata.Values(corpus, f));
        }

        // The loopback demo handles requests serially. Publish only a verified snapshot.
        private void Refresh()
        {
            var next = ReadScope(sql);
            cloud.Verify(next);
            if (!Metadata.Equal(next,ReadScope(sql)))
                throw new InvalidOperationException("Access or metadata changed during validation. Retry.");
            corpus = next;
        }

        private void CheckScope()
        {
            if (!Metadata.Equal(corpus, ReadScope(sql)))
                throw new InvalidOperationException("SQL scope or metadata changed. Retry after synchronization.");
        }

        /// <summary>Runs the same request against all engines and publishes only validated results.</summary>
        public Comparison Compare(SearchRequest request)
        {
            if (request == null) throw new ArgumentException("A search request is required.");
            var total = Stopwatch.StartNew();
            var scopeTimer = Stopwatch.StartNew();
            Refresh();
            scopeTimer.Stop();
            var plan = QueryParser.Parse(request, corpus);
            var candidates = SearchScope.CandidateIds(corpus, plan, usSchool);
            plan.CandidateCount = candidates.Length;
            // Native adapters receive only terms that have not already been checked.
            var native = SearchScope.NativePlan(plan);
            if (native.Tokens.Length != plan.Tokens.Length)
                plan.Note = ((plan.Note ?? "") + " Book type or volume checked in authorized metadata. Remaining text terms: " +
                    (native.Tokens.Length == 0 ? "none (ID filter only)" : String.Join(", ", native.Tokens))).Trim();
            var explicitFilters = (request.Filters ?? new Dictionary<string, string>()).Where(f => !String.IsNullOrEmpty(f.Value))
                .ToDictionary(f => f.Key, f => f.Value, StringComparer.Ordinal);
            var engines = new[] { "A", "B", "C" };
            int start = sequence++ % engines.Length;
            var outcomes = engines.Skip(start).Concat(engines.Take(start))
                .Select(e => Run(e, request, native, explicitFilters, candidates)).OrderBy(x => x.Engine).ToArray();
            // Explain empty enhanced results without extra SQL/Azure requests or relaxing the scope.
            if (!plan.Invalid && outcomes.Any(o => o.Engine != "A" && o.Error == null && o.Hits != null && o.Hits.Length == 0))
                plan.Note = String.Join(" | ", new[] { plan.Note, SearchScope.ExplainNoHits(corpus, plan, usSchool) }.Where(n => !String.IsNullOrEmpty(n)));
            scopeTimer.Start();
            cloud.Verify(corpus);
            CheckScope(); // Re-read SQL before releasing IDs or metadata, even after an engine error.
            scopeTimer.Stop();
            total.Stop();
            return new Comparison { Request = request, Plan = plan, Outcomes = outcomes, CorpusCount = corpus.Length,
                ScopeCheckMilliseconds = scopeTimer.Elapsed.TotalMilliseconds, TotalMilliseconds = total.Elapsed.TotalMilliseconds,
                TimestampUtc = DateTime.UtcNow.ToString("o") };
        }

        /// <summary>Times one native search, validates its IDs, and exposes failures without simulation.</summary>
        private Outcome Run(string engine, SearchRequest request, SearchPlan plan, Dictionary<string, string> explicitFilters, string[] candidates)
        {
            var output = new Outcome { Engine = engine };
            try
            {
                if (plan.Invalid)
                {
                    output.Strategy = "Shared input guard — no keyword query issued";
                    output.Hits = new Hit[0];
                    return output;
                }
                if (engine != "A" && candidates.Length == 0)
                {
                    output.Strategy = "No eligible channels for shared constraints; no keyword query issued";
                    output.Hits = new Hit[0];
                    return output;
                }
                var watch = Stopwatch.StartNew();
                EngineResult result;
                if (engine == "A")
                {
                    var ids = sql.SearchCurrent((request.Keyword ?? "").Trim());
                    ValidateIds(ids, new Dictionary<string, string>());
                    result = new EngineResult { Strategy = "Existing Table SP + explicit filter post-processing",
                        Hits = ids.Where(id => Metadata.Matches(corpus.First(r => r.Id == id), explicitFilters))
                            .Select(id => new Hit { Id = id }).ToArray() };
                }
                else result = engine == "B" ? sql.SearchEnhanced(candidates, plan) : cloud.Search(candidates, plan);
                watch.Stop();
                ValidateIds(result.Hits.Select(h => h.Id).ToArray(), engine == "A" ? explicitFilters : plan.Filters);
                if (engine != "A" && result.Hits.Any(h => !candidates.Contains(h.Id, StringComparer.Ordinal)))
                    throw new InvalidOperationException("Engine returned an ID outside the shared search constraints; results suppressed.");
                output.Hits = result.Hits;
                output.Strategy = result.Strategy;
                output.Milliseconds = watch.Elapsed.TotalMilliseconds;
            }
            catch (Exception ex)
            {
                output.Error = "Search failed (" + ex.GetType().Name + "). Results withheld.";
                output.Hits = null;
            }
            return output;
        }

        /// <summary>Fails closed on duplicate, unknown, unauthorized or out-of-filter hits.</summary>
        private void ValidateIds(string[] ids, IDictionary<string, string> filters)
        {
            var map = corpus.ToDictionary(r => r.Id, StringComparer.Ordinal);
            if (ids.Length != ids.Distinct(StringComparer.Ordinal).Count() || ids.Any(id => !map.ContainsKey(id) || !Metadata.Matches(map[id], filters)))
                throw new InvalidOperationException("Engine returned a duplicate, unauthorized or out-of-filter ID; results suppressed.");
        }
    }
}
