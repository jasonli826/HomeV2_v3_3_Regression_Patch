using System;
using System.Data.SqlClient;

namespace HomeV2.Search.Infrastructure.Configuration
{
    /// <summary>All sensitive configuration stays in the caller's environment, never in browser or source.</summary>
    public sealed class Settings
    {
        public const string Endpoint = "https://mceduhub-ai-search-test.search.windows.net";
        public const string Index = "homev2-library-compare-poc-global-v4";
        public static string Map { get { return Index + "-synonyms"; } }

        public string SqlConnection { get; private set; }
        public Guid SchoolId { get; private set; }
        public Guid UserId { get; private set; }
        public string Token { get; private set; }

        /// <summary>Validates the explicitly approved staging connection and test identity.</summary>
        public static Settings Load(bool needSql, bool needAzure)
        {
            return LoadCore(needSql, needAzure, false);
        }

        internal static Settings LoadCatalogue()
        {
            return LoadCore(true, false, true);
        }

        private static Settings LoadCore(bool needSql, bool needAzure, bool catalogue)
        {
            Console.WriteLine("POC target: GLOBAL | " + Index);
            var settings = new Settings();
            if (needSql)
            {
                if (Environment.GetEnvironmentVariable("POC_APPROVED_STAGING_READ") != "YES")
                    throw new InvalidOperationException("Confirm approved staging read-only access using POC_APPROVED_STAGING_READ=YES.");
                var b = new SqlConnectionStringBuilder(Required("POC_SQL_CONNECTION_STRING"));
                if (b.InitialCatalog != "SchoolDNA60" || !b.Encrypt || b.ApplicationIntent != ApplicationIntent.ReadOnly)
                    throw new InvalidOperationException("Expected SchoolDNA60, Encrypt=True, ApplicationIntent=ReadOnly.");
                // Require explicit hostname confirmation in addition to the read-only SQL account. The name alone is not proof of staging.
                if (!String.Equals(b.DataSource, Required("POC_APPROVED_SQL_SERVER"), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("SQL server does not match the approved staging host.");
                if (b.TrustServerCertificate &&
                    (Environment.GetEnvironmentVariable("POC_ALLOW_UNTRUSTED_CERTIFICATE") != "YES" ||
                     !String.Equals(b.DataSource, "MYMCORPDB701.mceducation.azure,62020", StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Certificate exception requires staging approval.");
                settings.SqlConnection = b.ConnectionString;
                if (catalogue) return settings;
                settings.SchoolId = Guid.Parse(Required("POC_SCHOOL_ID"));
                settings.UserId = Guid.Parse(Required("POC_USER_ID"));
                if (settings.SchoolId == Guid.Empty || settings.UserId == Guid.Empty) throw new InvalidOperationException("Valid approved test GUIDs required.");
            }
            if (needAzure) settings.Token = Required("AZURE_SEARCH_TOKEN");
            return settings;
        }

        /// <summary>Reads a nonempty configuration value without echoing secrets.</summary>
        private static string Required(string key)
        {
            var value = Environment.GetEnvironmentVariable(key);
            if (String.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Missing environment variable: " + key);
            return value.Trim();
        }

        /// <summary>Requires explicit service-owner approval before dedicated Azure writes.</summary>
        public static void RequireWrite(bool metadata)
        {
            if (Environment.GetEnvironmentVariable("POC_ALLOW_WRITES") != "YES") throw new InvalidOperationException("Azure writes not enabled or approved.");
            if (metadata && Environment.GetEnvironmentVariable("POC_APPROVED_METADATA_UPLOAD") != "YES")
                throw new InvalidOperationException("Actual resource metadata upload requires separate data-owner approval.");
        }
    }
}
