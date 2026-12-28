using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using HomeV2.Search.Application;
using HomeV2.Search.Domain;
using Newtonsoft.Json;

namespace HomeV2.Search.Host
{
    /// <summary>Local-only presentation adapter. No secrets or selectable account identifiers are sent to the browser.</summary>
    internal sealed class DemoServer
    {
        private const string Origin = "http://localhost:8765";
        private readonly ComparisonService service;
        private readonly string webRoot = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Web");

        /// <summary>Accepts the verified comparison service from the composition root.</summary>
        internal DemoServer(ComparisonService service) { this.service = service; }

        /// <summary>Hosts a loopback-only, single-request-at-a-time web demo.</summary>
        internal void Run()
        {
            using (var listener = new HttpListener())
            {
                listener.Prefixes.Add(Origin + "/");
                listener.Start();
                Console.WriteLine("Open " + Origin + "/ (LIVE). Ctrl+C to stop. Never expose this test server remotely.");
                while (true)
                {
                    var context = listener.GetContext();
                    try { Handle(context); }
                    catch (ArgumentException ex) { WriteJson(context, 400, new { Error = ex.Message }); }
                    catch (JsonException) { WriteJson(context, 400, new { Error = "Invalid JSON request." }); }
                    catch (Exception ex) { Console.Error.WriteLine("Request stopped: " + ex.GetType().Name); WriteJson(context, 503, new { Error = "Unable to verify access or catalogue. Check sync and retry." }); }
                }
            }
        }

        /// <summary>Serves an explicit static-file allowlist and validates bounded same-origin API requests.</summary>
        private void Handle(HttpListenerContext ctx)
        {
            var request = ctx.Request;
            if (!request.IsLocal || request.Headers["Forwarded"] != null || request.Headers["X-Forwarded-For"] != null || !String.Equals(request.Headers["Host"], "localhost:8765", StringComparison.OrdinalIgnoreCase))
            { WriteJson(ctx, 403, new { Error = "Localhost only." }); return; }
            string path = request.Url.AbsolutePath;
            if (request.HttpMethod == "GET")
            {
                switch (path)
                {
                    case "/": ServeFile(ctx, "index.html", "text/html"); return;
                    case "/app.js": ServeFile(ctx, "app.js", "application/javascript"); return;
                    case "/styles.css": ServeFile(ctx, "styles.css", "text/css"); return;
                    case "/api/catalog": WriteJson(ctx, 200, new { Mode = "Actual SQL + Azure", Filters = service.GetFilterOptions(), CorpusCount = service.Corpus.Length }); return;
                }
            }
            if (request.HttpMethod == "POST" && path == "/api/compare")
            {
                if (request.Headers["Origin"] != Origin || !String.Equals((request.ContentType ?? "").Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase) || request.ContentLength64 < 0 || request.ContentLength64 > 8192)
                { WriteJson(ctx, 400, new { Error = "Expected bounded same-origin JSON." }); return; }
                SearchRequest search;
                using (var reader = new StreamReader(request.InputStream, Encoding.UTF8)) search = JsonConvert.DeserializeObject<SearchRequest>(reader.ReadToEnd(), new JsonSerializerSettings { MaxDepth = 12 });
                var result = service.Compare(search);
                var hits = new HashSet<string>(result.Outcomes.Where(o => o.Hits != null).SelectMany(o => o.Hits).Select(h => h.Id), StringComparer.Ordinal);
                WriteJson(ctx, 200, new { Result = result,
                    AvailableFilters = Metadata.FilterFields.ToDictionary(f => f, f => Metadata.Values(service.Corpus, f)),
                    Resources = service.Corpus.Where(r => hits.Contains(r.Id)).ToArray() });
                return;
            }
            WriteJson(ctx, 404, new { Error = "Not found." });
        }

        /// <summary>Reads only a known packaged static file.</summary>
        private void ServeFile(HttpListenerContext ctx, string filename, string type)
        { Write(ctx, 200, type, File.ReadAllText(Path.Combine(webRoot, filename))); }

        /// <summary>Serializes a JSON response without embedding HTML.</summary>
        private static void WriteJson(HttpListenerContext ctx, int status, object body)
        { Write(ctx, status, "application/json", JsonConvert.SerializeObject(body)); }

        /// <summary>Writes a no-cache, content-type-protected response and closes the stream.</summary>
        private static void Write(HttpListenerContext ctx, int status, string type, string body)
        {
            byte[] data = Encoding.UTF8.GetBytes(body);
            try
            {
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = type + "; charset=utf-8";
                ctx.Response.Headers["Cache-Control"] = "no-store";
                ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                ctx.Response.Headers["X-Frame-Options"] = "DENY";
                ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self'; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'";
                ctx.Response.ContentLength64 = data.Length;
                ctx.Response.OutputStream.Write(data, 0, data.Length);
            }
            catch (HttpListenerException) { /* Client disconnected; the next request may continue. */ }
            catch (IOException) { /* Client disconnected. */ }
            finally { ctx.Response.Close(); }
        }
    }
}
