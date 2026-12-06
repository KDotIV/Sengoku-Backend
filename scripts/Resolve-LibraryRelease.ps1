#requires -Version 7.4
param([string] $RequestedVersion, [switch] $Publish, [switch] $RequireReady)
$ErrorActionPreference = 'Stop'

function Invoke-ReleaseGitHubRequest([string] $Path) {
    if ($Path -notlike '/repos/KDotIV/Sengoku-Backend/*' -or !$env:GH_TOKEN) { throw 'A scoped GitHub release request is required.' }
    try {
        Invoke-RestMethod -Uri ('https://api.github.com' + $Path) -Headers @{
            Authorization='Bearer '+$env:GH_TOKEN; Accept='application/vnd.github+json'; 'X-GitHub-Api-Version'='2022-11-28'
        } -TimeoutSec 45 -MaximumRedirection 0
    } catch { throw "Release gate request failed: HTTP $([int]$_.Exception.Response.StatusCode); body suppressed." }
}

function Get-ReleaseCollection([string] $Path, [string] $Property, [scriptblock] $ReadGitHub) {
    $items = @()
    for ($page = 1; $page -le 10; $page++) {
        $response = & $ReadGitHub "$Path&per_page=100&page=$page"
        if ($null -eq $response.total_count -or $null -eq $response.$Property -or $response.total_count -ge 1000) { throw 'Incomplete or oversized deployment evidence.' }
        $batch = @($response.$Property)
        $items += $batch
        if ($batch.Count -lt 100) {
            if ($items.Count -ne $response.total_count) { throw 'Deployment evidence changed or was incomplete during pagination.' }
            return ,$items
        }
    }
    throw 'Deployment evidence pagination limit exceeded.'
}

function Assert-ReleaseRunIdentity($Run, [string] $SourceCommit, [string] $WorkflowPath) {
    if ($Run.repository.id -ne 762787287 -or $Run.repository.full_name -cne 'KDotIV/Sengoku-Backend' -or
        $Run.head_repository.id -ne 762787287 -or $Run.head_repository.full_name -cne 'KDotIV/Sengoku-Backend' -or
        $Run.head_branch -cne 'master' -or $Run.head_sha -cne $SourceCommit -or
        $Run.event -notin @('push','workflow_dispatch') -or $Run.path -cne $WorkflowPath -or
        $Run.id -le 0 -or $Run.run_attempt -le 0) { throw 'Deployment evidence is not from the expected Backend master workflow and commit.' }
}

function Get-LibraryReleasePlan($Context, [string] $RequestedVersion, [bool] $PublishRequested, [scriptblock] $ReadGitHub) {
    if ($Context.actions -ne 'true' -or $Context.repository -cne 'KDotIV/Sengoku-Backend' -or
        $Context.eventName -notin @('workflow_dispatch','workflow_run')) { throw 'Unsupported library release context.' }
    $automatic = $Context.eventName -eq 'workflow_run'
    $shouldPublish = $automatic -or $PublishRequested
    if ($shouldPublish -and $Context.ref -cne 'refs/heads/master') { throw 'Only Backend master can publish libraries.' }
    $source = if ($automatic) { $Context.event.workflow_run.head_sha } else { $Context.sha }
    if ($source -cnotmatch '^[a-f0-9]{40}$') { throw 'An exact release commit is required.' }
    if (!$automatic -and $RequestedVersion -notmatch '^[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z]+(?:[.-][0-9A-Za-z]+)*)?$') { throw 'An explicit valid manual version is required.' }
    $plan = [ordered]@{ ready=$false; publish=$shouldPublish; automatic=$automatic; sourceCommit=$source; version=$RequestedVersion; deployments=@(); reason='' }
    if (!$shouldPublish) { $plan.ready=$true; $plan.reason='Manual validation only.'; return [pscustomobject]$plan }
    $definitions = @(
        @{file='sengoku-alexandria-qa.yml'; deployment='Deploy to Azure WebApp'; readiness='Verify deployed revision and Provider readiness'},
        @{file='master_sengoku-dispatcher.yml'; deployment='Deploy to Azure Web App'; readiness='Verify deployed revision and delivery readiness'}
    )
    if ($automatic) {
        if ($Context.event.workflow_run.id -le 0) { throw 'Missing triggering deployment run.' }
        $trigger = & $ReadGitHub "/repos/KDotIV/Sengoku-Backend/actions/runs/$($Context.event.workflow_run.id)"
        $known = @($definitions | Where-Object { '.github/workflows/'+$_.file -ceq $trigger.path })
        if ($known.Count -ne 1 -or $Context.event.repository.id -ne 762787287) { throw 'Unrecognized deployment completion event.' }
        Assert-ReleaseRunIdentity $trigger $source ('.github/workflows/'+$known[0].file)
        if ($trigger.status -ne 'completed' -or $trigger.conclusion -ne 'success') { $plan.reason='Triggering deployment did not succeed.'; return [pscustomobject]$plan }
        # Derive the version from immutable commit metadata, never the publisher run ID or current master HEAD.
        $commit = & $ReadGitHub "/repos/KDotIV/Sengoku-Backend/commits/$source"
        if ($commit.sha -cne $source -or !$commit.commit.committer.date) { throw 'Missing release commit metadata.' }
        $stamp = ([DateTimeOffset] $commit.commit.committer.date).ToUnixTimeSeconds()
        $props = & $ReadGitHub "/repos/KDotIV/Sengoku-Backend/contents/build/LibraryPackages.props?ref=$source"
        if ($props.encoding -ne 'base64' -or !$props.content) { throw 'Missing package version metadata at the release commit.' }
        [xml] $xml = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($props.content))
        $default = @($xml.Project.PropertyGroup.Version | Where-Object { $_.InnerText -match '^[0-9]+\.[0-9]+\.[0-9]+(?:-|$)' })
        if ($default.Count -ne 1) { throw 'Ambiguous package version metadata.' }
        $baseVersion = ($default[0].InnerText -split '-',2)[0]
        $plan.version = "$baseVersion-ci.$stamp.g$source"
        if ($plan.version.Length -gt 64) { throw 'Automatic package version exceeds the supported 64-character limit.' }
    }
    foreach ($definition in $definitions) {
        $path = '.github/workflows/'+$definition.file
        $runs = Get-ReleaseCollection "/repos/KDotIV/Sengoku-Backend/actions/workflows/$($definition.file)/runs?branch=master&head_sha=$source" 'workflow_runs' $ReadGitHub
        if (!$runs.Count) { $plan.reason="Waiting for $($definition.file) at $source."; return [pscustomobject]$plan }
        foreach ($run in $runs) { Assert-ReleaseRunIdentity $run $source $path }
        # Do not fall back to an older success when the newest run/attempt is pending or failed.
        $latest = $runs | Sort-Object { [long]$_.id } -Descending | Select-Object -First 1
        $run = & $ReadGitHub "/repos/KDotIV/Sengoku-Backend/actions/runs/$($latest.id)"
        Assert-ReleaseRunIdentity $run $source $path
        if ($run.id -ne $latest.id -or $run.run_attempt -ne $latest.run_attempt -or $run.status -ne 'completed' -or $run.conclusion -ne 'success') {
            $plan.reason="Latest $($definition.file) run/attempt has not succeeded."; return [pscustomobject]$plan
        }
        $jobs = Get-ReleaseCollection "/repos/KDotIV/Sengoku-Backend/actions/runs/$($run.id)/attempts/$($run.run_attempt)/jobs?filter=latest" 'jobs' $ReadGitHub
        $deploy = @($jobs | Where-Object name -CEQ 'deploy')
        if ($deploy.Count -ne 1 -or $deploy[0].run_id -ne $run.id -or $deploy[0].run_attempt -ne $run.run_attempt -or
            $deploy[0].head_sha -cne $source -or $deploy[0].status -ne 'completed' -or $deploy[0].conclusion -ne 'success') {
            $plan.reason="No successful deployment job in the current $($definition.file) attempt."; return [pscustomobject]$plan
        }
        foreach ($name in @('Configuration preflight',$definition.deployment,$definition.readiness)) {
            $step = @($deploy[0].steps | Where-Object name -CEQ $name)
            if ($step.Count -ne 1 -or $step[0].status -ne 'completed' -or $step[0].conclusion -ne 'success') {
                $plan.reason="Required deployment/readiness step did not succeed: $name."; return [pscustomobject]$plan
            }
        }
        $plan.deployments += @{workflow=$path;runId=$run.id;attempt=$run.run_attempt;jobId=$deploy[0].id;sourceCommit=$source;readinessStep=$definition.readiness}
    }
    $plan.ready=$true; $plan.reason='Both deployments and readiness checks passed for the exact source commit.'
    return [pscustomobject]$plan
}

function Get-CurrentLibraryReleasePlan([string] $RequestedVersion, [bool] $PublishRequested) {
    $context = @{actions=$env:GITHUB_ACTIONS;repository=$env:GITHUB_REPOSITORY;eventName=$env:GITHUB_EVENT_NAME;ref=$env:GITHUB_REF;sha=$env:GITHUB_SHA;
        event=(Get-Content -LiteralPath $env:GITHUB_EVENT_PATH -Raw | ConvertFrom-Json)}
    Get-LibraryReleasePlan $context $RequestedVersion $PublishRequested { param($Path) Invoke-ReleaseGitHubRequest $Path }
}

if ($MyInvocation.InvocationName -eq '.') { return }
$plan = Get-CurrentLibraryReleasePlan $RequestedVersion $Publish.IsPresent
if ($RequireReady -and !$plan.ready) { throw $plan.reason }
if ($env:GITHUB_OUTPUT) {
    @("ready=$($plan.ready.ToString().ToLowerInvariant())","publish=$($plan.publish.ToString().ToLowerInvariant())","source=$($plan.sourceCommit)","version=$($plan.version)") |
        Add-Content -LiteralPath $env:GITHUB_OUTPUT
}
Write-Output $plan.reason
$plan | ConvertTo-Json -Depth 6
