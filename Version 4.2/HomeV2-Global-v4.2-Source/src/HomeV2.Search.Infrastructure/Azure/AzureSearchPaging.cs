using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using HomeV2.Search.Infrastructure.Configuration;
using Newtonsoft.Json.Linq;

[assembly: InternalsVisibleTo("HomeV2.Search.PagingTests")]

namespace HomeV2.Search.Infrastructure.Azure
{
    /// <summary>Bounded POST search paging. Never changes the approved query or destination.</summary>
    internal static class AzureSearchPaging
    {
        internal const int PageSize = 1000;
        internal const string ApiVersion = "2025-09-01";
        internal static readonly Uri SearchUri = new Uri(Settings.Endpoint +
            "/indexes('" + Settings.Index + "')/docs/search.post.search?api-version=" + ApiVersion);

        /// <summary>Accept only a continuation targeting this index, HTTPS host and API version.</summary>
        internal static Uri ValidateContinuation(string value)
        {
            Uri uri;
            var path = "/indexes/" + Settings.Index + "/docs/";
            if (String.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value, UriKind.Absolute, out uri) ||
                uri.Scheme != Uri.UriSchemeHttps || uri.Port != 443 ||
                !String.Equals(uri.Host, SearchUri.Host, StringComparison.OrdinalIgnoreCase) ||
                !String.IsNullOrEmpty(uri.UserInfo) || !String.IsNullOrEmpty(uri.Fragment) ||
                uri.Query != "?api-version=" + ApiVersion)
                throw new InvalidOperationException("Azure continuation URL is outside the approved endpoint or API version.");
            string actualPath = Uri.UnescapeDataString(uri.AbsolutePath);
            if (actualPath != Uri.UnescapeDataString(SearchUri.AbsolutePath) &&
                actualPath != path + "search" && actualPath != path + "search.post.search")
                throw new InvalidOperationException("Azure continuation URL is outside the approved index search operation.");
            return uri;
        }

        private static bool Present(JToken t)
        {
            return t != null && t.Type != JTokenType.Null;
        }

        private static int Integer(JToken t, string name, int min, int max)
        {
            if (!Present(t) || t.Type != JTokenType.Integer || (long)t < min || (long)t > max)
                throw new InvalidOperationException("Invalid Azure paging " + name + ".");
            return (int)t;
        }

        /// <summary>Read one bounded logical result set using explicit skip/top and service continuations.
        /// Count changes, incomplete pages and duplicate or out-of-scope IDs fail closed.
        /// A stable index is required; Azure does not supply snapshot isolation across search calls.</summary>
        internal static JArray ReadAll(JObject request, int maximum, ISet<string> allowed,
            Func<Uri, JObject, JObject> send, Action<int, int> progress = null)
        {
            if (request == null || send == null || maximum < 1 || maximum > 100000)
                throw new ArgumentException("Invalid Azure paging configuration.");
            var original = (JObject)request.DeepClone();
            original.Remove("skip");
            original.Remove("top");
            original["count"] = true;
            // Keep one replica affinity hint for this logical search. This is best effort.
            original["sessionId"] = Guid.NewGuid().ToString("N");
            var all = new JArray();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int? total = null;
            Uri uri = SearchUri;
            var body = (JObject)original.DeepClone();
            body["skip"] = 0;
            body["top"] = Math.Min(PageSize, maximum);
            while (true)
            {
                int requested = Integer(body["top"], "top", 1, PageSize);
                if (Integer(body["skip"], "skip", 0, maximum) != all.Count)
                    throw new InvalidOperationException("Azure paging offset differs from collected rows.");
                var response = send(uri, body);
                var rows = response?["value"] as JArray;
                if (rows == null) throw new InvalidOperationException("Azure response has no result array.");
                int count = Integer(response["@odata.count"], "count (or approved result limit exceeded)", 0, maximum);
                if (total.HasValue && count != total.Value)
                    throw new InvalidOperationException("Azure result count changed during paging; no comparison.");
                total = count;
                if (rows.Count > requested || all.Count + rows.Count > count)
                    throw new InvalidOperationException("Azure returned more rows than requested or reported.");
                foreach (var row in rows)
                {
                    var doc = row as JObject;
                    Guid guid;
                    if (doc == null || doc["id"]?.Type != JTokenType.String ||
                        !Guid.TryParseExact((string)doc["id"], "D", out guid) || guid == Guid.Empty)
                        throw new InvalidOperationException("Azure result contains an invalid document ID.");
                    string id = guid.ToString("D");
                    if (!seen.Add(id)) throw new InvalidOperationException("Duplicate Azure document ID across pages; no comparison.");
                    if (allowed != null && !allowed.Contains(id))
                        throw new InvalidOperationException("Azure document outside authorized scope; no comparison.");
                    all.Add(doc.DeepClone());
                }
                progress?.Invoke(all.Count, count);
                var nextLink = response["@odata.nextLink"];
                var nextParameters = response["@search.nextPageParameters"];
                bool hasLink = Present(nextLink), hasParameters = Present(nextParameters);
                if (hasLink != hasParameters)
                    throw new InvalidOperationException("Incomplete Azure POST continuation; no comparison.");
                if (all.Count == count)
                {
                    if (hasLink) throw new InvalidOperationException("Azure continuation remains after reported total; no comparison.");
                    return all;
                }
                if (rows.Count == 0) throw new InvalidOperationException("Azure paging made no progress; no comparison.");
                body = (JObject)original.DeepClone();
                body["skip"] = all.Count;
                if (hasLink)
                {
                    if (nextLink.Type != JTokenType.String || !(nextParameters is JObject))
                        throw new InvalidOperationException("Malformed Azure continuation.");
                    uri = ValidateContinuation((string)nextLink);
                    var next = (JObject)nextParameters;
                    if (Integer(next["skip"], "continuation skip", 0, maximum) != all.Count)
                        throw new InvalidOperationException("Azure continuation skipped or repeated rows.");
                    int top = Integer(next["top"], "continuation top", 1, PageSize);
                    // Use the server's paging values, not a rewritten search or authorization filter.
                    // Absent request properties inherit the original; returned changes are rejected.
                    foreach (var property in original.Properties())
                    {
                        var returned = next[property.Name];
                        if (Present(returned) && !JToken.DeepEquals(returned, property.Value))
                            throw new InvalidOperationException("Azure continuation changed the approved query: " + property.Name);
                    }
                    body["top"] = top;
                }
                else
                {
                    // No server continuation: only advance a full client-requested page.
                    if (rows.Count != requested)
                        throw new InvalidOperationException("Azure returned an incomplete page without continuation; no comparison.");
                    uri = SearchUri;
                    body["top"] = Math.Min(PageSize, count - all.Count);
                }
            }
        }
    }
}
