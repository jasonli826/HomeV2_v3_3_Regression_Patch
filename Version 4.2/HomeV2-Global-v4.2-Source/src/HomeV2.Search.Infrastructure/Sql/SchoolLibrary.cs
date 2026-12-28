using System;
using System.Collections.Generic;
using System.Data;
using System.Data.SqlClient;
using System.Globalization;
using System.IO;
using System.Linq;
using HomeV2.Search.Application;
using HomeV2.Search.Domain;
using HomeV2.Search.Infrastructure.Configuration;
using Newtonsoft.Json;

namespace HomeV2.Search.Infrastructure.Sql
{
    /// <summary>Read-only adapter for the global SchoolDNA60 catalogue and metadata tables.</summary>
    public sealed class SchoolLibrary : ISchoolLibrary
    {
        private readonly Settings settings;
        private readonly string query;

        /// <summary>Loads the embedded, reviewable metadata SQL; no database operation occurs here.</summary>
        public SchoolLibrary(Settings settings)
        {
            this.settings = settings;
            var assembly = typeof(SchoolLibrary).Assembly;
            using (var stream = assembly.GetManifestResourceStream("HomeV2.Search.Infrastructure.Sql.Metadata.sql"))
            using (var reader = new StreamReader(stream ?? throw new InvalidOperationException("Embedded SQL missing.")))
                query = reader.ReadToEnd();
        }

        /// <summary>Opens the approved SQL database. Read-only account permissions are mandatory outside this code.</summary>
        private SqlConnection Open()
        {
            var connection = new SqlConnection(settings.SqlConnection);
            try
            {
                connection.Open();
                if (connection.Database != "SchoolDNA60") throw new InvalidOperationException("Unexpected database.");
                return connection;
            }
            catch { connection.Dispose(); throw; }
        }

        // Keyset order must use SQL uniqueidentifier comparison, not lexical GUID order.
        public IEnumerable<Resource[]> ReadCatalogue(int pageSize)
        {
            if (pageSize < 1 || pageSize > 1000) throw new ArgumentOutOfRangeException(nameof(pageSize));
            Guid? cursor = null;
            while (true)
            {
                var ids = new List<string>(pageSize);
                using (var db = Open())
                using (var cmd = db.CreateCommand())
                {
                    cmd.CommandText = "dbo.s_src_get_library_search_index_data";
                    cmd.CommandType = CommandType.StoredProcedure;
                    cmd.CommandTimeout = 120;
                    cmd.Parameters.Add("@AfterId",SqlDbType.UniqueIdentifier).Value=(object)cursor ?? DBNull.Value;
                    cmd.Parameters.Add("@PageSize",SqlDbType.Int).Value=pageSize;
                    using (var reader = cmd.ExecuteReader())
                    {
                        int column = reader.GetOrdinal("channel_id");
                        while (reader.Read())
                        {
                            Guid next = reader.GetGuid(column);
                            if (ids.Count >= pageSize || next == Guid.Empty ||
                                (cursor.HasValue && new System.Data.SqlTypes.SqlGuid(next).CompareTo(new System.Data.SqlTypes.SqlGuid(cursor.Value)) <= 0))
                                throw new InvalidOperationException("Invalid SQL catalogue page or cursor.");
                            ids.Add(next.ToString("D"));
                            cursor = next;
                        }
                    }
                }
                if (ids.Count == 0) yield break;
                var page = ReadMetadata(ids.ToArray()).ToDictionary(r=>r.Id,StringComparer.Ordinal);
                if (page.Count != ids.Count || ids.Any(id=>!page.ContainsKey(id)))
                    throw new InvalidOperationException("Catalogue changed or metadata missing. Rerun a dry run.");
                yield return ids.Select(id=>page[id]).ToArray();
                if (ids.Count < pageSize) yield break;
            }
        }

        // Engine A is a literal phrase baseline over the verified catalogue.
        // The production Table procedure requires an identity, so it stays separate.
        public string[] SearchPhrase(string[] candidates, string phrase)
        {
            if (candidates.Length == 0) return new string[0];
            if (candidates.Length > ComparisonService.MaximumResources ||
                candidates.Any(id => !Guid.TryParseExact(id, "D", out _)))
                throw new InvalidOperationException("Invalid catalogue IDs.");
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandTimeout = 120;
                cmd.CommandText = @"
SELECT ch.idno
FROM OPENJSON(@ids) WITH (idno uniqueidentifier '$') AS permitted
JOIN dbo.t_resource_channel AS ch ON ch.idno = permitted.idno
JOIN dbo.dmr_resource AS r ON r.idno = ch.idno
WHERE ch.lms_channel_id = 6
  AND EXISTS (SELECT 1 FROM dbo.dmr_resource_subject AS rs WHERE rs.idno = ch.idno)
  AND (@phrase = N'' OR CHARINDEX(@phrase, r.title) > 0
       OR CHARINDEX(@phrase, ch.home_title) > 0 OR CHARINDEX(@phrase, ch.orderno) > 0)
ORDER BY r.title, ch.idno;";
                cmd.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = JsonConvert.SerializeObject(candidates);
                cmd.Parameters.Add("@phrase", SqlDbType.NVarChar, -1).Value = phrase ?? "";
                var ids = new List<string>();
                using (var rows = cmd.ExecuteReader())
                    while (rows.Read()) ids.Add(rows.GetGuid(0).ToString("D"));
                return ids.ToArray();
            }
        }

        /// <summary>Reads each approved metadata field, aggregating multi-valued relationships by GUID.</summary>
        public Resource[] ReadMetadata(string[] allowedIds)
        {
            var rows = Execute(allowedIds, new SearchPlan { Alternatives = new string[0][], Filters = new Dictionary<string, string>() }, false);
            return rows.GroupBy(r => r.Id).Select(g => new Resource
            {
                Id = g.Key,
                Fields = Metadata.Fields.ToDictionary(f => f, f => g.Where(r => r.Field == f).Select(r => r.Value)
                    .Where(v => !String.IsNullOrWhiteSpace(v)).Distinct(StringComparer.Ordinal).OrderBy(v => v, StringComparer.Ordinal).ToArray())
            }).OrderBy(r => r.Id, StringComparer.Ordinal).ToArray();
        }

        /// <summary>Executes multi-field AND-of-OR SQL matching plus exact filters and title-hit ranking.</summary>
        public EngineResult SearchEnhanced(string[] allowedIds, SearchPlan plan)
        {
            var rows = Execute(allowedIds, plan, true);
            return new EngineResult { Strategy = "Parameterized SQL: multi-field terms, synonyms, structured filters",
                Hits = rows.Select(r => new Hit { Id = r.Id, Score = Int32.Parse(r.Value, CultureInfo.InvariantCulture) })
                    .OrderByDescending(h => h.Score).ThenBy(h => h.Id, StringComparer.Ordinal).ToArray() };
        }

        /// <summary>Executes the fixed SELECT-only SQL with bounded JSON parameters; never concatenates input into SQL.</summary>
        private List<FieldRow> Execute(string[] ids, SearchPlan plan, bool search)
        {
            if (ids.Length == 0) return new List<FieldRow>();
            if (ids.Length > ComparisonService.MaximumResources || ids.Any(id => !Guid.TryParseExact(id, "D", out _)))
                throw new InvalidOperationException("Invalid approved scope.");
            using (var connection = Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandText = query;
                command.CommandTimeout = 30;
                command.Parameters.Add("@ids", SqlDbType.NVarChar, -1).Value = JsonConvert.SerializeObject(ids);
                command.Parameters.Add("@terms", SqlDbType.NVarChar, -1).Value = JsonConvert.SerializeObject(plan.Alternatives);
                command.Parameters.Add("@filters", SqlDbType.NVarChar, -1).Value = JsonConvert.SerializeObject(plan.Filters);
                command.Parameters.Add("@search", SqlDbType.Bit).Value = search;
                using (var reader = command.ExecuteReader())
                {
                    var result = new List<FieldRow>();
                    while (reader.Read()) result.Add(new FieldRow { Id = reader.GetGuid(0).ToString("D"), Field = reader.GetString(1), Value = reader.GetString(2) });
                    return result;
                }
            }
        }

        /// <summary>Internal normalized SQL field projection.</summary>
        private sealed class FieldRow
        {
            public string Id { get; set; }
            public string Field { get; set; }
            public string Value { get; set; }
        }
    }
}
