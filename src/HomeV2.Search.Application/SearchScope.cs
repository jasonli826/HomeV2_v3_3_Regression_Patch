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
            @"^(?:grades?\s+|(?:primary|pri)\s*)([1-9]|1[0-3])(?:\s*(?:&|and|,)\s*([1-9]|1[0-3]))*$",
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
            if (Regex.IsMatch(label, @"^(?:primary|pri)", RegexOptions.IgnoreCase) && numbers.Any(n => Int32.Parse(n) > 6))
                return new string[0];
            return numbers;
        }

        // Qualified local year labels deliberately remain distinct from generic Grade N.
        private static readonly Regex QualifiedGradePattern = new Regex(
            @"^(primary|pri|secondary|sec)\s*([1-9]|1[0-3])(?:\s*(?:&|and|,)\s*([1-9]|1[0-3]))*$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Returns canonical local grade labels, not inferred grade IDs or cross-curriculum equivalents.</summary>
        private static string[] QualifiedGrades(string value)
        {
            var match = QualifiedGradePattern.Match((value ?? "").Trim());
            if (!match.Success) return new string[0];
            string level = match.Groups[1].Value.StartsWith("pri", StringComparison.OrdinalIgnoreCase) ? "primary" : "secondary";
            var numbers = new[] { match.Groups[2].Value }.Concat(match.Groups[3].Captures.Cast<Capture>().Select(c => c.Value)).Distinct().ToArray();
            if (numbers.Any(n => Int32.Parse(n) > (level == "primary" ? 6 : 5))) return new string[0];
            return numbers.Select(n => level + " " + n).ToArray();
        }

        /// <summary>Recognizes standalone level labels and valid qualified grade labels.</summary>
        private static string[] ExplicitLevels(string value)
        {
            string label = (value ?? "").Trim().ToLowerInvariant();
            if (label == "primary" || label == "pri") return new[] { "primary" };
            if (label == "secondary" || label == "sec") return new[] { "secondary" };
            return QualifiedGrades(label).Select(g => g.Split(' ')[0]).Distinct().ToArray();
        }

        /// <summary>Reports whether a grade label supplies explicit school-level evidence.</summary>
        public static bool HasExplicitLevel(string label) { return ExplicitLevels(label).Length > 0; }

        /// <summary>Checks explicit school-level evidence in a grade label.</summary>
        public static bool MatchesLevelLabel(string label, string requested)
        {
            return ExplicitLevels(label).Contains(requested, StringComparer.Ordinal);
        }

        // Only standalone level words or compact valid local year labels count.
        // Curriculum/subject/keywords/order codes do not determine school level.
        private static readonly Regex PrimaryLevelText = new Regex(
            @"(?<![a-z0-9])(?:primary|pri)(?:\s*[1-6])?(?![a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex SecondaryLevelText = new Regex(
            @"(?<![a-z0-9])(?:secondary|sec)(?:\s*[1-5])?(?![a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>Uses authoritative local grade labels before descriptive level evidence.
        /// Generic Grade N is never converted to a local Primary/Secondary year.
        /// For unclassified resources, require unambiguous explicit title/series evidence.</summary>
        public static bool MatchesLevel(Resource resource, string requested)
        {
            if (String.IsNullOrEmpty(requested)) return true;
            if (requested != "primary" && requested != "secondary") return false;
            var levels = resource.Fields["grade"].SelectMany(ExplicitLevels).Distinct().ToArray();
            if (levels.Length > 0) return levels.Contains(requested, StringComparer.Ordinal);
            // Unknown populated grade labels are not interpreted as a level. Generic Grade N,
            // General and untagged resources can use explicit descriptive evidence only.
            var grades = resource.Fields["grade"];
            if (grades.Any(g => !String.IsNullOrWhiteSpace(g) &&
                !String.Equals(g.Trim(), "General", StringComparison.OrdinalIgnoreCase) &&
                GradeNumbers(g).Length == 0)) return false;
            var descriptions = resource.Fields["title"].Concat(resource.Fields["home_title"])
                .Concat(resource.Fields["series"]).ToArray();
            bool primary = descriptions.Any(v => PrimaryLevelText.IsMatch(v));
            bool secondary = descriptions.Any(v => SecondaryLevelText.IsMatch(v));
            return requested == "primary" ? primary && !secondary : secondary && !primary;
        }

        /// <summary>Checks whether a label can be interpreted without guessing a mapping.</summary>
        public static bool IsRecognizedGradeLabel(string value)
        {
            return GradeNumbers(value).Length > 0 || QualifiedGrades(value).Length > 0;
        }

        /// <summary>Compares a requested grade with an explicit catalog label.</summary>
        public static bool MatchesGradeLabel(string value, string requested)
        {
            return GradeNumbers(value).Contains(requested) || QualifiedGrades(value).Contains(requested);
        }

        /// <summary>Uses structured grades first; only General or untagged resources may use explicit grade-only titles.</summary>
        public static bool MatchesGrade(Resource resource, string requested)
        {
            if (String.IsNullOrEmpty(requested)) return true;
            var grades = resource.Fields["grade"];
            if (grades.Any(g => MatchesGradeLabel(g, requested))) return true;
            // Do not override populated grade metadata with title numbers or unapproved mappings.
            if (grades.Any(g => !String.IsNullOrWhiteSpace(g) && !String.Equals(g.Trim(), "General", StringComparison.OrdinalIgnoreCase))) return false;
            var titles = resource.Fields["title"].Concat(resource.Fields["home_title"])
                .Where(IsRecognizedGradeLabel).ToArray();
            return titles.Length > 0 && titles.All(g => MatchesGradeLabel(g, requested));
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
            return corpus.Where(r => Metadata.Matches(r, plan.Filters) && MatchesGrade(r, plan.RequestedGrade) && MatchesLevel(r, plan.RequestedLevel) && MatchesSubject(r, plan))
                .Select(r => r.Id).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        }

        /// <summary>Explains zero-result searches using only the already authorized canonical corpus.
        /// Text counts approximate SQL token boundaries; they are not Azure analyzer results.</summary>
        public static string ExplainNoHits(Resource[] corpus, SearchPlan plan)
        {
            var filtered = corpus.Where(r => Metadata.Matches(r, plan.Filters)).ToArray();
            var graded = filtered.Where(r => MatchesGrade(r, plan.RequestedGrade)).ToArray();
            var leveled = graded.Where(r => MatchesLevel(r, plan.RequestedLevel)).ToArray();
            var scoped = leveled.Where(r => MatchesSubject(r, plan)).ToArray();
            var patterns = plan.Alternatives.Select(group => new Regex(
                "(?<![a-z0-9])(?:" + String.Join("|", group.Select(Regex.Escape)) + ")(?![a-z0-9])",
                RegexOptions.CultureInvariant)).ToArray();
            var matches = scoped.Select(r => patterns.Select(pattern => Metadata.Fields.Any(f =>
                r.Fields[f].Any(v => pattern.IsMatch(v.ToLowerInvariant())))).ToArray()).ToArray();
            string groups = String.Join("; ", plan.Alternatives.Select((g, i) =>
                "(" + String.Join(" OR ", g) + ")=" + matches.Count(m => m[i])));
            return "Zero-hit diagnostic (authorized metadata, approximate text matching): filters=" + filtered.Length +
                ", grade=" + graded.Length + ", level=" + leveled.Length + ", subject=" + scoped.Length + ", all text groups=" +
                matches.Count(m => m.All(v => v)) + (groups.Length == 0 ? "" : "; " + groups);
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
