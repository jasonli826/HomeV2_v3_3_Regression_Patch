#Requires -Version 5.1
<#
.SYNOPSIS
    Global v4 catalogue and shared comparison host.
.DESCRIPTION
    -DryRun previews global changes. -InitializeIndex creates schema only.
    Add -ApproveMetadataUpload -NoServe for a global first load.
    -Sync -ApproveMetadataUpload updates existing records and adds new ones.
    No IDs are used by the sync console. Configure sync.json before use.
    Web commands still require an approved test identity.
    See README.md for permissions, deployment and rollback.
#>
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
$builder = $conn = $connectionString = $dbUser = $dbPassword = $null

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
    return $subId.ToString('D')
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


function Invoke-GlobalCatalogue([string]$Mode) {
    $dir = Join-Path $PSScriptRoot 'Sync'
    if ($Configuration) { $dir = Join-Path $PSScriptRoot "src\HomeV2.Search.Sync\bin\$Configuration\net47" }
    $console = Join-Path $dir 'HomeV2.Search.Sync.exe'
    $options = Get-Content -LiteralPath (Join-Path $dir 'sync.json') -Raw | ConvertFrom-Json
    if ($options.Index -cne $globalIndex) { throw 'Incorrect global sync target.' }
    if (!(Test-Path -LiteralPath $console -PathType Leaf)) { throw "Missing $console" }
    try {
        if ($options.Authentication -ceq 'Environment') {
            $azureCliPath = (Get-Command az -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
            $subscriptionId = Get-ApprovedAzureContext
            Set-AzureSearchAuthentication $subscriptionId
            if ($Mode -ne '--setup') {
                $env:HOMEV2_SQL_USER = Get-AzKeyVaultSecret -VaultName $vaultName -Name 'dbaisearch-user' -AsPlainText -ErrorAction Stop
                $env:HOMEV2_SQL_PASSWORD = Get-AzKeyVaultSecret -VaultName $vaultName -Name 'dbaisearch-pwd' -AsPlainText -ErrorAction Stop
            }
        } elseif ($options.Authentication -cne 'ManagedIdentity') { throw 'Unknown authentication mode.' }
        if ($AllowUntrustedCertificate) { $env:HOMEV2_STAGING_CERT_EXCEPTION = 'YES' }
        Write-Host "Global catalogue $Mode | $globalIndex"
        & $console $Mode
        if ($LASTEXITCODE -ne 0) { throw "Global catalogue stopped (exit $LASTEXITCODE). Review Sync logs." }
    } finally {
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
    $subscriptionId = Get-ApprovedAzureContext
    $schoolGuid = Get-ApprovedGuid 'School ID' $SchoolId
    $userGuid = Get-ApprovedGuid 'User ID' $UserId
    Write-Host "Using the selected test account."

    $dbUser = Get-AzKeyVaultSecret -VaultName $vaultName -Name 'dbaisearch-user' -AsPlainText -ErrorAction Stop
    $dbPassword = Get-AzKeyVaultSecret -VaultName $vaultName -Name 'dbaisearch-pwd' -AsPlainText -ErrorAction Stop
    if ([string]::IsNullOrWhiteSpace($dbUser) -or [string]::IsNullOrEmpty($dbPassword)) { throw 'Missing SQL credentials.' }
    $builder = New-Object System.Data.SqlClient.SqlConnectionStringBuilder
    $builder['Data Source'] = $sqlServer
    $builder['Initial Catalog'] = $database
    $builder['Integrated Security'] = $false
    $builder.set_UserID([string]$dbUser)
    $builder.set_Password([string]$dbPassword)
    $builder['Encrypt'] = $true
    $builder['TrustServerCertificate'] = $AllowUntrustedCertificate.IsPresent
    $builder['Persist Security Info'] = $false
    $builder['ApplicationIntent'] = 'ReadOnly'
    $builder['Connect Timeout'] = $sqlConnectionTimeoutSeconds
    $connectionString = $builder.get_ConnectionString()
    if ($AllowUntrustedCertificate) {
        Write-Warning 'Staging certificate exception requested. SQL encryption stays enabled.'
        $env:POC_ALLOW_UNTRUSTED_CERTIFICATE = 'YES'
    }
    $conn = New-Object System.Data.SqlClient.SqlConnection
    try {
        $conn.ConnectionString = $connectionString
        $conn.Open()
        Write-Host 'PASS: SQL connection successful.' -ForegroundColor Green
    } finally { $conn.Dispose(); $conn = $null }
    $builder.Clear()
    $builder = $dbUser = $dbPassword = $null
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
    Set-AzureSearchAuthentication $subscriptionId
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
        $dbUser = $dbPassword = $connectionString = $null
        if ($null -ne $conn) { $conn.Dispose() }
        if ($null -ne $builder) { $builder.Clear() }
    } finally {
        if ($locationPushed) { Pop-Location }
    }
}
