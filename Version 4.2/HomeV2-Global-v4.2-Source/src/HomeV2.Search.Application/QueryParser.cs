using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using HomeV2.Search.Domain;

namespace HomeV2.Search.Application
{
    /// <summary>Precision-first shared interpretation. Grade labels come from SQL, not guessed IDs.</summary>
    public static class QueryParser
    {
        public const int MaxKeywordLength = 200;
        // Keep the volume attached to its book type so "1 A" cannot become Grade 1.
        // The same expression is used on catalog labels and incoming search text.
        private const string PupilName = @"(?:pupil(?:['\u2019]s|s['\u2019]?)?[\s_-]*books?|pb)";
        private const string Volume = @"([1-9][0-9]?)[\s_-]*([ab])";
        private static readonly Regex PupilVolume = new Regex(
            @"(?<![a-z0-9])" + PupilName + @"[\s_-]*" + Volume + @"(?![a-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        private static readonly Regex VolumeFirst = new Regex(
            @"(?<![a-z0-9])" + Volume + @"[\s_-]+" + PupilName + @"(?![a-z0-9])(?![\s_-]*[0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        internal static readonly Regex NumberedPupilBook = new Regex(
            @"(?<![a-z0-9])" + PupilName + @"[\s_-]*[0-9]",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        internal static string NormalizeVolumes(string text)
        {
            string forward = PupilVolume.Replace(text ?? "", "pupilbook$1$2");
            return VolumeFirst.Replace(forward, "pupilbook$1$2").ToLowerInvariant();
        }

        private static readonly string[][] Synonyms = {
            new[] { "math", "maths", "mathematics" },
            new[] { "pri", "primary" }, new[] { "sec", "secondary" },
            new[] { "tb", "textbook", "textbooks", "text book", "text books", "text-book", "text-books" },
            new[] { "wb", "workbook", "workbooks", "work book", "work books", "work-book", "work-books" },
            new[] { "mpah", "my pals", "my pals are here" }
        };

        /// <summary>Returns the same explicit synonym alternatives for the SQL and Azure strategies.</summary>
        public static string[] Expand(string token)
        {
            if (Regex.IsMatch(token, "^[1-9][0-9]?e$"))
            {
                string n = token.Substring(0, token.Length - 1);
                int value = Int32.Parse(n);
                string suffix = value % 100 >= 11 && value % 100 <= 13 ? "th" :
                    value % 10 == 1 ? "st" : value % 10 == 2 ? "nd" : value % 10 == 3 ? "rd" : "th";
                return new[] { token, n + suffix + " edition" };
            }
            // Retain the standalone short search used in the stakeholder matrix.
            if (token == "pals") return new[] { "pals" }.Concat(Expand("mpah")).ToArray();
            return Synonyms.FirstOrDefault(g => g.Contains(token)) ?? new[] { token };
        }

        /// <summary>Creates a bounded search plan and rejects malformed or contradictory input.</summary>
        public static SearchPlan Parse(SearchRequest request, Resource[] corpus)
        {
            if (request == null) throw new ArgumentException("A search request is required.");
            string keyword = (request.Keyword ?? "").Trim();
            if (keyword.Length > MaxKeywordLength) throw new ArgumentException("Keyword exceeds 200 characters.");
            var filters = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var f in request.Filters ?? new Dictionary<string, string>())
            {
                if (!Metadata.FilterFields.Contains(f.Key)) throw new ArgumentException("Unknown filter field.");
                if (String.IsNullOrEmpty(f.Value)) continue;
                if (!Metadata.Values(corpus, f.Key).Contains(f.Value, StringComparer.Ordinal))
                    throw new ArgumentException("Filter value is not in the approved corpus.");
                filters.Add(f.Key, f.Value);
            }
            var plan = new SearchPlan { Filters = filters, Tokens = new string[0], Alternatives = new string[0][] };
            if (keyword.Length == 0) return plan;
            // The POC has an intentionally limited English lexer. Never convert unsupported input to '*'.
            string normalized = NormalizeVolumes(keyword.Replace("#.#", " "));
            if (normalized.Any(c => c > 127 && !Char.IsWhiteSpace(c))) return Reject(plan, "Unsupported non-English query.");
            // The catalogue stores the Kindergarten label with a local year suffix.
            normalized = Regex.Replace(normalized, @"\bkindergarten\s+2\b", "k", RegexOptions.CultureInvariant);
            // Canonicalize explicit ordinal edition phrases; do not infer grades from them.
            normalized = Regex.Replace(normalized, @"\b([1-9][0-9]?)(st|nd|rd|th)\s+edition\b", m =>
            {
                string compact = m.Groups[1].Value + "e";
                return Expand(compact).Contains(m.Groups[1].Value + m.Groups[2].Value + " edition")
                    ? compact : m.Value;
            }, RegexOptions.CultureInvariant);
            // Recognize adjacent series words in either short-name order, using the same ASCII
            // delimiters as the lexer. Do not merge separated words or expand ordinary "my".
            normalized = Regex.Replace(normalized, @"(?<![a-z0-9])(?:my[^a-z0-9]+pals(?:[^a-z0-9]+are[^a-z0-9]+here)?|pals[^a-z0-9]+my)(?![a-z0-9])", "mpah", RegexOptions.CultureInvariant);
            // Treat the multiword spelling as one concept, not two required terms.
            normalized = Regex.Replace(normalized, @"\btext[\s-]+books?\b", "tb", RegexOptions.CultureInvariant);
            normalized = Regex.Replace(normalized, @"\bwork[\s-]+books?\b", "wb", RegexOptions.CultureInvariant);
            normalized = Regex.Replace(normalized, @"\b(sec(?:ondary)?|pri(?:mary)?)([1-9]|1[0-3])\b", "$1 $2", RegexOptions.CultureInvariant);
            var tokens = Regex.Matches(normalized, "[a-z0-9]+").Cast<Match>().Select(m => m.Value).ToList();
            if (tokens.Count == 0 || tokens.Count > 12 || tokens.Any(t => t.Length > 50))
                return Reject(plan, "Unsupported keyword or too many tokens.");
            var requested = new List<string>();
            var levels = tokens.Select(Level).Where(l => l != null).Distinct().ToArray();
            if (levels.Length > 1) return Reject(plan, "Conflicting school-level criteria.");
            plan.RequestedLevel = levels.SingleOrDefault();
            // A grade marker is a structured instruction, not an unrestricted text term.
            // Validate before removing tokens so repeated/dangling markers cannot be hidden.
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i] == "grade" && (i + 1 == tokens.Count || !IsGrade(tokens[i + 1])))
                    return Reject(plan, "Expected a grade from 1 to 13 or Kindergarten after grade.");
            }
            // Explicit grade expressions are intent, even when no matching label exists.
            for (int i = tokens.Count - 2; i >= 0; i--)
            {
                if (i + 1 >= tokens.Count) continue;
                string marker = tokens[i], value = tokens[i + 1];
                if (marker != "grade" || !IsGrade(value)) continue;
                requested.Add(CanonicalGrade(value));
                tokens.RemoveRange(i, 2);
            }
            // Explicit grade N uses the existing generic grade semantics. Otherwise a level
            // and local year (e.g. sec 1) are one qualified grade, in any word order.
            // Never infer Secondary 1 = Grade 7 or any internal SQL grade ID.
            if (requested.Count == 0)
            {
                var years = tokens.Where(IsGrade).Distinct().ToArray();
                if (levels.Length == 1 && years.Length == 1 && IsLocalYear(levels[0], years[0]))
                {
                    requested.Add(levels[0] + " " + years[0]);
                    tokens.RemoveAll(t => Level(t) == levels[0] || t == years[0]);
                }
                else if (levels.Length == 1 && years.Length > 1)
                    return Reject(plan, "Conflicting school-level or year criteria.");
            }
            // A standalone grade at any position is grade intent for this education POC.
            // Alphanumeric edition tokens (4e) and years (2016) are not grades.
            for (int i = tokens.Count - 1; i >= 0; i--)
            {
                if (!IsGrade(tokens[i])) continue;
                requested.Add(CanonicalGrade(tokens[i]));
                tokens.RemoveAt(i);
            }
            var distinct = requested.Distinct(StringComparer.Ordinal).ToArray();
            if (distinct.Length > 1) return Reject(plan, "Conflicting grade criteria.");
            if (distinct.Length == 1)
            {
                plan.RequestedGrade = distinct[0];
                string explicitGrade;
                if (filters.TryGetValue("grade", out explicitGrade))
                {
                    if (SearchScope.ConflictsWithGradeLabel(explicitGrade, plan.RequestedGrade))
                        return Reject(plan, "Conflicting grade criteria.");
                }
                plan.Note = "Grade intent: " + plan.RequestedGrade + "; structured grade first; explicit catalog grade title for compatible local/audience labels.";
            }
            // Level is now enforced through the authorized candidate IDs. Requiring a
            // second literal word match would drop compact labels such as Sec1.
            tokens.RemoveAll(t => Level(t) != null);
            if (plan.RequestedLevel != null)
            {
                string explicitGrade;
                if (filters.TryGetValue("grade", out explicitGrade) &&
                    SearchScope.HasExplicitLevel(explicitGrade) &&
                    !SearchScope.MatchesLevelLabel(explicitGrade, plan.RequestedLevel))
                    return Reject(plan, "Conflicting school-level and grade filter criteria.");
                string note = "School level: " + plan.RequestedLevel + "; structured grade labels first.";
                plan.Note = String.IsNullOrEmpty(plan.Note) ? note : plan.Note + " " + note;
            }
            plan.Tokens = tokens.Distinct(StringComparer.Ordinal).ToArray();
            plan.Alternatives = plan.Tokens.Select(Expand).ToArray();
            return plan;
        }

        /// <summary>Recognizes explicit school-level keywords.</summary>
        private static string Level(string token)
        {
            if (token == "sec" || token == "secondary") return "secondary";
            if (token == "pri" || token == "primary") return "primary";
            return null;
        }

        /// <summary>Recognizes local year expressions without converting them to global grade numbers.</summary>
        private static bool IsLocalYear(string level, string year)
        {
            int number;
            return Int32.TryParse(year, out number) && number >= 1 && number <= (level == "primary" ? 6 : 5);
        }

        /// <summary>Recognizes only supported standalone grade tokens.</summary>
        private static bool IsGrade(string token)
        {
            return Regex.IsMatch(token, "^(?:[1-9]|1[0-3]|k|kindergarten)$");
        }

        /// <summary>Normalizes kindergarten without inferring a database ID.</summary>
        private static string CanonicalGrade(string token)
        {
            return token == "k" || token == "kindergarten" ? "K" : token;
        }

        /// <summary>Marks an invalid request without producing a wildcard plan.</summary>
        private static SearchPlan Reject(SearchPlan plan, string reason)
        {
            plan.Invalid = true;
            plan.Note = reason;
            return plan;
        }
    }
}
