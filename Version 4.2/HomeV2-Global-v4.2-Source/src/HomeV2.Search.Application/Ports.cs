using System.Collections.Generic;
using System;
using HomeV2.Search.Domain;

namespace HomeV2.Search.Application
{
    /// <summary>Global staging catalogue shared with Sync.</summary>
    public interface ISchoolLibrary
    {
        IEnumerable<Resource[]> ReadCatalogue(int pageSize);
        string[] SearchPhrase(string[] candidates, string phrase);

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
