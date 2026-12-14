#Requires -Version 5.1
<#
.SYNOPSIS
    Builds the patched net47 solution, runs offline C# contracts, and optionally
    runs read-only live integration checks using the current environment.
.DESCRIPTION
    Run from the solution folder (or anywhere; paths are anchored to PSScriptRoot).
    Never calls setup, seed, DELETE, or SQL mutation. Live tests need the approved
    staging SQL connection, test IDs and unexpired Entra token already configured.
    Runs positive-control and fuzzy recovery assertions when the science corpus is populated.
    Optional -ExpectedIdsPath accepts independent, per-query/per-engine expected ID sets.
    Empty positive-control sets are INCONCLUSIVE, not a successful fuzzy test.
#>
[CmdletBinding()]
param([switch]$Live, [string]$ExpectedIdsPath)
$ErrorActionPreference = 'Stop'
if ($ExpectedIdsPath -and -not $Live) { throw '-ExpectedIdsPath requires -Live.' }
$expected = @{}
if ($ExpectedIdsPath) {
    $labels = @(Get-Content -LiteralPath $ExpectedIdsPath -Raw | ConvertFrom-Json)
    if ($labels.Count -eq 0) { throw 'Expected-ID file must contain at least one labelled case.' }
    foreach ($label in $labels) {
        if ($null -eq $label -or [string]::IsNullOrWhiteSpace([string]$label.Query) -or
            $label.Engine -cnotin @('A','B','C') -or $null -eq $label.ExpectedIds -or
            $label.ExpectedIds -isnot [array]) { throw 'Expected-ID entries require Query, Engine and an ExpectedIds array (empty array allowed).' }
        $ids = @($label.ExpectedIds | ForEach-Object {
            $id = [guid]::Empty
            if (-not [guid]::TryParseExact([string]$_, 'D', [ref]$id)) { throw 'ExpectedIds must be canonical GUIDs.' }
            $id.ToString('D')
        })
        if (@($ids | Sort-Object -Unique).Count -ne $ids.Count) { throw 'Duplicate expected IDs.' }
        $key = $label.Query + '|' + $label.Engine
        if ($expected.ContainsKey($key)) { throw 'Duplicate labelled query/engine.' }
        $expected[$key] = ($ids | Sort-Object) -join ','
    }
}
Push-Location $PSScriptRoot
try {
    & dotnet build .\HomeV2.SearchComparison.sln -c Debug -t:Rebuild
    if ($LASTEXITCODE -ne 0) { throw 'Build failed. Stop before live testing.' }
    $tests = (Resolve-Path '.\tests\HomeV2.Search.Tests\bin\Debug\net47\HomeV2.Search.Tests.exe').Path
    & $tests
    if ($LASTEXITCODE -ne 0) { throw 'Offline contract tests failed.' }
    if (-not $Live) { Write-Host 'PASS: Windows build and offline C# contracts only.'; return }
    $exe = (Resolve-Path '.\src\HomeV2.Search.Host\bin\Debug\net47\HomeV2.Search.Host.exe').Path
    & $exe verify
    if ($LASTEXITCODE -ne 0) { throw 'Live corpus verification failed. No search comparisons run.' }
    $cases = @(
        @{ Query='maths grade 7'; Grade='7'; Tokens=@('maths') },
        @{ Query='7 maths'; Grade='7'; Tokens=@('maths') },
        @{ Query='sec maths tb 7'; Grade='7'; Tokens=@('sec','maths','tb') },
        @{ Query='science 6'; Grade='6'; Tokens=@('science') },
        @{ Query='scince 6'; Grade='6'; Tokens=@('scince') },
        @{ Query='sceince 6'; Grade='6'; Tokens=@('sceince') },
        @{ Query='maths 4e'; Grade=$null; Tokens=@('maths','4e') },
        @{ Query='maths 4th edition'; Grade=$null; Tokens=@('maths','4e') },
        @{ Query='zzzzxyz'; Grade=$null; Tokens=@('zzzzxyz') }
    )
    $observations = @{}
    $strategies = @{}
    $summary = @()
    foreach ($case in $cases) {
        $raw = (& $exe compare $case.Query | Out-String)
        $code = $LASTEXITCODE
        if ($code -ne 0) { throw "Compare failed: $($case.Query) (exit $code). Inspect the direct compare output." }
        # CLI includes the verification line before the JSON object.
        $start = $raw.IndexOf('{')
        if ($start -lt 0) { throw 'Comparison JSON is missing.' }
        $result = $raw.Substring($start) | ConvertFrom-Json
        if ($result.Plan.Invalid -or $result.Plan.RequestedGrade -cne $case.Grade -or
            ($result.Plan.Tokens -join '|') -cne ($case.Tokens -join '|')) { throw "Unexpected query plan: $($case.Query)" }
        $outcomes = @($result.Outcomes)
        if ($outcomes.Count -ne 3 -or (@($outcomes.Engine | Sort-Object) -join ',') -cne 'A,B,C') { throw 'Missing/duplicate engine results.' }
        foreach ($o in $outcomes) {
            if ($null -ne $o.Error -or $null -eq $o.Hits) { throw "Engine $($o.Engine) failed: $($case.Query)" }
            $ids = @($o.Hits | ForEach-Object { $_.Id })
            if (@($ids | Sort-Object -Unique).Count -ne $ids.Count) { throw 'Duplicate result IDs.' }
            if ($o.Engine -ne 'A' -and $ids.Count -gt $result.Plan.CandidateCount) { throw 'Hit count exceeds candidate scope.' }
            if ($case.Query -eq 'zzzzxyz' -and $ids.Count -ne 0) { throw 'Unexpected nonsense-query hit; review matching metadata.' }
            $key = $case.Query + '|' + $o.Engine
            $observations[$key] = ($ids | Sort-Object) -join ','
            $strategies[$key] = [string]$o.Strategy
            $summary += [pscustomobject]@{ Query=$case.Query; Engine=$o.Engine; Hits=$ids.Count; Grade=$result.Plan.RequestedGrade; Candidates=$result.Plan.CandidateCount; NativeMs=$o.Milliseconds; Strategy=$o.Strategy }
        }
        Write-Host "PASS: query plan and engine response checks — $($case.Query)"
    }
    foreach ($engine in @('B','C')) {
        if ($observations['maths grade 7|' + $engine] -cne $observations['7 maths|' + $engine]) { throw "Word order changes result set in engine $engine." }
        if ($observations['maths 4e|' + $engine] -cne $observations['maths 4th edition|' + $engine]) { throw "Edition alias changes result set in engine $engine." }
    }
    $summary | Format-Table Query,Engine,Hits,Grade,Candidates,NativeMs -AutoSize
    Write-Host 'PASS: live structural checks and B/C result-set equivalence.'
    # A zero-result correct-spelling case cannot prove spelling recovery.
    $science = $observations['science 6|C']
    if ([string]::IsNullOrWhiteSpace($science)) {
        throw 'INCONCLUSIVE: Azure correct-spelling positive control science 6 has no hits. Review approved grade/subject metadata before claiming fuzzy recovery.'
    }
    foreach ($typo in @('scince 6','sceince 6')) {
        $key = $typo + '|C'
        if ($observations[$key] -cne $science) {
            throw "FAIL: Azure spelling recovery for $typo differs from science 6. Inspect the actual result IDs and grade constraints."
        }
        if ($strategies[$key] -notmatch 'controlled one-edit fuzzy fallback') {
            throw "INCONCLUSIVE: $typo matched the baseline, but native fuzzy fallback was not observed. Check indexed exact typo terms."
        }
    }
    Write-Host 'PASS: Azure typo and transposition recovered the same nonempty IDs as science 6 using native fuzzy fallback.'
    foreach ($key in $expected.Keys) {
        if (-not $observations.ContainsKey($key)) { throw "Expected-ID case is not in the live test matrix: $key" }
        if ($observations[$key] -cne $expected[$key]) { throw "FAIL: Independent expected-ID comparison for $key" }
    }
    if ($expected.Count -gt 0) { Write-Host "PASS: $($expected.Count) independently labelled query/engine checks." }
    $unlabelled = $observations.Count - $expected.Count
    if ($unlabelled -gt 0) { Write-Warning "$unlabelled query/engine observations have no independent expected IDs. Business accuracy remains unverified for them." }
    Write-Host 'PASS: live checks completed. No writes issued.'
}
finally { Pop-Location }
