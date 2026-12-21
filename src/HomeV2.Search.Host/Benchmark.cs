using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HomeV2.Search.Application;
using HomeV2.Search.Domain;
using Newtonsoft.Json;

namespace HomeV2.Search.Host
{
    /// <summary>Runs owner-defined scenarios and exports real results, without inventing expected IDs.</summary>
    internal static class Benchmark
    {
        /// <summary>Warms each scenario, rotates engines via the coordinator and records actual timings and optional ground truth.</summary>
        internal static int Run(ComparisonService service, string path, int repetitions)
        {
            if (repetitions < 1 || repetitions > 10) throw new ArgumentException("Repetitions must be 1..10.");
            var cases = JsonConvert.DeserializeObject<Case[]>(File.ReadAllText(path));
            if (cases == null || cases.Length == 0 || cases.Length > 40) throw new ArgumentException("Provide 1..40 approved scenarios.");
            var allowed = new HashSet<string>(service.Corpus.Select(r => r.Id), StringComparer.Ordinal);
            var reports = new List<object>();
            bool errors = false;
            foreach (var test in cases)
            {
                if (test == null || test.Request == null || String.IsNullOrWhiteSpace(test.Name)) throw new ArgumentException("Invalid scenario.");
                if (test.ExpectedIds != null && (test.ExpectedIds.Any(id => !allowed.Contains(id)) || test.ExpectedIds.Distinct().Count() != test.ExpectedIds.Length))
                    throw new ArgumentException("Expected IDs must be distinct authorized canonical GUIDs.");
                var warm = service.Compare(test.Request);
                if (warm.Plan.Invalid || warm.Outcomes.Any(o => o.Error != null)) errors = true;
                var runs = Enumerable.Range(0, repetitions).Select(_ => service.Compare(test.Request)).ToArray();
                var summary = new List<object>();
                foreach (string engine in new[] { "A", "B", "C" })
                {
                    var outcomes = runs.Select(r => r.Outcomes.Single(o => o.Engine == engine)).ToArray();
                    bool failed = runs.Any(r => r.Plan.Invalid) || outcomes.Any(o => o.Error != null || o.Hits == null);
                    errors |= failed;
                    var samples = outcomes.Where(o => o.Milliseconds.HasValue).Select(o => o.Milliseconds.Value).OrderBy(v => v).ToArray();
                    var first = outcomes[0].Hits;
                    bool stable = !failed && outcomes.All(o => o.Hits.Select(h => h.Id).OrderBy(x => x).SequenceEqual(first.Select(h => h.Id).OrderBy(x => x)));
                    if (!failed && !stable) errors = true;
                    bool? exact = failed || !stable || test.ExpectedIds == null ? (bool?)null : first.Select(h => h.Id).OrderBy(x => x).SequenceEqual(test.ExpectedIds.OrderBy(x => x));
                    if (exact == false) errors = true;
                    var actualIds = stable ? first.Select(h => h.Id).ToArray() : null;
                    var missing = exact.HasValue ? test.ExpectedIds.Except(actualIds).ToArray() : null;
                    var extra = exact.HasValue ? actualIds.Except(test.ExpectedIds).ToArray() : null;
                    double? precision = null, recall = null, mrr = null;
                    if (!failed && stable && test.ExpectedIds != null)
                    {
                        var ids = first.Select(h => h.Id).ToArray();
                        var top = ids.Take(5).ToArray();
                        if (top.Length > 0) precision = top.Count(test.ExpectedIds.Contains) / (double)top.Length;
                        else if (test.ExpectedIds.Length > 0) precision = 0;
                        if (test.ExpectedIds.Length > 0)
                        {
                            recall = ids.Take(10).Count(test.ExpectedIds.Contains) / (double)test.ExpectedIds.Length;
                            int rank = Array.FindIndex(ids, test.ExpectedIds.Contains);
                            mrr = rank < 0 ? 0 : 1.0 / (rank + 1);
                        }
                    }
                    summary.Add(new { Engine = engine, Error = failed, StableResultSet = stable, ExactSet = exact,
                        Accuracy = !exact.HasValue ? "Not assessed" : exact.Value ? "Pass" : "Fail",
                        MissingIds = missing, ExtraIds = extra, PrecisionAt5 = precision, RecallAt10 = recall, ReciprocalRank = mrr,
                        Samples = samples.Length, MeanMs = samples.Length == 0 ? (double?)null : samples.Average(),
                        P95Ms = samples.Length == 0 ? (double?)null : samples[(int)Math.Ceiling(samples.Length * .95) - 1] });
                }
                var measured = runs[0].Outcomes;
                var differences = runs.Any(r => r.Plan.Invalid || r.Outcomes.Any(o => o.Error != null || o.Hits == null))
                    ? null : measured.SelectMany(o => o.Hits.Select(h => new { h.Id, o.Engine }))
                        .GroupBy(hit => hit.Id).Where(group => group.Count() != 3)
                        .Select(group => new { Id = group.Key, FoundBy = group.Select(h => h.Engine).OrderBy(k => k).ToArray() })
                        .OrderBy(row => row.Id).ToArray();
                reports.Add(new { FirstRunDifferences = differences, test.Name, test.Request, test.ExpectedIds, Warmup = warm, Runs = runs, Summary = summary });
                Console.WriteLine("Completed: " + test.Name);
            }
            string output = "report-live-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fffffff") + ".json";
            File.WriteAllText(output, JsonConvert.SerializeObject(new { Mode = "Actual SQL and Azure; scoped staging", Repetitions = repetitions, CorpusCount = service.Corpus.Length,
                Note = "Small sample exploratory only. Engine latency excludes separate scope checks. Unlabelled cases have no accuracy score.", Cases = reports }, Formatting.Indented));
            Console.WriteLine("Saved " + Path.GetFullPath(output));
            return errors ? 1 : 0;
        }

        /// <summary>Independent expected ID sets are optional until the business reviewer labels the case.</summary>
        private sealed class Case
        {
            public string Name { get; set; }
            public SearchRequest Request { get; set; }
            public string[] ExpectedIds { get; set; }
        }
    }
}
