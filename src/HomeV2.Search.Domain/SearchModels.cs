using System;
using System.Collections.Generic;
using System.Linq;

namespace HomeV2.Search.Domain
{
    /// <summary>Only approved, non-personal resource metadata is represented here.</summary>
    public sealed class Resource
    {
        public string Id { get; set; }
        public Dictionary<string, string[]> Fields { get; set; }
    }

    /// <summary>Explicit filters use the actual labels returned by SchoolDNA60.</summary>
    public sealed class SearchRequest
    {
        public string Keyword { get; set; }
        public Dictionary<string, string> Filters { get; set; }
    }

    /// <summary>Validated, shared interpretation for enhanced SQL and Azure.</summary>
    public sealed class SearchPlan
    {
        public string[] Tokens { get; set; }
        public string[][] Alternatives { get; set; }
        public Dictionary<string, string> Filters { get; set; }
        public string RequestedGrade { get; set; }
        /// <summary>Explicit school-level intent, independently of native text tokens.</summary>
        public string RequestedLevel { get; set; }
        public int? CandidateCount { get; set; }
        public bool Invalid { get; set; }
        public string Note { get; set; }
    }

    /// <summary>Search metadata is deliberately distinct from user entitlement data.</summary>
    public static class Metadata
    {
        public static readonly string[] Fields = { "title", "home_title", "display", "orderno", "subject", "grade", "curriculum", "series", "type", "keywords" };
        public static readonly string[] FilterFields = { "subject", "grade", "curriculum", "series", "type" };

        /// <summary>Returns the distinct, sorted values of a known metadata field.</summary>
        public static string[] Values(IEnumerable<Resource> resources, string field)
        {
            return resources.SelectMany(r => r.Fields[field]).Distinct(StringComparer.Ordinal)
                .OrderBy(x => x, StringComparer.Ordinal).ToArray();
        }

        /// <summary>Checks exact, case-sensitive facet membership against the approved metadata.</summary>
        public static bool Matches(Resource resource, IDictionary<string, string> filters)
        {
            return filters.All(f => resource.Fields[f.Key].Contains(f.Value, StringComparer.Ordinal));
        }

        /// <summary>Compares two canonical corpora without relying on row or collection order.</summary>
        public static bool Equal(IEnumerable<Resource> left, IEnumerable<Resource> right)
        {
            var a = left.OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();
            var b = right.OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();
            return a.Length == b.Length && a.Zip(b, (x, y) => x.Id == y.Id && Fields.All(f =>
                x.Fields[f].OrderBy(v => v, StringComparer.Ordinal).SequenceEqual(y.Fields[f].OrderBy(v => v, StringComparer.Ordinal), StringComparer.Ordinal))).All(v => v);
        }
    }

    /// <summary>A native engine hit; scores are meaningful only within that engine.</summary>
    public sealed class Hit
    {
        public string Id { get; set; }
        public double? Score { get; set; }
    }

    /// <summary>Raw native engine output, with the actual strategy used.</summary>
    public sealed class EngineResult
    {
        public Hit[] Hits { get; set; }
        public string Strategy { get; set; }
    }

    /// <summary>Result from one live engine, or an explicit failure.</summary>
    public sealed class Outcome
    {
        public string Engine { get; set; }
        public string Strategy { get; set; }
        public double? Milliseconds { get; set; }
        public Hit[] Hits { get; set; }
        public string Error { get; set; }
    }

    /// <summary>All engines share an identical scoped corpus and authorization check.</summary>
    public sealed class Comparison
    {
        public SearchRequest Request { get; set; }
        public SearchPlan Plan { get; set; }
        public Outcome[] Outcomes { get; set; }
        public double TotalMilliseconds { get; set; }
        public double ScopeCheckMilliseconds { get; set; }
        public int CorpusCount { get; set; }
        public string TimestampUtc { get; set; }
    }
}
