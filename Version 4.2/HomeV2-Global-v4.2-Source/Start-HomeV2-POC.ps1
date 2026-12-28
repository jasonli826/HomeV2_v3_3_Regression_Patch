<#
.SYNOPSIS
    Preview, load or synchronize the HomeV2 Global v4.2 catalogue,
    verify an approved user's library or start the comparison website.

.DESCRIPTION
    Run from the folder containing Start-HomeV2-POC.ps1.
    The global catalogue uses one index, homev2-library-compare-poc-global-v4.
    The Sync console pushes SQL metadata directly to Azure AI Search.
    Catalogue operations need no region, school ID or user ID.
    Host checks and web searches still use SQL permissions for one test user.

    QUICK START FOR STAGING
    1. Open Windows PowerShell and change to the deployment directory.
       Set-Location 'D:\Application\HomeV2POC_Global'
    2. Check the deployed configuration without displaying credentials.
       Get-Content .\Sync\sync.json -Raw | ConvertFrom-Json | Select-Object Authentication,Index,AllowCreate,AllowUpload
    3. For manual Environment mode or the web host, sign in if needed.
       Connect-AzAccount -Subscription 'MCE AzureSub01'
       az login
       az account set --subscription "MCE AzureSub01"
    4. Start with a read-only preview. Review the index and document counts.
       .\Start-HomeV2-POC.ps1 -DryRun
    5. Choose the relevant example below. Do not run every example in order.

    FIRST LOAD
    Confirm the staging catalogue procedure, SQL permissions, approved
    metadata, private connectivity and Search capacity. See README.md.
    Start with AllowCreate and AllowUpload set to false in Sync\sync.json.
    After reviewing the preview, enable both for an approved initial load.
       .\Start-HomeV2-POC.ps1 -InitializeIndex -ApproveMetadataUpload -NoServe
    Restore AllowCreate to false. Leave AllowUpload enabled only when
    authorized for ongoing sync. Preview again to confirm the result.
       .\Start-HomeV2-POC.ps1 -DryRun

    ROUTINE UPDATES
    Preview first. Review new, changed and Azure-only records.
       .\Start-HomeV2-POC.ps1 -DryRun
    With AllowUpload enabled and the changes approved, run the update.
       .\Start-HomeV2-POC.ps1 -Sync -ApproveMetadataUpload
    Review Sync\Logs and repeat the preview. Investigate Azure-only rows
    before retrying. The console does not delete documents automatically.

.PARAMETER DryRun
    Preview global changes without writing to Azure Search or serving the site.
    Select only one of DryRun, InitializeIndex and Sync.

.PARAMETER Sync
    Add missing documents and replace changed documents in the existing
    global index. Requires ApproveMetadataUpload and AllowUpload set to true.
    Exits after synchronization.

.PARAMETER SchoolId
    Approved school GUID for host checks and web searches. Defaults to
    POC_SCHOOL_ID or prompts when missing. Supply both IDs together.

.PARAMETER UserId
    Approved user GUID for the selected school. Defaults to POC_USER_ID
    or prompts when missing. The host validates the pair against SQL.

.PARAMETER InitializeIndex
    Create missing global Search resources. Requires AllowCreate set to true.
    Used alone, creates the schema and synonym map and exits without loading
    data. Add ApproveMetadataUpload for the first load. Use Sync later for
    changes to existing records.

.PARAMETER ApproveMetadataUpload
    Authorize document uploads with InitializeIndex or Sync for this run.
    Also requires AllowUpload set to true in the active sync.json.

.PARAMETER FastStart
    Skip standalone SQL inspection and verification. The host still checks
    authorized documents when serving. Use only for web startup.

.PARAMETER AllowUntrustedCertificate
    Use only for an approved staging SQL certificate exception. SQL traffic
    remains encrypted, but server certificate validation is bypassed.
    This switch does not grant Key Vault access or resolve HTTP 403 errors.

.PARAMETER Configuration
    Select Debug or Release when running from a built source tree.
    Uses src\HomeV2.Search.Host\bin\<Configuration>\net47 and
    src\HomeV2.Search.Sync\bin\<Configuration>\net47 as applicable.
    Check sync.json in the Sync build output. Omit for deployed binaries.

.PARAMETER CheckOnly
    Inspect the selected user's SQL metadata and run Azure preflight.
    Exit without comparing documents or starting the website.

.PARAMETER VerifyOnly
    Check the selected user's authorized SQL documents against Azure.
    Exit without starting the website. This checks one user's access scope.

.PARAMETER NoServe
    Use with InitializeIndex and ApproveMetadataUpload to finish the first
    load without prompting for test IDs or starting the website.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -DryRun

    Preview the global catalogue. No school or user ID is required.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -DryRun -AllowUntrustedCertificate

    Preview on staging when the SQL certificate exception is approved.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -InitializeIndex

    Create missing resources only. Skip this separate step when using
    the combined first load below.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -InitializeIndex -ApproveMetadataUpload -NoServe

    Create missing resources and upload the approved global catalogue.
    Exit without starting the web host.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -InitializeIndex -ApproveMetadataUpload

    Load the approved catalogue, then verify and start the website
    using an approved school and user.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -Sync -ApproveMetadataUpload

    Update an existing global index and exit. No web host is started.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -Sync -ApproveMetadataUpload -AllowUntrustedCertificate

    Run an approved update with the staging SQL certificate exception.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -CheckOnly

    Check SQL and Azure connectivity for the test account.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -VerifyOnly

    Verify the test account's authorized documents without serving.

.EXAMPLE
    .\Start-HomeV2-POC.ps1

    Run normal verification and start the deployed website.
    Enter the approved school and user GUIDs when prompted.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -SchoolId $env:POC_SCHOOL_ID -UserId $env:POC_USER_ID

    Start with both approved GUIDs already set in the current shell.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -FastStart

    Start the deployed website with host-level verification.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -FastStart -AllowUntrustedCertificate

    Start the website with the approved staging SQL certificate exception.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -Configuration Debug

    Start the Debug host from the solution directory.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -Configuration Release -DryRun

    Preview using the Release Sync build and its output sync.json.

.EXAMPLE
    .\Start-HomeV2-POC.ps1 -Configuration Release -FastStart

    Start the Release host from the solution directory.

.NOTES
    HomeV2 Global v4.2 | Windows PowerShell 5.1 | .NET Framework 4.7
    Deploy this script beside HomeV2.Search.Host.exe with Web and Sync
    subfolders. Sync contains HomeV2.Search.Sync.exe and sync.json.

    Authentication in sync.json defaults to ManagedIdentity for the VM.
    Set Authentication to Environment for interactive Sync with Azure
    PowerShell and Azure CLI. Both the Environment path and the web host
    need Az.Accounts, Az.KeyVault supporting -AsPlainText, Azure CLI 2.54.0
    or later, and matching subscription and tenant contexts. The PowerShell
    account needs permission to read the SQL secrets in kv-serveraccess.
    Environment mode checks SQL before requesting the Search token for
    catalogue operations that need SQL. Schema-only setup skips SQL.

    Open http://localhost:8765/ after startup succeeds. Keep PowerShell
    open and press Ctrl+C to stop before switching test accounts.

    Display the examples or full instructions from PowerShell.
    Get-Help .\Start-HomeV2-POC.ps1 -Examples
    Get-Help .\Start-HomeV2-POC.ps1 -Full
#>

#Requires -Version 5.1

[CmdletBinding()]
param(
    [switch]$DryRun,
    [switch]$Sync,
    [string]$SchoolId = $env:POC_SCHOOL_ID,
    [string]$UserId = $env:POC_USER_ID,
    [switch]$InitializeIndex,
    [switch]$ApproveMetadataUpload,
    [switch]$FastStart,
    [switch]$AllowUntrustedCertificate,
    [ValidateSet('Debug','Release')][string]$Configuration,
    [switch]$CheckOnly,
    [switch]$VerifyOnly,
    [switch]$NoServe
)
$ErrorActionPreference = 'Stop'
$vaultName = 'kv-serveraccess'
$sqlServer = 'MYMCORPDB701.mceducation.azure,62020'
$database = 'SchoolDNA60'
$subscription = 'MCE AzureSub01'
$searchScope = 'https://search.azure.com/.default'
$applicationUrl = 'http://localhost:8765/'
$minimumAzureCliVersion = [Version]'2.54.0'
$minimumTokenLifetimeSeconds = 30
$sqlConnectionTimeoutSeconds = 15
$verificationMaxAttempts = 6
$verificationRetrySeconds = 5
$verificationTimeoutSeconds = 600

$globalIndex = 'homev2-library-compare-poc-global-v4'
$expectedTarget = "POC target: GLOBAL | $globalIndex"
$original = @{}
foreach ($key in 'HOMEV2_SQL_USER','HOMEV2_SQL_PASSWORD','HOMEV2_STAGING_CERT_EXCEPTION','POC_SQL_CONNECTION_STRING','AZURE_SEARCH_TOKEN','POC_ALLOW_UNTRUSTED_CERTIFICATE','POC_AZURE_CLI_PATH','POC_AZURE_SUBSCRIPTION_ID','POC_AZURE_SEARCH_TOKEN_EXPIRES_ON','POC_SCHOOL_ID','POC_USER_ID','POC_SEARCH_REGION','POC_APPROVED_SQL_SERVER','POC_APPROVED_STAGING_READ') {
    $original[$key] = [Environment]::GetEnvironmentVariable($key,'Process')
}
$locationPushed = $false
$connectionString = $null

function Clear-PocWriteApprovals {
    Remove-Item Env:POC_ALLOW_WRITES,Env:POC_APPROVED_METADATA_UPLOAD -ErrorAction SilentlyContinue
}

function Clear-PocEnvironment {
    Clear-PocWriteApprovals
    foreach ($key in 'HOMEV2_SQL_USER','HOMEV2_SQL_PASSWORD','HOMEV2_STAGING_CERT_EXCEPTION','POC_SQL_CONNECTION_STRING','AZURE_SEARCH_TOKEN','POC_ALLOW_UNTRUSTED_CERTIFICATE',
        'POC_APPROVED_SQL_SERVER','POC_APPROVED_STAGING_READ','POC_AZURE_CLI_PATH',
        'POC_AZURE_SUBSCRIPTION_ID','POC_AZURE_SEARCH_TOKEN_EXPIRES_ON','POC_SCHOOL_ID','POC_USER_ID','POC_SEARCH_REGION') {
        Remove-Item "Env:$key" -ErrorAction SilentlyContinue
    }
}

function Get-ApprovedGuid([string]$Name,[string]$Value) {
    if ([string]::IsNullOrWhiteSpace($Value)) { $Value = Read-Host "Enter approved POC $Name" }
    $id = [Guid]::Empty
    if (-not [Guid]::TryParse($Value,[ref]$id) -or $id -eq [Guid]::Empty) { throw "Invalid $Name." }
    return $id.ToString('D')
}

function Invoke-PocCommand {
    param([ValidateSet('inspect-sql','preflight','serve')][string]$Command)
    Write-Host "Running $Command ..." -ForegroundColor Cyan
    if ($Command -eq 'preflight') {
        $lines = @(& $exe preflight)
        $code = $LASTEXITCODE
        $lines | ForEach-Object { Write-Host $_ }
        $targets = @($lines | Where-Object { $_ -clike 'POC target:*' })
        if ($code -eq 0 -and ($targets.Count -ne 1 -or $targets[0] -cne $expectedTarget)) {
            throw "Missing or incorrect host target. Expected '$expectedTarget'. Deploy the matching global host."
        }
    } else {
        & $exe $Command
        $code = $LASTEXITCODE
    }
    if ($code -ne 0) { throw "POC command '$Command' failed (exit $code)." }
}

function Get-ApprovedAzureContext {
    $versionOutput = @(& $azureCliPath version --output json --only-show-errors)
    if ($LASTEXITCODE -ne 0 -or !$versionOutput.Count) { throw 'Unable to read Azure CLI version.' }
    $v = ConvertFrom-Json -InputObject ($versionOutput -join [Environment]::NewLine)
    $installed = [Version]'0.0'
    if (-not [Version]::TryParse([string]$v.'azure-cli',[ref]$installed) -or $installed -lt $minimumAzureCliVersion) {
        throw "Azure CLI $minimumAzureCliVersion or later is required."
    }
    $ctx = Get-AzContext -ErrorAction Stop
    if (!$ctx.Account -or !$ctx.Subscription -or !$ctx.Tenant) { throw 'Sign in using Connect-AzAccount first.' }
    $raw = @(& $azureCliPath account show --subscription $subscription --output json --only-show-errors)
    if ($LASTEXITCODE -ne 0 -or !$raw.Count) { throw 'Check Azure CLI login and subscription access.' }
    $acct = ConvertFrom-Json -InputObject ($raw -join [Environment]::NewLine)
    $subId = [Guid]::Empty
    $tenantId = [Guid]::Empty
    if (-not [Guid]::TryParse([string]$acct.id,[ref]$subId) -or $subId -eq [Guid]::Empty -or
        -not [Guid]::TryParse([string]$acct.tenantId,[ref]$tenantId) -or $tenantId -eq [Guid]::Empty -or
        $acct.state -ne 'Enabled' -or $acct.name -ne $subscription) { throw 'Unexpected or disabled Azure subscription.' }
    if ([string]$ctx.Subscription.Id -ne $subId.ToString('D') -or [string]$ctx.Tenant.Id -ne $tenantId.ToString('D')) {
        throw 'Azure PowerShell and Azure CLI must use the same approved subscription and tenant.'
    }
    Write-Host "PASS: Azure subscription and tenant match. PowerShell account $($ctx.Account.Id), CLI account $($acct.user.name)."
    return [PSCustomObject]@{ SubscriptionId=$subId.ToString('D'); Profile=$ctx }
}

function Set-AzureSearchAuthentication([string]$SubscriptionId) {
    $env:POC_AZURE_CLI_PATH = $azureCliPath
    $env:POC_AZURE_SUBSCRIPTION_ID = $SubscriptionId
    try {
        $raw = @(& $azureCliPath account get-access-token --subscription $SubscriptionId --scope $searchScope --output json --only-show-errors)
        if ($LASTEXITCODE -ne 0 -or !$raw.Count) { throw 'Azure Search token retrieval failed.' }
        try { $info = ConvertFrom-Json -InputObject ($raw -join [Environment]::NewLine) }
        catch { throw 'Invalid token response. Output suppressed.' }
        $seconds = [long]0
        if ([string]::IsNullOrWhiteSpace([string]$info.accessToken) -or
            -not [long]::TryParse([string]$info.expires_on,[Globalization.NumberStyles]::Integer,[Globalization.CultureInfo]::InvariantCulture,[ref]$seconds)) {
            throw 'Missing token or expires_on value.'
        }
        $expiry = [DateTimeOffset]::FromUnixTimeSeconds($seconds)
        if ($expiry -le [DateTimeOffset]::UtcNow.AddSeconds($minimumTokenLifetimeSeconds)) { throw 'Expired or expiring token.' }
        $env:AZURE_SEARCH_TOKEN = ([string]$info.accessToken).Trim()
        $env:POC_AZURE_SEARCH_TOKEN_EXPIRES_ON = $seconds.ToString([Globalization.CultureInfo]::InvariantCulture)
        Write-Host "Token expires UTC $expiry."
    } finally { $raw = $info = $null }
}

function Invoke-PocVerificationAttempt {
    $process = New-Object System.Diagnostics.Process
    $started = $false
    try {
        $start = New-Object System.Diagnostics.ProcessStartInfo
        $start.FileName = $exe
        $start.Arguments = 'verify'
        $start.WorkingDirectory = Split-Path -Parent $exe
        $start.UseShellExecute = $false
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.CreateNoWindow = $true
        $process.StartInfo = $start
        $started = $process.Start()
        if (!$started) { throw 'Failed to start verification.' }
        $stdout = $process.StandardOutput.ReadToEndAsync()
        $stderr = $process.StandardError.ReadToEndAsync()
        if (!$process.WaitForExit([int]($verificationTimeoutSeconds * 1000))) {
            throw "Verification timed out after $verificationTimeoutSeconds seconds."
        }
        $tasks = [System.Threading.Tasks.Task[]]@($stdout,$stderr)
        if (![System.Threading.Tasks.Task]::WaitAll($tasks,5000)) { throw 'Verification output timed out.' }
        $outText = $stdout.GetAwaiter().GetResult()
        $errText = $stderr.GetAwaiter().GetResult()
        if ($outText) { Write-Host $outText.Trim() }
        return [PSCustomObject]@{ExitCode=$process.ExitCode; ErrorText=$errText.Trim()}
    } finally {
        try {
            if ($started -and !$process.HasExited) {
                try {
                    $process.Kill()
                    if (!$process.WaitForExit(5000)) { Write-Warning 'Verification process did not terminate in time.' }
                } catch [System.InvalidOperationException] { if (!$process.HasExited) { throw } }
            }
        } finally { $process.Dispose() }
    }
}

function Invoke-PocMetadataVerification([switch]$AllowIndexingDelay) {
    $mismatch = 'FAILED: Authorized documents missing or outdated. Run global sync and retry.'
    $attempts = 1
    if ($AllowIndexingDelay) { $attempts = $verificationMaxAttempts }
    for ($attempt=1; $attempt -le $attempts; $attempt++) {
        Write-Host "Verifying SQL and Azure ($attempt/$attempts)..." -ForegroundColor Cyan
        $result = Invoke-PocVerificationAttempt
        if ($result.ExitCode -eq 0) {
            if ($result.ErrorText) { Write-Warning $result.ErrorText }
            Write-Host 'PASS: Authorized SQL documents match Azure.' -ForegroundColor Green
            return
        }
        if ($result.ErrorText -cne $mismatch) {
            if ($result.ErrorText) { Write-Warning $result.ErrorText }
            throw "Verification failed (exit $($result.ExitCode))."
        }
        if ($attempt -eq $attempts) {
            throw 'Azure differs from SQL. Check indexing delay, changed metadata or removed resources. No automatic replacement.'
        }
        Start-Sleep -Seconds $verificationRetrySeconds
    }
}


function Get-CheckedSqlSettings {
    param($Context, [bool]$TrustException, [switch]$ForSync)
    Add-Type -AssemblyName System.Data
    $builder = $conn = $dbUser = $dbPassword = $connectionString = $null
    try {
        Write-Host "Reading SQL credentials from $vaultName using Azure PowerShell..."
        try {
            $dbUser = Get-AzKeyVaultSecret -VaultName $vaultName -Name 'dbaisearch-user' -AsPlainText -DefaultProfile $Context -ErrorAction Stop
            $dbPassword = Get-AzKeyVaultSecret -VaultName $vaultName -Name 'dbaisearch-pwd' -AsPlainText -DefaultProfile $Context -ErrorAction Stop
        } catch {
            Write-Warning "Key Vault read failed for $($Context.Account.Id) on $vaultName. Check the selected account and secret Get permission."
            throw
        }
        if ([string]::IsNullOrWhiteSpace($dbUser) -or [string]::IsNullOrEmpty($dbPassword)) { throw 'Missing SQL credentials.' }
        Write-Host "PASS: Key Vault credentials retrieved." -ForegroundColor Green
        $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
        $builder['Data Source'] = $sqlServer
        $builder['Initial Catalog'] = $database
        $builder['Integrated Security'] = $false
        $builder.set_UserID([string]$dbUser)
        $builder.set_Password([string]$dbPassword)
        $builder['Encrypt'] = $true
        $builder['TrustServerCertificate'] = $TrustException
        $builder['Persist Security Info'] = $false
        $builder['ApplicationIntent'] = 'ReadOnly'
        $builder['Connect Timeout'] = $sqlConnectionTimeoutSeconds
        $connectionString = $builder.get_ConnectionString()
        if ($TrustException) {
            Write-Warning 'Staging certificate exception requested. SQL encryption stays enabled.'
        }
        $conn = New-Object System.Data.SqlClient.SqlConnection
        try {
            $conn.ConnectionString = $connectionString
            $conn.Open()
            Write-Host 'PASS: SQL connection successful.' -ForegroundColor Green
        } finally { $conn.Dispose(); $conn = $null }
        if ($ForSync) {
            return [PSCustomObject]@{ User=$dbUser; Password=$dbPassword }
        }
        return $connectionString
    } finally {
        if ($null -ne $builder) { $builder.Clear() }
        $dbUser = $dbPassword = $connectionString = $null
    }
}

function Invoke-GlobalCatalogue([string]$Mode) {
    $dir = Join-Path $PSScriptRoot 'Sync'
    if ($Configuration) { $dir = Join-Path $PSScriptRoot "src\HomeV2.Search.Sync\bin\$Configuration\net47" }
    $console = Join-Path $dir 'HomeV2.Search.Sync.exe'
    $options = Get-Content -LiteralPath (Join-Path $dir 'sync.json') -Raw | ConvertFrom-Json
    if ($options.Index -cne $globalIndex) { throw 'Incorrect global sync target.' }
    if (!(Test-Path -LiteralPath $console -PathType Leaf)) { throw "Missing $console" }
    Write-Host "Sync authentication $($options.Authentication) | $globalIndex"
    try {
        if ($options.Authentication -ceq 'Environment') {
            $azureCliPath = (Get-Command az -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
            $approved = Get-ApprovedAzureContext
            $credentials = $null
            if ($Mode -ne '--setup') {
                $exception = $AllowUntrustedCertificate.IsPresent -or ($true -eq $options.AllowUntrustedCertificate -and $options.AllowUntrustedCertificate -is [bool])
                $credentials = Get-CheckedSqlSettings -Context $approved.Profile -TrustException $exception -ForSync
            }
            # Expose SQL secrets only after the CLI exits.
            Set-AzureSearchAuthentication $approved.SubscriptionId
            if ($null -ne $credentials) {
                $env:HOMEV2_SQL_USER = $credentials.User
                $env:HOMEV2_SQL_PASSWORD = $credentials.Password
                $credentials = $null
            }
        } elseif ($options.Authentication -cne 'ManagedIdentity') { throw 'Unknown authentication mode.' }
        if ($AllowUntrustedCertificate) { $env:HOMEV2_STAGING_CERT_EXCEPTION = 'YES' }
        Write-Host "Global catalogue $Mode | $globalIndex"
        & $console $Mode
        if ($LASTEXITCODE -ne 0) { throw "Global catalogue stopped (exit $LASTEXITCODE). Review Sync logs." }
    } finally {
        $credentials = $null
        Clear-PocEnvironment
    }
}

try {
    Clear-PocEnvironment
    if (($Sync -and $DryRun) -or ($InitializeIndex -and ($Sync -or $DryRun))) { throw 'Choose one catalogue action.' }
    if ($Sync -and !$ApproveMetadataUpload) { throw 'Sync requires ApproveMetadataUpload.' }
    if ($ApproveMetadataUpload -and !($Sync -or $InitializeIndex)) { throw 'Choose Sync or InitializeIndex for uploads.' }
    if (($Sync -or $InitializeIndex -or $DryRun) -and ($CheckOnly -or $VerifyOnly -or $FastStart)) { throw 'Use host flags separately.' }
    if ($DryRun) { Invoke-GlobalCatalogue '--dry-run'; return }
    if ($Sync) { Invoke-GlobalCatalogue '--sync'; return }
    if ($InitializeIndex) {
        if (!$ApproveMetadataUpload) { Invoke-GlobalCatalogue '--setup'; return }
        Invoke-GlobalCatalogue '--initialize'
        if ($NoServe) { return }
    }
    if ($CheckOnly -and $VerifyOnly) { throw 'Select either CheckOnly or VerifyOnly.' }
    if ($FastStart -and ($CheckOnly -or $VerifyOnly)) { throw 'FastStart is for normal startup only.' }
    if ($NoServe -and !$ApproveMetadataUpload) { throw 'NoServe requires InitializeIndex and ApproveMetadataUpload.' }

    $explicitSchool = $PSBoundParameters.ContainsKey('SchoolId')
    $explicitTeacher = $PSBoundParameters.ContainsKey('UserId')
    if ($explicitSchool -ne $explicitTeacher) { throw 'Provide both SchoolId and UserId together or omit both.' }
    Write-Host "Expected $expectedTarget" -ForegroundColor Cyan

    $applicationDirectory = $PSScriptRoot
    if ($Configuration) { $applicationDirectory = Join-Path $PSScriptRoot "src\HomeV2.Search.Host\bin\$Configuration\net47" }
    $exePath = Join-Path $applicationDirectory 'HomeV2.Search.Host.exe'
    if (!(Test-Path -LiteralPath $exePath -PathType Leaf)) { throw "Missing executable at $exePath" }
    $exe = (Resolve-Path -LiteralPath $exePath).Path
    Push-Location -LiteralPath $applicationDirectory
    $locationPushed = $true
    Add-Type -AssemblyName System.Data
    Get-Command Get-AzContext -ErrorAction Stop | Out-Null
    $vaultCommand = Get-Command Get-AzKeyVaultSecret -ErrorAction Stop
    if (!$vaultCommand.Parameters.ContainsKey('AsPlainText')) { throw 'Az.KeyVault must support -AsPlainText.' }
    $azureCliPath = (Get-Command az -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    if (!$azureCliPath) { throw 'Azure CLI executable unavailable.' }
    $approved = Get-ApprovedAzureContext
    $schoolGuid = Get-ApprovedGuid 'School ID' $SchoolId
    $userGuid = Get-ApprovedGuid 'User ID' $UserId
    Write-Host "Using the selected test account."

    $connectionString = Get-CheckedSqlSettings -Context $approved.Profile -TrustException $AllowUntrustedCertificate.IsPresent
    if ($AllowUntrustedCertificate) { $env:POC_ALLOW_UNTRUSTED_CERTIFICATE = 'YES' }
    $env:POC_APPROVED_SQL_SERVER = $sqlServer
    $env:POC_APPROVED_STAGING_READ = 'YES'
    $env:POC_SCHOOL_ID = $schoolGuid
    $env:POC_USER_ID = $userGuid
    if (!$FastStart) {
        try {
            $env:POC_SQL_CONNECTION_STRING = $connectionString
            Invoke-PocCommand 'inspect-sql'
        } finally { Remove-Item Env:POC_SQL_CONNECTION_STRING -ErrorAction SilentlyContinue }
    }
    Set-AzureSearchAuthentication $approved.SubscriptionId
    Invoke-PocCommand 'preflight'
    if ($CheckOnly) { Write-Host 'Read-only preflight complete. No metadata comparison performed.'; return }

    Clear-PocWriteApprovals
    $env:POC_SQL_CONNECTION_STRING = $connectionString
    $connectionString = $null
    if (!$FastStart) { Invoke-PocMetadataVerification -AllowIndexingDelay:$ApproveMetadataUpload.IsPresent }
    if ($VerifyOnly -or $NoServe) { return }
    Write-Host "Starting global search at $applicationUrl Keep this window open. Press Ctrl+C to stop."
    Invoke-PocCommand 'serve'
} finally {
    try {
        Clear-PocEnvironment
        foreach ($key in $original.Keys) { [Environment]::SetEnvironmentVariable($key,$original[$key],'Process') }
        $connectionString = $null
    } finally {
        if ($locationPushed) { Pop-Location }
    }
}
