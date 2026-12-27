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

        // Recognize standalone level words or compact valid local year labels.
        // Curriculum and subject text do not determine school level.
        private static readonly Regex PrimaryLevelText = new Regex(
            @"(?<![a-z0-9])(?:primary|pri)(?:\s*[1-6])?(?![a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex SecondaryLevelText = new Regex(
            @"(?<![a-z0-9])(?:secondary|sec)(?:\s*[1-5])?(?![a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // Legacy compact order codes: require the ENTIRE value to match a known shape.
        // The numeric suffix is not used to infer a grade or grant access.
        private static readonly Regex CompactOrderCode = new Regex(
            @"^(?<level>primary|pri|secondary|sec)(?:mathematics|maths|math|science)(?<book>textbooks?|tb|workbooks?|wb)(?:[1-9]|1[0-3])$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        // A leading explicit Grade N with a descriptive alphabetic suffix is catalog evidence.
        // Exclude additional grade markers, conjunctions/ranges and numbers in the suffix.
        private static readonly Regex GradeTitlePrefix = new Regex(
            @"^grade\s+([1-9]|1[0-3])\s+(?!(?:and|or|to|through|grade|grades)\b)(?:[a-z]+(?:[ -]+[a-z]+)*)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static string[] CatalogTitleGrades(string value)
        {
            string label = (value ?? "").Trim();
            var exact = GradeNumbers(label).Concat(QualifiedGrades(label)).Distinct().ToArray();
            if (exact.Length > 0) return exact;
            var prefix = GradeTitlePrefix.Match(label);
            if (!prefix.Success || Regex.IsMatch(label.Substring(prefix.Groups[1].Index + prefix.Groups[1].Length),
                @"\b(?:grades?|primary|secondary|pri|sec)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                return new string[0];
            return new[] { prefix.Groups[1].Value };
        }

        private static Match[] CompactCodes(Resource resource)
        {
            return resource.Fields["orderno"].Select(v => CompactOrderCode.Match((v ?? "").Trim()))
                .Where(m => m.Success).ToArray();
        }

        /// <summary>Audience labels are not educational grade labels.</summary>
        private static bool IsAudienceOrUnclassified(string value)
        {
            string label = (value ?? "").Trim();
            return label.Length == 0 || String.Equals(label, "General", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(label, "Teachers Only", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Uses local grade labels first; otherwise requires explicit, non-conflicting level evidence.
        /// Delimited order numbers and display labels are catalog evidence, not entitlement grants.</summary>
        public static bool MatchesLevel(Resource resource, string requested)
        {
            if (String.IsNullOrEmpty(requested)) return true;
            if (requested != "primary" && requested != "secondary") return false;
            var grades = resource.Fields["grade"];
            var levels = grades.SelectMany(ExplicitLevels).Distinct().ToArray();
            if (levels.Length > 0) return levels.Contains(requested, StringComparer.Ordinal);
            if (grades.Any(g => !IsAudienceOrUnclassified(g) && GradeNumbers(g).Length == 0)) return false;
            // Curriculum/subject text alone is insufficient. Audience-only records may use explicit keyword evidence.
            var descriptions = resource.Fields["title"].Concat(resource.Fields["home_title"])
                .Concat(resource.Fields["series"]).Concat(resource.Fields["display"])
                .Concat(resource.Fields["orderno"]).ToArray();
            if (grades.All(IsAudienceOrUnclassified))
                descriptions = descriptions.Concat(resource.Fields["keywords"]).ToArray();
            var codes = CompactCodes(resource);
            bool primary = descriptions.Any(v => PrimaryLevelText.IsMatch(v)) ||
                codes.Any(m => m.Groups["level"].Value.StartsWith("pri", StringComparison.OrdinalIgnoreCase));
            bool secondary = descriptions.Any(v => SecondaryLevelText.IsMatch(v)) ||
                codes.Any(m => m.Groups["level"].Value.StartsWith("sec", StringComparison.OrdinalIgnoreCase));
            return requested == "primary" ? primary && !secondary : secondary && !primary;
        }

        public static bool IsRecognizedGradeLabel(string value)
        {
            return GradeNumbers(value).Length > 0 || QualifiedGrades(value).Length > 0;
        }

        public static bool MatchesGradeLabel(string value, string requested, bool usSchool = false)
        {
            // The US test catalog labels Grade KA and KB resources as Kindergarten 2.
            if (requested == "K" &&
                usSchool &&
                String.Equals((value ?? "").Trim(), "Kindergarten 2", StringComparison.OrdinalIgnoreCase))
                return true;

            return GradeNumbers(value).Contains(requested) || QualifiedGrades(value).Contains(requested);
        }

        /// <summary>Only reject a dropdown conflict when the labels share a grade namespace.</summary>
        public static bool ConflictsWithGradeLabel(string value, string requested)
        {
            if (MatchesGradeLabel(value, requested)) return false;
            if (requested.IndexOf(' ') >= 0)
                return QualifiedGrades(value).Length > 0;
            return GradeNumbers(value).Length > 0;
        }

        /// <summary>Preserve authoritative same-namespace grades. Explicit catalog Grade N titles may
        /// bridge distinct Secondary local-year labels or audience labels, without a global mapping.</summary>
        public static bool MatchesGrade(Resource resource, string requested, bool usSchool = false)
        {
            if (String.IsNullOrEmpty(requested)) return true;
            var grades = resource.Fields["grade"];
            if (grades.Any(g => MatchesGradeLabel(g, requested, usSchool))) return true;
            if (grades.Any(g => ConflictsWithGradeLabel(g, requested))) return false;
            bool qualified = requested.IndexOf(' ') >= 0;
            // Only audience/unclassified or explicitly recognized Secondary local labels
            // may use a generic catalog grade title. Unknown labels remain conservative.
            if (grades.Any(g => !IsAudienceOrUnclassified(g) &&
                (qualified || !MatchesLevelLabel(g, "secondary") || QualifiedGrades(g).Length == 0))) return false;
            var titles = resource.Fields["title"].Concat(resource.Fields["home_title"])
                .Select(CatalogTitleGrades).Where(g => g.Length > 0).ToArray();
            return titles.Length > 0 && titles.All(g => g.Contains(requested, StringComparer.Ordinal));
        }

        private static readonly Regex VolumeToken = new Regex(@"^pupilbook[1-9][0-9]?[ab]$", RegexOptions.CultureInvariant);

        // Match one complete label. A book title and an unrelated order number cannot combine.
        private static bool HasVolume(Resource resource, string token)
        {
            // An explicit title takes precedence over stale tags and order codes.
            foreach (string field in new[] { "title", "home_title", "display", "orderno", "keywords" })
            {
                var values = resource.Fields[field];
                if (values.Any(value => Regex.Split(QueryParser.NormalizeVolumes(value), "[^a-z0-9]+").Contains(token)))
                    return true;
                // A numeric-only label or a different volume rules out lower-priority aliases.
                if (values.Any(value => QueryParser.NumberedPupilBook.IsMatch(QueryParser.NormalizeVolumes(value))))
                    return false;
            }
            return false;
        }

        /// <summary>Book concepts resolved against authorized catalog metadata.</summary>
        public static bool IsBookType(string token)
        {
            return VolumeToken.IsMatch(token) || token == "tb" || token == "textbook" || token == "textbooks" ||
                token == "wb" || token == "workbook" || token == "workbooks";
        }

        /// <summary>Match whole alias tokens or a complete recognized compact order code, not arbitrary substrings.</summary>
        public static bool MatchesBookTypes(Resource resource, SearchPlan plan)
        {
            var fields = new[] { "title", "home_title", "display", "orderno", "type", "keywords", "series" };
            foreach (string token in plan.Tokens.Where(IsBookType))
            {
                if (VolumeToken.IsMatch(token))
                {
                    if (!HasVolume(resource, token)) return false;
                    continue;
                }
                var alternatives = QueryParser.Expand(token);
                var pattern = new Regex("(?<![a-z0-9])(?:" + String.Join("|", alternatives.Select(t =>
                    String.Join(@"[\s_-]+", t.Split(' ').Select(Regex.Escape)))) + ")(?![a-z0-9])",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                bool matches = fields.Any(f => resource.Fields[f].Any(v => pattern.IsMatch(v)));
                if (!matches)
                    matches = CompactCodes(resource).Any(m => alternatives.Contains(m.Groups["book"].Value.ToLowerInvariant(), StringComparer.Ordinal));
                if (!matches) return false;
            }
            return true;
        }

        /// <summary>After book concepts have been enforced by CandidateIds, omit redundant native
        /// alias clauses. This avoids analyzer differences for delimited legacy order numbers.</summary>
        public static SearchPlan NativePlan(SearchPlan plan)
        {
            var tokens = plan.Tokens.Where(t => !IsBookType(t)).ToArray();
            return new SearchPlan { Tokens = tokens, Alternatives = tokens.Select(QueryParser.Expand).ToArray(),
                Filters = plan.Filters, RequestedGrade = plan.RequestedGrade, RequestedLevel = plan.RequestedLevel,
                CandidateCount = plan.CandidateCount, Invalid = plan.Invalid, Note = plan.Note };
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
        public static string[] CandidateIds(IEnumerable<Resource> corpus, SearchPlan plan, bool usSchool = false)
        {
            if (plan.Invalid) return new string[0];
            return corpus.Where(r => Metadata.Matches(r, plan.Filters) && MatchesGrade(r, plan.RequestedGrade, usSchool) && MatchesLevel(r, plan.RequestedLevel) && MatchesSubject(r, plan) && MatchesBookTypes(r, plan))
                .Select(r => r.Id).Distinct(StringComparer.Ordinal).OrderBy(id => id, StringComparer.Ordinal).ToArray();
        }

        /// <summary>Explains zero-result searches using only the already authorized canonical corpus.
        /// Text counts approximate SQL token boundaries; they are not Azure analyzer results.</summary>
        public static string ExplainNoHits(Resource[] corpus, SearchPlan plan, bool usSchool = false)
        {
            var filtered = corpus.Where(r => Metadata.Matches(r, plan.Filters)).ToArray();
            var graded = filtered.Where(r => MatchesGrade(r, plan.RequestedGrade, usSchool)).ToArray();
            var leveled = graded.Where(r => MatchesLevel(r, plan.RequestedLevel)).ToArray();
            var scoped = leveled.Where(r => MatchesSubject(r, plan)).ToArray();
            var typed = scoped.Where(r => MatchesBookTypes(r, plan)).ToArray();
            var native = NativePlan(plan);
            var patterns = native.Alternatives.Select(group => new Regex(
                "(?<![a-z0-9])(?:" + String.Join("|", group.Select(DiagnosticAliasPattern)) + ")(?![a-z0-9])",
                RegexOptions.CultureInvariant)).ToArray();
            var matches = typed.Select(r => patterns.Select(pattern => Metadata.Fields.Any(f =>
                r.Fields[f].Any(v => pattern.IsMatch(v.ToLowerInvariant())))).ToArray()).ToArray();
            string groups = String.Join("; ", native.Alternatives.Select((g, i) =>
                "(" + String.Join(" OR ", g) + ")=" + matches.Count(m => m[i])));
            return "Zero-hit diagnostic (authorized metadata, approximate text matching): filters=" + filtered.Length +
                ", grade=" + graded.Length + ", level=" + leveled.Length + ", subject=" + scoped.Length + ", book type=" + typed.Length + ", all text groups=" +
                matches.Count(m => m.All(v => v)) + (groups.Length == 0 ? "" : "; " + groups);
        }

        /// <summary>Approximates the SQL search-only normalization for My Pals phrase aliases.</summary>
        private static string DiagnosticAliasPattern(string alias)
        {
            if (alias == "my pals" || alias == "my pals are here")
                return String.Join(@"[ ,\-\x01]+", alias.Split(' ').Select(Regex.Escape));
            return Regex.Escape(alias);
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
