using System;
using System.Collections.Generic;
using System.Linq;
using HomeV2.Search.Application;
using HomeV2.Search.Domain;
using HomeV2.Search.Infrastructure.Azure;

namespace HomeV2.Search.Tests
{
    /// <summary>Executable offline contract tests using explicit test doubles; never accesses SQL or Azure.</summary>
    internal static class Program
    {
        private const string Id = "00000000-0000-0000-0000-000000000001";
        private const string Unknown = "00000000-0000-0000-0000-000000000002";
        private static int assertions;

        /// <summary>Runs parser, scope, filter escaping and fail-closed behavior tests.</summary>
        private static int Main()
        {
            try
            {
                var corpus = new[] { Sample() };
                foreach (string input in new[] { "maths grade 7", "grade 7 maths", "7 maths", "maths 7" })
                {
                    var p = QueryParser.Parse(new SearchRequest { Keyword = input }, corpus);
                    Assert(!p.Invalid && p.RequestedGrade == "7" && !p.Filters.ContainsKey("grade") && p.Tokens.SequenceEqual(new[] { "maths" }), "grade ordering: " + input);
                    Assert(p.Alternatives[0].Contains("mathematics"), "shared synonym expansion");
                }
                var edition = QueryParser.Parse(new SearchRequest { Keyword = "maths 4e" }, corpus);
                Assert(edition.RequestedGrade == null && edition.Tokens.Contains("4e") && edition.Alternatives.Any(a => a.Contains("4th edition")), "edition preserved with phrase alias");
                foreach (string ordinal in new[] { "maths 4th edition", "maths 4th   edition", "4th edition maths" })
                {
                    var p = QueryParser.Parse(new SearchRequest { Keyword = ordinal }, corpus);
                    Assert(!p.Invalid && p.RequestedGrade == null && p.Tokens.Contains("4e") && p.Tokens.Length == 2 &&
                        p.Alternatives.Any(a => a.Contains("4th edition")), "ordinal edition canonicalized: " + ordinal);
                }
                Assert(QueryParser.Parse(new SearchRequest { Keyword = "maths grade 14" }, corpus).Invalid, "unsupported explicit grade rejected");
                Assert(QueryParser.Parse(new SearchRequest { Keyword = "science 2016" }, corpus).RequestedGrade == null, "year is not a grade");
                Assert(SearchScope.IsKnownSubject("science") && !SearchScope.IsKnownSubject("scince"), "exact subject vs probable typo");
                var abbrev = QueryParser.Parse(new SearchRequest { Keyword = "sec maths tb 7" }, corpus);
                Assert(abbrev.RequestedGrade == "7" && abbrev.RequestedLevel == "secondary" && abbrev.Tokens.SequenceEqual(new[] { "maths", "tb" }) && abbrev.Alternatives[0].Contains("mathematics") && abbrev.Alternatives[1].Contains("textbook"), "abbreviations retain all terms and grade");
                // Live-reported regression: a local Secondary 1 is not generic Grade 1.
                var secOne = Sample(); secOne.Fields["grade"] = new[] { "Secondary 1" };
                secOne.Fields["title"] = new[] { "Mathematics Text Book" };
                var primaryOne = Sample(); primaryOne.Id = Unknown; primaryOne.Fields["grade"] = new[] { "Primary 1" };
                var genericOne = Sample(); genericOne.Id = "00000000-0000-0000-0000-000000000004"; genericOne.Fields["grade"] = new[] { "Grade 1" };
                var secTwo = Sample(); secTwo.Id = "00000000-0000-0000-0000-000000000005"; secTwo.Fields["grade"] = new[] { "Secondary 2" };
                var qualifiedCorpus = new[] { secOne, primaryOne, genericOne, secTwo };
                foreach (string query in new[] { "sec maths tb 1", "secondary 1 mathematics textbook", "maths tb sec 1", "sec1 maths text book", "1 sec maths text-book" })
                {
                    var plan = QueryParser.Parse(new SearchRequest { Keyword = query }, qualifiedCorpus);
                    Assert(!plan.Invalid && plan.RequestedGrade == "secondary 1" && plan.Alternatives.Length == 2 &&
                        plan.Alternatives.Any(g => g.Contains("mathematics")) && plan.Alternatives.Any(g => g.Contains("text book")), "qualified abbreviation plan: " + query);
                    Assert(SearchScope.CandidateIds(qualifiedCorpus, plan).SequenceEqual(new[] { Id }), "qualified grade scope: " + query);
                    Assert(SearchScope.ExplainNoHits(qualifiedCorpus, plan).Contains("all text groups=1"), "text alias metadata evidence: " + query);
                }
                Assert(QueryParser.Parse(new SearchRequest { Keyword = "sec maths 1 2" }, qualifiedCorpus).Invalid, "ambiguous local year rejected");
                foreach (string query in new[] { "sec maths tb", "secondary mathematics textbook", "secondary mathematics text book" })
                {
                    var plan = QueryParser.Parse(new SearchRequest { Keyword = query }, qualifiedCorpus);
                    Assert(plan.RequestedGrade == null && plan.RequestedLevel == "secondary" && plan.Alternatives.Length == 2 &&
                        SearchScope.ExplainNoHits(qualifiedCorpus, plan).Contains("all text groups=1"), "abbreviation without grade: " + query);
                }
                TestSchoolLevelScope();
                var primaryPlan = QueryParser.Parse(new SearchRequest { Keyword = "pri maths 1" }, qualifiedCorpus);
                Assert(primaryPlan.RequestedGrade == "primary 1" && SearchScope.CandidateIds(qualifiedCorpus, primaryPlan).SequenceEqual(new[] { Unknown }), "primary and secondary remain distinct");
                var genericPlan = QueryParser.Parse(new SearchRequest { Keyword = "grade 1 maths" }, qualifiedCorpus);
                Assert(genericPlan.RequestedGrade == "1" && !SearchScope.MatchesGrade(secOne, "1"), "generic grade does not guess Secondary 1 mapping");
                Assert(SearchScope.MatchesGradeLabel("Sec1", "secondary 1") && !SearchScope.MatchesGradeLabel("Grade 7", "secondary 1"), "compact labels supported without global grade guess");
                Assert(QueryParser.Parse(new SearchRequest { Keyword = "sec maths 1", Filters = new Dictionary<string, string> { ["grade"] = "Primary 1" } }, qualifiedCorpus).Invalid, "qualified dropdown conflict rejected");
                foreach (string query in new[] { "auto marking WB", "auto marking workbook", "auto marking work book", "auto marking work-book" })
                {
                    var plan = QueryParser.Parse(new SearchRequest { Keyword = query }, qualifiedCorpus);
                    Assert(plan.Alternatives.Length == 3 && plan.Alternatives[2].Contains("wb") && plan.Alternatives[2].Contains("workbook") && plan.Alternatives[2].Contains("work book"), "workbook alias: " + query);
                }
                var absentAlias = QueryParser.Parse(new SearchRequest { Keyword = "sec maths tb 1" }, new[] { secOne });
                var noText = Sample(); noText.Fields["grade"] = new[] { "Secondary 1" };
                Assert(SearchScope.ExplainNoHits(new[] { noText }, absentAlias).Contains("all text groups=0"), "diagnostic detects missing resource type without inventing hits");
                var lower = Sample(); lower.Fields["grade"] = new[] { "Primary 3", "Primary 4" }; lower.Fields["title"] = new[] { "Lower Block Science (2016)" }; lower.Fields["subject"] = new[] { "Science" };
                var upper = Sample(); upper.Fields["grade"] = new[] { "General" }; upper.Fields["title"] = new[] { "Grades 5 & 6" }; upper.Fields["subject"] = new[] { "Science" };
                var wrong = Sample(); wrong.Fields["grade"] = new[] { "Primary 5" }; wrong.Fields["subject"] = new[] { "Science" }; wrong.Fields["curriculum"] = new[] { "Hong Kong Primary Mathematics Curriculum (2017)" };
                upper.Id = Unknown; wrong.Id = "00000000-0000-0000-0000-000000000003";
                var science = QueryParser.Parse(new SearchRequest { Keyword = "science 6" }, new[] { lower, upper });
                Assert(science.RequestedGrade == "6" && science.Tokens.SequenceEqual(new[] { "science" }), "science grade parsed regardless of catalog label");
                Assert(!SearchScope.MatchesGrade(lower, "6") && SearchScope.MatchesGrade(upper, "6"), "2016 not grade 6; explicit Grades 5 & 6 title accepted for General");
                Assert(SearchScope.CandidateIds(new[] { lower }, science).Length == 0 && SearchScope.CandidateIds(new[] { upper }, science).Length == 1, "science scope precision");
                Assert(SearchScope.CandidateIds(new[] { lower, upper, wrong }, science).SequenceEqual(new[] { Unknown }), "mixed corpus retains only the correct science grade ID");
                var miss = QueryParser.Parse(new SearchRequest { Keyword = "maths grade 7" }, new[] { wrong });
                Assert(miss.RequestedGrade == "7" && SearchScope.CandidateIds(new[] { wrong }, miss).Length == 0, "absent grade not unrestricted numeric keyword");
                Assert(!SearchScope.MatchesSubject(wrong, miss), "curriculum mathematics is not a science resource subject");
                foreach (string typo in new[] { "scince", "sceince" })
                {
                    var fuzzy = QueryParser.Parse(new SearchRequest { Keyword = typo + " 6" }, new[] { upper });
                    Assert(fuzzy.RequestedGrade == "6" && AzureSearchClient.FuzzyQuery(fuzzy) == typo + "~1" && SearchScope.IsPossibleSubjectTypo(typo), "native single term fuzzy eligible: " + typo);
                    Assert(SearchScope.CandidateIds(new[] { lower }, fuzzy).Length == 0, "fuzzy never widens grade: " + typo);
                    Assert(AzureSearchClient.FuzzySearchFields(fuzzy) == "subject", "subject typo stays in subject field: " + typo);
                }
                Assert(AzureSearchClient.FuzzyQuery(edition) == null, "no fuzzy edition relaxation");
                Assert(AzureSearchClient.FuzzyQuery(science) == null, "exact known science subject never uses fuzzy fallback");
                var ordinary = QueryParser.Parse(new SearchRequest { Keyword = "path" }, corpus);
                Assert(SearchScope.IsPossibleSubjectTypo("path") && AzureSearchClient.FuzzySearchFields(ordinary).Contains("title"), "ordinary title query is not restricted to subject without grade intent");
                Assert(SearchScope.GradeNumbers("Secondary 1").Length == 0 && SearchScope.GradeNumbers("Primary 6").SequenceEqual(new[] { "6" }), "no unapproved Secondary 1 mapping");
                var contradictory = Sample(); contradictory.Fields["grade"] = new[] { "Primary 4" }; contradictory.Fields["title"] = new[] { "Grades 5 & 6" };
                Assert(!SearchScope.MatchesGrade(contradictory, "6"), "structured grade wins over title");
                Assert(QueryParser.Parse(new SearchRequest { Keyword = "!!!" }, corpus).Invalid, "punctuation cannot become wildcard");
                Assert(QueryParser.Parse(new SearchRequest { Keyword = "数学" }, corpus).Invalid, "unsupported Unicode cannot become wildcard");
                Assert(!QueryParser.Parse(new SearchRequest { Keyword = "" }, corpus).Invalid, "intentional empty query");
                Assert(QueryParser.Parse(new SearchRequest { Keyword = "grade 7 grade 6" }, corpus).Invalid, "conflicting known grades");
                foreach (string malformed in new[] { "grade grade 7", "maths grade", "maths grade unknown", "grade 4e" })
                    Assert(QueryParser.Parse(new SearchRequest { Keyword = malformed }, corpus).Invalid, "malformed grade rejected: " + malformed);
                Assert(QueryParser.Parse(new SearchRequest { Keyword = "science 6", Filters = new Dictionary<string, string> { ["grade"] = "Grade 7" } }, corpus).Invalid, "explicit grade conflict");
                Throws(() => QueryParser.Parse(new SearchRequest { Filters = new Dictionary<string, string> { ["invalid"] = "x" } }, corpus), "unknown filter");
                Assert(AzureSearchClient.BuildFilter(new[] { Id }, new Dictionary<string, string> { ["series"] = "Teacher's Guide" }).Contains("Teacher''s Guide"), "OData apostrophe escape");
                Throws(() => AzureSearchClient.BuildFilter(new string[0], new Dictionary<string, string>()), "no unfiltered Azure query");
                var reordered = Sample(); reordered.Fields["grade"] = reordered.Fields["grade"].Reverse().ToArray();
                Assert(Metadata.Equal(corpus, new[] { reordered }), "collection ordering ignored");
                reordered.Fields["grade"] = new[] { "Grade 8" };
                Assert(!Metadata.Equal(corpus, new[] { reordered }), "metadata drift detected");
                var sql = new FakeSql();
                using (var cloud = new FakeCloud())
                {
                    var service = new ComparisonService(sql, cloud);
                    var result = service.Compare(new SearchRequest { Keyword = "maths" });
                    Assert(result.Outcomes.All(o => o.Error == null && o.Hits.Length == 1), "three-engine orchestration");
                    var absent = service.Compare(new SearchRequest { Keyword = "maths grade 8" });
                    Assert(absent.Plan.CandidateCount == 0 && absent.Outcomes.Where(o => o.Engine != "A").All(o => o.Hits.Length == 0 && o.Error == null && !o.Milliseconds.HasValue), "missing grade returns no enhanced hits without invoking engines");
                    cloud.ReturnUnknown = true;
                    result = service.Compare(new SearchRequest { Keyword = "maths" });
                    Assert(result.Outcomes.Single(o => o.Engine == "C").Hits == null && result.Outcomes.Single(o => o.Engine == "C").Error != null, "unknown cloud hit suppressed");
                    cloud.ReturnUnknown = false;
                    var invalid = service.Compare(new SearchRequest { Keyword = "!!!" });
                    Assert(invalid.Outcomes.All(o => o.Hits.Length == 0 && !o.Milliseconds.HasValue), "invalid request short-circuit");
                    sql.Revoke = true;
                    Throws(() => service.Compare(new SearchRequest { Keyword = "maths" }), "revoked scope invalidates session");
                }
                // A document may be in the authorized corpus but outside this query's grade scope.
                using (var cloud = new FakeCloud { ReturnUnknown = true })
                {
                    var service = new ComparisonService(new FakeSql { IncludeWrongGrade = true }, cloud);
                    var result = service.Compare(new SearchRequest { Keyword = "maths 7" });
                    Assert(result.CorpusCount == 2 && result.Plan.CandidateCount == 1, "grade scope narrows authorized corpus");
                    Assert(result.Outcomes.Single(o => o.Engine == "C").Hits == null &&
                        result.Outcomes.Single(o => o.Engine == "C").Error != null,
                        "authorized but wrong-grade cloud hit is suppressed");
                }
                // The two native adapters receive the same level-filtered IDs. Even an
                // authorized Primary result must be suppressed for a Secondary query.
                var levelSql = new FakeSql { IncludeWrongGrade = true, LevelScope = true };
                using (var cloud = new FakeCloud { ReturnUnknown = true })
                {
                    var service = new ComparisonService(levelSql, cloud);
                    var result = service.Compare(new SearchRequest { Keyword = "sec maths" });
                    Assert(result.Outcomes.Single(o => o.Engine == "A").Hits.Length == 2, "baseline A is not level-filtered");
                    Assert(levelSql.LastCandidates.SequenceEqual(new[] { Id }) && cloud.LastCandidates.SequenceEqual(new[] { Id }), "both native engines receive only authorized Secondary IDs");
                    Assert(result.Outcomes.Single(o => o.Engine == "B").Hits.Single().Id == Id, "enhanced SQL allowed Secondary hit");
                    Assert(result.Outcomes.Single(o => o.Engine == "C").Hits == null && result.Outcomes.Single(o => o.Engine == "C").Error != null, "wrong-level cloud hit suppressed");
                }
                Console.WriteLine("PASS: " + assertions + " contract assertions. Test doubles only; no SQL or Azure accessed.");
                return 0;
            }
            catch (Exception ex) { Console.Error.WriteLine("FAILED: " + ex.Message); return 1; }
        }

        /// <summary>Exercises school-level matching with compact and contradictory metadata.</summary>
        private static void TestSchoolLevelScope()
        {
            var sec1 = LevelResource(11, "Secondary 1", "Mathematics Text Book");
            var sec2 = LevelResource(12, "Secondary 2", "Mathematics Textbook");
            var compact = LevelResource(13, "Sec1", "Mathematics Textbook");
            var primary = LevelResource(14, "Primary 1", "Secondary Mathematics Textbook");
            primary.Fields["curriculum"] = new[] { "Secondary Mathematics Curriculum" };
            var priCompact = LevelResource(15, "Pri1", "Mathematics Textbook");
            var generic = LevelResource(16, "Grade 7", "Mathematics Textbook");
            generic.Fields["series"] = new[] { "Secondary Mathematics" };
            var unknown = LevelResource(17, "Grade 7", "Mathematics Textbook");
            unknown.Fields["curriculum"] = new[] { "Secondary Mathematics Curriculum" };
            var ambiguous = LevelResource(18, "General", "Primary and Secondary Mathematics Textbook");
            var workbook = LevelResource(19, "Sec1", "Mathematics Workbook");
            var science = LevelResource(20, "Secondary 1", "Mathematics Textbook");
            science.Fields["subject"] = new[] { "Science" };
            var combined = LevelResource(21, "Sec 1 & 2", "Mathematics Textbook");
            var corpus = new[] { sec1, sec2, compact, primary, priCompact, generic, unknown, ambiguous, workbook, science, combined };
            var expectedLevel = new[] { sec1.Id, sec2.Id, compact.Id, generic.Id, workbook.Id, combined.Id };
            foreach (var keyword in new[] { "sec maths tb", "secondary mathematics textbook", "secondary mathematics text book", "tb maths sec" })
            {
                var plan = QueryParser.Parse(new SearchRequest { Keyword = keyword }, corpus);
                Assert(!plan.Invalid && plan.RequestedLevel == "secondary" && plan.Alternatives.Length == 2 &&
                    !plan.Alternatives.SelectMany(x => x).Any(t => t == "sec" || t == "secondary"), "level is not a redundant native term: " + keyword);
                Assert(SearchScope.CandidateIds(corpus, plan).SequenceEqual(expectedLevel), "compact and primary precision: " + keyword);
                Assert(SearchScope.ExplainNoHits(corpus, plan).Contains("all text groups=5"), "metadata text groups match five textbooks: " + keyword);
            }
            foreach (var keyword in new[] { "sec maths tb 1", "secondary 1 mathematics textbook", "sec1 maths tb", "maths 1 tb sec" })
            {
                var plan = QueryParser.Parse(new SearchRequest { Keyword = keyword }, corpus);
                Assert(plan.RequestedLevel == "secondary" && plan.RequestedGrade == "secondary 1" &&
                    SearchScope.CandidateIds(corpus, plan).SequenceEqual(new[] { sec1.Id, compact.Id, workbook.Id, combined.Id }), "qualified compact grade: " + keyword);
            }
            var levelOnly = QueryParser.Parse(new SearchRequest { Keyword = "sec" }, corpus);
            Assert(!levelOnly.Invalid && levelOnly.RequestedLevel == "secondary" && levelOnly.Tokens.Length == 0 &&
                levelOnly.Alternatives.Length == 0 && AzureSearchClient.FuzzyQuery(levelOnly) == null, "level-only search uses bounded candidate IDs, never fuzzy");
            var typo = QueryParser.Parse(new SearchRequest { Keyword = "sec scince" }, corpus);
            Assert(AzureSearchClient.FuzzyQuery(typo) == "scince~1" && AzureSearchClient.FuzzySearchFields(typo) == "subject", "level-qualified subject typo remains subject-only");
            var knownType = QueryParser.Parse(new SearchRequest { Keyword = "sec textbook" }, corpus);
            Assert(AzureSearchClient.FuzzyQuery(knownType) == null, "known textbook aliases never fuzzed");
            Assert(!SearchScope.MatchesLevel(primary, "secondary") && SearchScope.MatchesLevel(primary, "primary"), "structured Primary wins over contradictory title and curriculum");
            Assert(SearchScope.MatchesLevel(compact, "secondary") && SearchScope.MatchesLevel(priCompact, "primary"), "compact grade levels");
            Assert(!SearchScope.MatchesLevel(unknown, "secondary") && !SearchScope.MatchesLevel(ambiguous, "secondary"), "curriculum-only and ambiguous fallback excluded");
            Assert(!SearchScope.MatchesLevel(LevelResource(22, "Sec10", "Secondary Mathematics"), "secondary"), "unrecognized populated grade not guessed");
            Assert(SearchScope.MatchesGrade(priCompact, "1"), "compact Primary label retains generic grade compatibility");
            var explicitGrade = QueryParser.Parse(new SearchRequest { Keyword = "sec maths grade 7" }, corpus);
            Assert(explicitGrade.RequestedGrade == "7" && SearchScope.CandidateIds(corpus, explicitGrade).SequenceEqual(new[] { generic.Id }), "generic grade and explicit level both required");
            var primaryOnly = QueryParser.Parse(new SearchRequest { Keyword = "pri maths" }, corpus);
            Assert(SearchScope.CandidateIds(corpus, primaryOnly).SequenceEqual(new[] { primary.Id, priCompact.Id }), "primary not secondary");
            Assert(QueryParser.Parse(new SearchRequest { Keyword = "pri sec maths" }, corpus).Invalid, "conflicting school levels rejected");
            Assert(QueryParser.Parse(new SearchRequest { Keyword = "sec maths", Filters = new Dictionary<string, string> { ["grade"] = "Primary 1" } }, corpus).Invalid, "contradictory dropdown rejected");
            var narrowed = QueryParser.Parse(new SearchRequest { Keyword = "sec maths", Filters = new Dictionary<string, string> { ["grade"] = "Sec1" } }, corpus);
            Assert(SearchScope.CandidateIds(corpus, narrowed).SequenceEqual(new[] { compact.Id, workbook.Id }), "exact dropdown remains enforced");
        }

        private static Resource LevelResource(int number, string grade, string title)
        {
            var r = Sample();
            r.Id = "00000000-0000-0000-0000-" + number.ToString("D12");
            r.Fields["grade"] = new[] { grade };
            r.Fields["title"] = new[] { title };
            r.Fields["series"] = new string[0];
            return r;
        }

        /// <summary>Builds a small synthetic canonical resource for test assertions.</summary>
        private static Resource Sample()
        {
            var r = new Resource { Id = Id, Fields = Metadata.Fields.ToDictionary(f => f, f => new string[0]) };
            r.Fields["title"] = new[] { "Mathematics" };
            r.Fields["subject"] = new[] { "Mathematics" };
            r.Fields["grade"] = new[] { "Grade 6", "Grade 7" };
            r.Fields["series"] = new[] { "Teacher's Guide" };
            return r;
        }

        /// <summary>Records a successful assertion or fails the test process.</summary>
        private static void Assert(bool condition, string name)
        { if (!condition) throw new Exception(name); assertions++; Console.WriteLine("PASS: " + name); }

        /// <summary>Requires an expected exception rather than a silent pass.</summary>
        private static void Throws(Action action, string name)
        {
            bool caught = false;
            try { action(); } catch (InvalidOperationException) { caught = true; } catch (ArgumentException) { caught = true; }
            Assert(caught, name);
        }

        /// <summary>Explicit test double for the approved SQL scope.</summary>
        private sealed class FakeSql : ISchoolLibrary
        {
            public bool Revoke { get; set; }
            public bool IncludeWrongGrade { get; set; }
            public bool LevelScope { get; set; }
            public string[] LastCandidates { get; private set; }
            /// <summary>Returns synthetic authorized IDs or simulates revocation.</summary>
            public string[] SearchCurrent(string keyword)
            { return Revoke ? new string[0] : IncludeWrongGrade ? new[] { Id, Unknown } : new[] { Id }; }
            /// <summary>Returns fresh canonical test resources.</summary>
            public Resource[] ReadMetadata(string[] allowedIds)
            {
                if (!IncludeWrongGrade) return new[] { Sample() };
                var wrong = Sample();
                wrong.Id = Unknown;
                wrong.Fields["grade"] = new[] { LevelScope ? "Primary 1" : "Primary 4" };
                var correct = Sample();
                if (LevelScope) correct.Fields["grade"] = new[] { "Sec1" };
                return new[] { correct, wrong };
            }
            /// <summary>Returns an explicit synthetic hit.</summary>
            public EngineResult SearchEnhanced(string[] allowedIds, SearchPlan plan)
            { LastCandidates = allowedIds; return new EngineResult { Strategy = "test double", Hits = new[] { new Hit { Id = Id } } }; }
        }

        /// <summary>Explicit test double for native cloud search.</summary>
        private sealed class FakeCloud : ICloudSearch
        {
            public bool ReturnUnknown { get; set; }
            public string[] LastCandidates { get; private set; }
            /// <summary>Accepts the synthetic corpus used in these contract tests.</summary>
            public void Verify(Resource[] expected) { }
            /// <summary>Returns either the allowed ID or an intentionally invalid test hit.</summary>
            public EngineResult Search(string[] allowedIds, SearchPlan plan)
            { LastCandidates = allowedIds; return new EngineResult { Strategy = "test double", Hits = new[] { new Hit { Id = ReturnUnknown ? Unknown : Id } } }; }
            /// <summary>No unmanaged resources are used by the test double.</summary>
            public void Dispose() { }
        }
    }
}
