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
    /// <summary>Read-only adapter for the attached SchoolDNA60 Table SP and existing metadata tables.</summary>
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

        // Validate the test pairing against SQL. Template 210 uses the local Kindergarten 2 label.
        public bool UsesKindergartenAlias()
        {
            using (var db = Open())
            using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = @"SELECT s.template_id FROM dbo.mshare_school s
                    JOIN dbo.mshare_user u ON u.sch_id=s.sch_id
                    WHERE s.sch_id=@school AND u.user_id=@user";
                cmd.Parameters.Add("@school",SqlDbType.UniqueIdentifier).Value=settings.SchoolId;
                cmd.Parameters.Add("@user",SqlDbType.UniqueIdentifier).Value=settings.UserId;
                object value=cmd.ExecuteScalar();
                if (value == null || value == DBNull.Value) throw new InvalidOperationException("Invalid school and user pairing.");
                return Convert.ToInt32(value,CultureInfo.InvariantCulture)==210;
            }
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

        /// <summary>Calls the existing search procedure using its actual JSON input contract.</summary>
        public string[] SearchCurrent(string keyword)
        {
            if (settings.SchoolId == Guid.Empty || settings.UserId == Guid.Empty)
                throw new InvalidOperationException("An authorized test identity is required for user search.");
            using (var connection = Open())
            using (var command = connection.CreateCommand())
            {
                command.CommandType = CommandType.StoredProcedure;
                command.CommandText = "dbo.s_src_get_my_newchannellist_all_Table";
                command.CommandTimeout = 30;
                command.Parameters.Add("@inJSON", SqlDbType.NVarChar, -1).Value = JsonConvert.SerializeObject(new
                {
                    userinfo = new { sch_id = settings.SchoolId.ToString("D"), user_id = settings.UserId.ToString("D") },
                    keyword = keyword ?? ""
                });
                using (var reader = command.ExecuteReader())
                {
                    int column = reader.GetOrdinal("channel_id");
                    var result = new List<string>();
                    while (reader.Read()) result.Add(Guid.Parse(Convert.ToString(reader.GetValue(column), CultureInfo.InvariantCulture)).ToString("D"));
                    // The existing SP can emit multiple rows for a channel with several subjects.
                    return result.Distinct(StringComparer.Ordinal).ToArray();
                }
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
