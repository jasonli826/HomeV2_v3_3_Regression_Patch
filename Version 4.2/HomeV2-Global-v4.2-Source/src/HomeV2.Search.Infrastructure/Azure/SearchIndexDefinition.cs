using System.Linq;
using HomeV2.Search.Domain;
using HomeV2.Search.Infrastructure.Configuration;
using Newtonsoft.Json.Linq;

namespace HomeV2.Search.Infrastructure.Azure
{
    /// <summary>Versioned Azure schema; one document per GUID, with multi-valued metadata.</summary>
    internal static class SearchIndexDefinition
    {
        internal const string Rules = "math, maths, mathematics\npri, primary\nsec, secondary\ntb, textbook";

        /// <summary>Builds the native Solr synonym map definition.</summary>
        internal static JObject SynonymMap()
        {
            return new JObject { ["name"] = Settings.Map, ["format"] = "solr", ["synonyms"] = Rules };
        }

        /// <summary>Builds the immutable search schema, including text weights and native BM25.</summary>
        internal static JObject Index()
        {
            var fields = new JArray(new JObject { ["name"] = "id", ["type"] = "Edm.String", ["key"] = true,
                ["searchable"] = false, ["filterable"] = true, ["facetable"] = false, ["sortable"] = true, ["retrievable"] = true });
            foreach (string name in Metadata.Fields)
            {
                bool facet = Metadata.FilterFields.Contains(name);
                var field = new JObject { ["name"] = name, ["type"] = "Collection(Edm.String)", ["key"] = false,
                    ["searchable"] = true, ["filterable"] = facet, ["facetable"] = facet, ["sortable"] = false,
                    ["retrievable"] = true, ["analyzer"] = "standard.lucene" };
                if (name != "grade" && name != "orderno") field["synonymMaps"] = new JArray(Settings.Map);
                fields.Add(field);
            }
            return new JObject { ["name"] = Settings.Index, ["fields"] = fields,
                ["similarity"] = new JObject { ["@odata.type"] = "#Microsoft.Azure.Search.BM25Similarity" },
                ["scoringProfiles"] = new JArray(new JObject { ["name"] = "library", ["text"] = new JObject {
                    ["weights"] = new JObject { ["title"] = 10, ["home_title"] = 8, ["display"] = 7, ["subject"] = 6,
                        ["series"] = 4, ["type"] = 3, ["keywords"] = 2 } } }) };
        }

        /// <summary>Converts canonical metadata into a search document without including user identifiers.</summary>
        internal static JObject Document(Resource resource)
        {
            var document = new JObject { ["id"] = resource.Id };
            foreach (string field in Metadata.Fields) document[field] = new JArray(resource.Fields[field]);
            return document;
        }
    }
}
