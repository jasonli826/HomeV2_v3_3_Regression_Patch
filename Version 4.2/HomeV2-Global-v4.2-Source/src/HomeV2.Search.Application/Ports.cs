using System;
using HomeV2.Search.Domain;

namespace HomeV2.Search.Application
{
    /// <summary>SchoolDNA60 is authoritative for the approved test account's main-channel scope.</summary>
    public interface ISchoolLibrary
    {
        /// <summary>Executes the unchanged Table stored procedure; empty keyword returns its entitlement scope.</summary>
        string[] SearchCurrent(string keyword);

        /// <summary>Extracts canonical metadata only for the supplied authorized channel identifiers.</summary>
        Resource[] ReadMetadata(string[] allowedIds);

        /// <summary>Executes the enhanced, parameterized SQL search on the same scope.</summary>
        EngineResult SearchEnhanced(string[] allowedIds, SearchPlan plan);
    }

    /// <summary>Azure adapter is responsible for native query execution, not entitlement decisions.</summary>
    public interface ICloudSearch : IDisposable
    {
        /// <summary>Verifies the dedicated index schema and exact metadata corpus.</summary>
        void Verify(Resource[] expected);

        /// <summary>Executes native search with mandatory authorized ID filtering.</summary>
        EngineResult Search(string[] allowedIds, SearchPlan plan);
    }
}
