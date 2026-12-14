using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using HomeV2.Search.Domain;

namespace HomeV2.Search.Application
{
    /// <summary>Restricts enhanced searches to eligible IDs from the verified corpus, never grants access.</summary>
    public static class SearchScope
    {
        private static readonly Regex GradePattern = new Regex(
            @"^(?:grades?\s+|(?:primary|pri)\s+)([1-9]|1[0-3])(?:\s*(?:&|and|,)\s*([1-9]|1[0-3]))*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Reads explicit grade labels, not arbitrary digits in titles, codes or years.</summary>
        public static string[] GradeNumbers(string value)
        {
            string label = (value ?? "").Trim();
            if (Regex.IsMatch(label, @"^(?:k|kindergarten|grade k)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return new[] { "K" };
            var match = GradePattern.Match(label);
            if (!match.Success) return new string[0];
            var numbers = new[] { match.Groups[1].Value }.Concat(match.Groups[2].Captures.Cast<Capture>().Select(c => c.Value)).Distinct().ToArray();
            if (Regex.IsMatch(label, @"^(?:primary|pri)\s+", RegexOptions.IgnoreCase) && numbers.Any(n => Int32.Parse(n) > 6))
                return new string[0];
            return numbers;
        }

        /// <summary>Uses structured grades first; only General or untagged resources may use explicit grade-only titles.</summary>
        public static bool MatchesGrade(Resource resource, string requested)
        {
            if (String.IsNullOrEmpty(requested)) return true;
            var grades = resource.Fields["grade"];
            var numbers = grades.SelectMany(GradeNumbers).Distinct().ToArray();
            if (numbers.Length > 0) return numbers.Contains(requested);
            // Unknown structured labels (e.g. Secondary 1) are not guessed or overwritten.
            if (grades.Any(g => !String.IsNullOrWhiteSpace(g) && !String.Equals(g.Trim(), "General", StringComparison.OrdinalIgnoreCase))) return false;
            var titles = resource.Fields["title"].Concat(resource.Fields["home_title"])
                .Select(GradeNumbers).Where(g => g.Length > 0).ToArray();
            return titles.Length > 0 && titles.All(g => g.Contains(requested));
        }

        /// <summary>Known subject keywords must match subject metadata, not a curriculum or unrelated code.</summary>
        public static bool MatchesSubject(Resource resource, SearchPlan plan)
        {
            foreach (string token in plan.Tokens)
            {
                string[] terms = SubjectTerms(token);
                if (terms.Length == 0) continue;
                if (!resource.Fields["subject"].Any(s => terms.Any(t => Regex.IsMatch(s,
                    "(?<![a-z0-9])" + Regex.Escape(t) + "(?![a-z0-9])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))) return false;
            }
            return true;
        }

        /// <summary>Returns supported subject aliases; other keywords remain native search terms.</summary>
        private static string[] SubjectTerms(string token)
        {
            if (new[] { "math", "maths", "mathematics" }.Contains(token)) return QueryParser.Expand(token);
            if (token == "science") return new[] { "science" };
            return new string[0];
        }

        /// <summary>Returns the same narrowed authorized ID scope for B and C; no fabricated hits.</summary>
        public static string[] CandidateIds(IEnumerable<Resource> corpus, SearchPlan plan)
        {
            if (plan.Invalid) return new string[0];
            return corpus.Where(r => Metadata.Matches(r, plan.Filters) && MatchesGrade(r, plan.RequestedGrade) && MatchesSubject(r, plan))
                .Select(r => r.Id).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        }

        /// <summary>Indicates an explicitly recognized subject token, not a guessed spelling.</summary>
        public static bool IsKnownSubject(string token) { return SubjectTerms(token).Length > 0; }

        /// <summary>Recognizes possible one-edit subject typos solely to narrow the native fuzzy search field.</summary>
        public static bool IsPossibleSubjectTypo(string token)
        {
            return new[] { "math", "maths", "mathematics", "science" }.Any(t => OneEditOrEqual(token, t));
        }

        /// <summary>Checks one insertion, deletion, substitution or adjacent transposition.</summary>
        private static bool OneEditOrEqual(string a, string b)
        {
            if (Math.Abs(a.Length - b.Length) > 1) return false;
            if (a.Length == b.Length)
            {
                var differences = Enumerable.Range(0, a.Length).Where(i => a[i] != b[i]).ToArray();
                return differences.Length <= 1 || (differences.Length == 2 && differences[1] == differences[0] + 1 &&
                    a[differences[0]] == b[differences[1]] && a[differences[1]] == b[differences[0]]);
            }
            string longer = a.Length > b.Length ? a : b, shorter = a.Length > b.Length ? b : a;
            return Enumerable.Range(0, longer.Length).Any(i => longer.Remove(i, 1) == shorter);
        }
    }
}
