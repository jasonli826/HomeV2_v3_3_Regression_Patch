using System;
using System.Data.SqlClient;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using HomeV2.Search.Infrastructure.Configuration;

namespace HomeV2.Search.Sync
{
    internal sealed class Connection : IDisposable
    {
        const string Server="MYMCORPDB701.mceducation.azure,62020";
        readonly HttpClient http;
        readonly bool managed;
        string token;
        long expires;

        internal Connection(string mode, HttpMessageHandler handler=null)
        {
            if(mode!="ManagedIdentity" && mode!="Environment") throw new InvalidOperationException("Unsupported authentication mode.");
            managed=mode=="ManagedIdentity";
            http=new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect=false, UseProxy=false, UseCookies=false })
                { Timeout=TimeSpan.FromSeconds(60) };
        }

        static string Required(string name)
        {
            var value=Environment.GetEnvironmentVariable(name);
            if(String.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("Missing "+name);
            return value;
        }

        JObject Get(string url,string bearer=null)
        {
            using(var req=new HttpRequestMessage(HttpMethod.Get,url))
            {
                if(bearer==null) req.Headers.Add("Metadata","true");
                else req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",bearer);
                using(var response=http.SendAsync(req).GetAwaiter().GetResult())
                {
                    if(!response.IsSuccessStatusCode) throw new InvalidOperationException("Managed identity or Key Vault HTTP "+(int)response.StatusCode);
                    using(var reader=new JsonTextReader(new System.IO.StringReader(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())))
                    {
                        reader.DateParseHandling=DateParseHandling.None;
                        return JObject.Load(reader);
                    }
                }
            }
        }

        JObject Identity(string resource)
        {
            return Get("http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource="+Uri.EscapeDataString(resource));
        }

        bool CanRefreshCli => !managed && !String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("POC_AZURE_CLI_PATH"))
            && !String.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("POC_AZURE_SUBSCRIPTION_ID"));

        string SearchToken()
        {
            if(!managed)
            {
                string initial=Required("AZURE_SEARCH_TOKEN");
                return CanRefreshCli ? HomeV2.Search.Infrastructure.Azure.AzureSearchTokenProvider.GetToken(initial) : initial;
            }
            if(token==null || expires<=DateTimeOffset.UtcNow.ToUnixTimeSeconds()+120)
            {
                var result=Identity("https://search.azure.com");
                token=(string)result["access_token"];
                expires=(long)result["expires_on"];
                if(String.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Managed identity returned no Search token.");
            }
            return token;
        }

        internal Settings LoadSql(bool allowException)
        {
            string user,password;
            if(managed)
            {
                var vault=(string)Identity("https://vault.azure.net")["access_token"];
                if(String.IsNullOrWhiteSpace(vault)) throw new InvalidOperationException("Missing Key Vault token.");
                const string prefix="https://kv-serveraccess.vault.azure.net/secrets/dbaisearch-";
                user=(string)Get(prefix+"user?api-version=7.4",vault)["value"];
                password=(string)Get(prefix+"pwd?api-version=7.4",vault)["value"];
            }
            else
            {
                user=Required("HOMEV2_SQL_USER");
                password=Required("HOMEV2_SQL_PASSWORD");
            }
            if(String.IsNullOrWhiteSpace(user)||String.IsNullOrEmpty(password)) throw new InvalidOperationException("Missing SQL credentials.");
            var builder=new SqlConnectionStringBuilder { DataSource=Server, InitialCatalog="SchoolDNA60",
                Encrypt=true, TrustServerCertificate=allowException, ApplicationIntent=ApplicationIntent.ReadOnly,
                UserID=user, Password=password, ConnectTimeout=15, PersistSecurityInfo=false,ApplicationName="HomeV2.Search.Sync" };
            Environment.SetEnvironmentVariable("POC_APPROVED_STAGING_READ","YES");
            Environment.SetEnvironmentVariable("POC_APPROVED_SQL_SERVER",Server);
            Environment.SetEnvironmentVariable("POC_ALLOW_UNTRUSTED_CERTIFICATE",allowException?"YES":null);
            Environment.SetEnvironmentVariable("POC_SQL_CONNECTION_STRING",builder.ConnectionString);
            try { return Settings.LoadCatalogue(); }
            finally { Environment.SetEnvironmentVariable("POC_SQL_CONNECTION_STRING",null); builder.Clear(); }
        }

        internal JObject Request(Uri uri,JObject body)
        {
            if(uri.GetLeftPart(UriPartial.Authority)!=Settings.Endpoint) throw new InvalidOperationException("Unexpected Search host.");
            for(int attempt=0;attempt<4;attempt++)
            {
                if(attempt!=0) Thread.Sleep(1000 << (attempt-1));
                try
                {
                    using(var req=new HttpRequestMessage(body==null?HttpMethod.Get:HttpMethod.Post,uri))
                    {
                        req.Headers.Authorization=new AuthenticationHeaderValue("Bearer",SearchToken());
                        if(body!=null) req.Content=new StringContent(body.ToString(Formatting.None),Encoding.UTF8,"application/json");
                        using(var response=http.SendAsync(req).GetAwaiter().GetResult())
                        {
                            var code=(int)response.StatusCode;
                            if(code==404 && body==null) return null;
                            if(code==401 && (managed || CanRefreshCli))
                            {
                                if(managed) token=null;
                                else HomeV2.Search.Infrastructure.Azure.AzureSearchTokenProvider.InvalidateToken(req.Headers.Authorization.Parameter);
                                if(attempt==0) continue;
                            }
                            if(AzureIndex.Retryable(code) && attempt<3) continue;
                            if(!response.IsSuccessStatusCode) throw new InvalidOperationException("Azure Search HTTP "+code);
                            using(var reader=new JsonTextReader(new System.IO.StringReader(response.Content.ReadAsStringAsync().GetAwaiter().GetResult())))
                            {
                                reader.DateParseHandling=DateParseHandling.None;
                                return JObject.Load(reader);
                            }
                        }
                    }
                }
                catch(HttpRequestException) when(attempt<3) { }
                catch(TaskCanceledException) when(attempt<3) { }
            }
            throw new InvalidOperationException("Search retries exhausted.");
        }

        public void Dispose() { http.Dispose(); }
    }
}
