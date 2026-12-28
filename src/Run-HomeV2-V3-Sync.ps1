#Requires -Version 5.1
<#
.SYNOPSIS
    Run pre-Global HomeV2 v3 regional Sync on the staging VM.
.DESCRIPTION
    Place beside the v3 executable and sync.json. Configure Authentication as
    Environment and the original approved IDs for each selected region.
    Azure CLI uses the Windows user's login. Az.Accounts and Az.KeyVault use VM identity.
    Use an existing regional index. Review dry-run counts before enabling AllowUpload.
    ALL runs SG and US sequentially. Each region can succeed or fail independently.
.EXAMPLE
    .\Run-HomeV2-V3-Sync.ps1 -Region SG -Mode DryRun
.EXAMPLE
    .\Run-HomeV2-V3-Sync.ps1 -Region US -Mode Sync
.EXAMPLE
    powershell.exe -NoProfile -NonInteractive -File "D:\Application\HomeV2Sync\Run-HomeV2-V3-Sync.ps1" -Region ALL -Mode DryRun
#>
[CmdletBinding()]
param([ValidateSet('DryRun','Sync')][string]$Mode = 'DryRun', [ValidateSet('SG','US','ALL')][string]$Region = 'SG')
$ErrorActionPreference = 'Stop'
$Region = $Region.ToUpperInvariant()
$logs = Join-Path $PSScriptRoot 'Logs'
$log = Join-Path $logs ("Scheduled-V3-$Region-" + [DateTime]::UtcNow.ToString('yyyyMMdd') + '.log')
function Write-RunLog([string]$Message) {
    $line = [DateTime]::UtcNow.ToString('o') + " [$PID] " + $Message
    Add-Content -LiteralPath $log -Value $line -Encoding UTF8
    Write-Host $line
}
$code = 1
$proc = $null
$child = $null
$stage = 'Check write access to Logs'
try {
    [void][IO.Directory]::CreateDirectory($logs)
    Write-RunLog "Starting $Region $Mode"
    $stage = 'Check HomeV2.Search.Sync.exe and sync.json in the script folder'
    $exe = Join-Path $PSScriptRoot 'HomeV2.Search.Sync.exe'
    if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw 'Missing executable' }
    $cfg = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'sync.json') -Raw | ConvertFrom-Json
    $stage = 'Set Authentication to Environment in sync.json'
    if ($cfg.Authentication -cne 'Environment') { throw 'Wrong identity mode' }
    $targets = @{ SG = 'homev2-library-compare-poc-v3'; US = 'homev2-library-compare-poc-us-v3' }
    $names = if ($Region -eq 'ALL') { 'SG','US' } else { $Region }
    foreach ($r in $names) {
        $p = $cfg.$r
        $stage = "Check $r v3 index and original SchoolId and UserId in sync.json"
        if ($p.Index -cne $targets[$r] -or [guid]$p.SchoolId -eq [guid]::Empty -or [guid]$p.UserId -eq [guid]::Empty) { throw 'Incorrect regional configuration' }
        if ($Mode -eq 'Sync') {
            $stage = "Enable $r AllowUpload only after reviewing DryRun"
            if ($p.AllowUpload -isnot [bool] -or !$p.AllowUpload) { throw 'Upload disabled' }
        }
    }
    $arg = if ($Mode -eq 'Sync') { "--region $Region --sync" } else { "--region $Region --dry-run" }
    $stage = 'Check Azure CLI installation for this Windows user'
    $cli = (Get-Command az -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $sub = 'MCE AzureSub01'
    $stage = 'Check az login for this Windows user and subscription MCE AzureSub01'
    $raw = @(& $cli account show --subscription $sub --only-show-errors --output json 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'CLI account unavailable' }
    $account = ($raw -join [Environment]::NewLine) | ConvertFrom-Json
    if ($account.name -ne $sub -or $account.state -ne 'Enabled' -or $account.user.type -ne 'user' -or
        !([guid]$account.id) -or !([guid]$account.tenantId)) { throw 'Wrong CLI account' }
    $stage = 'Search token unavailable or expiring. Renew az login as the task user'
    $raw = @(& $cli account get-access-token --subscription $account.id --scope 'https://search.azure.com/.default' --output json --only-show-errors 2>$null)
    if ($LASTEXITCODE -ne 0) { throw 'No token' }
    $token = ($raw -join [Environment]::NewLine) | ConvertFrom-Json
    $raw = $null
    if ([string]::IsNullOrWhiteSpace($token.accessToken) -or
        [long]$token.expires_on -le ([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() + 300)) { throw 'Invalid token' }
    Write-RunLog 'Search token ready via Azure CLI'
    $stage = 'Check Az.Accounts and VM system identity access to the subscription'
    Disable-AzContextAutosave -Scope Process | Out-Null
    $ctx = (Connect-AzAccount -Identity -Subscription $account.id -Scope Process -ErrorAction Stop).Context
    if (!$ctx -or $ctx.Subscription.Id -ne $account.id -or $ctx.Tenant.Id -ne $account.tenantId) {
        throw 'Identity context mismatch'
    }
    $stage = 'Check Az.KeyVault and VM identity Get access to both SQL secrets in kv-serveraccess'
    $user = Get-AzKeyVaultSecret -VaultName 'kv-serveraccess' -Name 'dbaisearch-user' -AsPlainText -DefaultProfile $ctx -ErrorAction Stop
    $pwdValue = Get-AzKeyVaultSecret -VaultName 'kv-serveraccess' -Name 'dbaisearch-pwd' -AsPlainText -DefaultProfile $ctx -ErrorAction Stop
    if ([string]::IsNullOrWhiteSpace($user) -or [string]::IsNullOrEmpty($pwdValue)) { throw 'Empty secret' }
    Write-RunLog 'SQL credentials ready via VM identity'
    $stage = 'Check executable permissions and dependencies'
    $proc = New-Object System.Diagnostics.Process
    $info = $proc.StartInfo
    $info.FileName = $exe
    $info.WorkingDirectory = $PSScriptRoot
    $info.Arguments = $arg
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.CreateNoWindow = $true
    # Credentials are supplied only to Sync. Do not forward them to CLI subprocesses.
    $child = $info.EnvironmentVariables
    foreach ($name in 'POC_AZURE_CLI_PATH','POC_AZURE_SUBSCRIPTION_ID','POC_AZURE_SEARCH_TOKEN_EXPIRES_ON','HOMEV2_STAGING_CERT_EXCEPTION','POC_SQL_CONNECTION_STRING') {
        $child.Remove($name)
    }
    $child['HOMEV2_SQL_USER'] = $user
    $child['HOMEV2_SQL_PASSWORD'] = $pwdValue
    $child['AZURE_SEARCH_TOKEN'] = $token.accessToken
    if (!$proc.Start()) { throw 'Launch failed' }
    $stdout = $proc.StandardOutput.ReadToEndAsync()
    $stderr = $proc.StandardError.ReadToEndAsync()
    $proc.WaitForExit()
    $stage = 'Check log write access and regional log before retrying'
    $output = $stdout.Result + [Environment]::NewLine + $stderr.Result
    foreach ($line in ($output -split '\r?\n')) {
        if ($line.Trim()) {
            $safe = $line.Replace($token.accessToken,'[hidden]').Replace($pwdValue,'[hidden]').Replace($user,'[hidden]')
            Write-RunLog $safe
        }
    }
    Write-RunLog "Finished $Mode Exit=$($proc.ExitCode)"
    $code = $proc.ExitCode
} catch {
    $msg = "FAILED $stage ($($_.Exception.GetType().Name))"
    [Console]::Error.WriteLine($msg)
    try { Write-RunLog $msg } catch { [Console]::Error.WriteLine("Cannot write $log") }
} finally {
    if ($null -ne $child) {
        foreach ($key in 'HOMEV2_SQL_USER','HOMEV2_SQL_PASSWORD','AZURE_SEARCH_TOKEN') { $child.Remove($key) }
    }
    $user = $pwdValue = $raw = $token = $output = $line = $null
    if ($null -ne $proc) { $proc.Dispose() }
}
exit $code
