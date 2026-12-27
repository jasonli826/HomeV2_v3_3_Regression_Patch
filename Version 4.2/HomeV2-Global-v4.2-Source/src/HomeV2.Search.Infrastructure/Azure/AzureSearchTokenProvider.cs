using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace HomeV2.Search.Infrastructure.Azure
{
    /// <summary>Process-wide Azure CLI token cache for the staging POC.</summary>
    internal static class AzureSearchTokenProvider
    {
        private static readonly object SyncRoot = new object();
        private static readonly TimeSpan RefreshBuffer = TimeSpan.FromMinutes(5);
        private static string currentToken;
        private static string lastRejectedToken;
        private static DateTimeOffset expiresUtc = DateTimeOffset.MinValue;
        private static DateTimeOffset refreshAfterUtc = DateTimeOffset.MinValue;
        private static bool initialized;

        internal static string GetToken(string initialToken)
        {
            lock (SyncRoot)
            {
                if (!initialized)
                {
                    Initialize(initialToken);
                    initialized = true;
                }

                var now = DateTimeOffset.UtcNow;
                if (!String.IsNullOrWhiteSpace(currentToken) &&
                    !String.Equals(currentToken, lastRejectedToken, StringComparison.Ordinal) &&
                    now < refreshAfterUtc && now < expiresUtc)
                {
                    return currentToken;
                }

                RefreshToken();
                return currentToken;
            }
        }

        /// <summary>Invalidate only the token actually rejected; preserve a newer token.</summary>
        internal static void InvalidateToken(string rejectedToken)
        {
            if (String.IsNullOrWhiteSpace(rejectedToken)) return;
            lock (SyncRoot)
            {
                if (String.Equals(currentToken, rejectedToken, StringComparison.Ordinal))
                {
                    lastRejectedToken = rejectedToken;
                    currentToken = null;
                    expiresUtc = DateTimeOffset.MinValue;
                    refreshAfterUtc = DateTimeOffset.MinValue;
                }
            }
        }

        private static void Initialize(string initialToken)
        {
            DateTimeOffset expiration;
            if (!String.IsNullOrWhiteSpace(initialToken) &&
                TryReadExpiry(Environment.GetEnvironmentVariable(
                    "POC_AZURE_SEARCH_TOKEN_EXPIRES_ON"), out expiration) &&
                expiration > DateTimeOffset.UtcNow)
            {
                currentToken = initialToken.Trim();
                expiresUtc = expiration;
                refreshAfterUtc = expiration - RefreshBuffer;
            }
        }

        private static bool TryReadExpiry(string value, out DateTimeOffset expiryUtc)
        {
            expiryUtc = DateTimeOffset.MinValue;
            long seconds;
            if (!Int64.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out seconds))
                return false;
            try
            {
                expiryUtc = DateTimeOffset.FromUnixTimeSeconds(seconds);
                return true;
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
        }

        private static void RefreshToken()
        {
            string cliPath = Environment.GetEnvironmentVariable("POC_AZURE_CLI_PATH");
            string subscription = Environment.GetEnvironmentVariable("POC_AZURE_SUBSCRIPTION_ID");
            Guid subscriptionId;
            if (String.IsNullOrWhiteSpace(cliPath) || !Path.IsPathRooted(cliPath) ||
                !File.Exists(cliPath) || !Guid.TryParse(subscription, out subscriptionId) ||
                subscriptionId == Guid.Empty)
            {
                throw new InvalidOperationException(
                    "Azure CLI renewal configuration is missing. Start the POC using the updated startup script.");
            }

            Console.WriteLine("[Azure Auth] Acquiring access token.");
            // Windows Azure CLI may be an az.cmd launcher. PowerShell invokes it correctly.
            // The command is fixed; the executable path and subscription are passed as arguments.
            const string command = @"
$ErrorActionPreference = 'Stop'
& $env:POC_AZURE_CLI_PATH account get-access-token `
    --subscription $env:POC_AZURE_SUBSCRIPTION_ID `
    --scope 'https://search.azure.com/.default' `
    --output json `
    --only-show-errors
exit $LASTEXITCODE
";
            string powerShellPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                @"WindowsPowerShell\v1.0\powershell.exe");
            string encodedCommand = Convert.ToBase64String(Encoding.Unicode.GetBytes(command));
            var startInfo = new ProcessStartInfo
            {
                FileName = powerShellPath,
                Arguments = "-NoLogo -NoProfile -NonInteractive -EncodedCommand " + encodedCommand,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            // Do not pass the POC SQL credentials or previous bearer token to the child.
            startInfo.EnvironmentVariables.Remove("POC_SQL_CONNECTION_STRING");
            startInfo.EnvironmentVariables.Remove("HOMEV2_SQL_USER");
            startInfo.EnvironmentVariables.Remove("HOMEV2_SQL_PASSWORD");
            startInfo.EnvironmentVariables.Remove("POC_ALLOW_WRITES");
            startInfo.EnvironmentVariables.Remove("POC_APPROVED_METADATA_UPLOAD");
            startInfo.EnvironmentVariables.Remove("AZURE_SEARCH_TOKEN");
            startInfo.EnvironmentVariables.Remove("POC_AZURE_SEARCH_TOKEN_EXPIRES_ON");

            string output;
            try
            {
                using (var process = new Process { StartInfo = startInfo })
                {
                    if (!process.Start())
                        throw new InvalidOperationException("Unable to start Azure token renewal.");
                    var outputTask = process.StandardOutput.ReadToEndAsync();
                    var errorTask = process.StandardError.ReadToEndAsync();
                    if (!process.WaitForExit(30000))
                    {
                        try { process.Kill(); }
                        catch (InvalidOperationException) { }
                        catch (System.ComponentModel.Win32Exception) { }
                        throw new TimeoutException("Azure token renewal timed out.");
                    }
                    if (!Task.WaitAll(new Task[] { outputTask, errorTask }, 5000))
                        throw new TimeoutException("Azure CLI output retrieval timed out.");
                    if (process.ExitCode != 0)
                        throw new InvalidOperationException("Azure token renewal failed. Verify Azure CLI login and permissions.");
                    output = outputTask.GetAwaiter().GetResult();
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                throw new InvalidOperationException("Unable to launch Azure token renewal. Verify the Windows PowerShell installation.");
            }
            catch (AggregateException)
            {
                throw new InvalidOperationException("Unable to read Azure token renewal output.");
            }

            JObject result;
            try { result = JObject.Parse(output); }
            catch (Newtonsoft.Json.JsonException)
            {
                throw new InvalidOperationException("Azure CLI returned an invalid token response.");
            }
            string newToken = result["accessToken"]?.Type == JTokenType.String
                ? (string)result["accessToken"] : null;
            DateTimeOffset newExpiry;
            if (String.IsNullOrWhiteSpace(newToken) ||
                !TryReadExpiry(result["expires_on"]?.ToString(), out newExpiry))
                throw new InvalidOperationException("Azure CLI returned incomplete token information. Azure CLI 2.54.0 or later is required.");

            var now = DateTimeOffset.UtcNow;
            if (newExpiry <= now.AddSeconds(30))
                throw new InvalidOperationException("Azure CLI returned an expired or expiring token.");
            newToken = newToken.Trim();
            if (String.Equals(newToken, lastRejectedToken, StringComparison.Ordinal))
                throw new InvalidOperationException("Azure CLI returned the previously rejected token. Azure authentication requires investigation.");

            currentToken = newToken;
            expiresUtc = newExpiry;
            lastRejectedToken = null;
            refreshAfterUtc = expiresUtc - RefreshBuffer;
            // CLI can return a cached token inside the five-minute refresh window.
            if (refreshAfterUtc <= now)
            {
                refreshAfterUtc = now.AddSeconds(30);
                if (refreshAfterUtc > expiresUtc.AddSeconds(-15))
                    refreshAfterUtc = expiresUtc.AddSeconds(-15);
            }
            Console.WriteLine("[Azure Auth] Token acquired. Expires UTC: " +
                expiresUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        }
    }
}
