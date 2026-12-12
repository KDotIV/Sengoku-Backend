#requires -Version 7.4
$ErrorActionPreference = 'Stop'
$repositoryRoot = Split-Path $PSScriptRoot -Parent
. (Join-Path $repositoryRoot 'scripts/Resolve-LibraryRelease.ps1')
. (Join-Path $repositoryRoot 'scripts/Publish-LibraryPackages.ps1')
. (Join-Path $repositoryRoot 'scripts/Build-LibraryPackages.ps1') -Version '0.0.0-test' -OutputDirectory $repositoryRoot
$script:checks = 0

function Assert-True([bool] $Condition, [string] $Message) {
    if (!$Condition) { throw $Message }
    $script:checks++
}
function Assert-Rejected([scriptblock] $Action, [string] $Message) {
    $rejected = $false
    try { & $Action | Out-Null } catch { $rejected = $true }
    Assert-True $rejected $Message
}
function Reset-Evidence {
    $sha = 'a' * 40
    $script:context = @{actions='true';repository='KDotIV/Sengoku-Backend';eventName='workflow_run';ref='refs/heads/master';sha=('b'*40);
        event=@{repository=@{id=762787287};workflow_run=@{id=11;head_sha=$sha}}}
    $script:runs = @{}
    $script:jobs = @{}
    $script:lists = @{}
    $script:requests = @()
    $script:commitDate = '2026-12-06T04:00:00Z'
    foreach ($definition in @(
        @{id=11;file='sengoku-alexandria-qa.yml';deploy='Deploy to Azure WebApp';ready='Verify deployed revision and Provider readiness'},
        @{id=22;file='master_sengoku-dispatcher.yml';deploy='Deploy to Azure Web App';ready='Verify deployed revision and delivery readiness'}
    )) {
        $run = @{id=$definition.id;path=('.github/workflows/'+$definition.file);event='push';head_sha=$sha;head_branch='master';run_attempt=1;status='completed';conclusion='success';
            repository=@{id=762787287;full_name='KDotIV/Sengoku-Backend'};head_repository=@{id=762787287;full_name='KDotIV/Sengoku-Backend'}}
        $script:runs[$definition.id]=$run
        $script:lists[$definition.file]=@($run)
        $script:jobs[$definition.id]=@(@{id=($definition.id+100);run_id=$definition.id;run_attempt=1;head_sha=$sha;name='deploy';status='completed';conclusion='success';
            steps=@('Configuration preflight',$definition.deploy,$definition.ready) | ForEach-Object { @{name=$_;status='completed';conclusion='success'} }})
    }
}
$read = {
    param($Path)
    $script:requests += $Path
    if ($Path -match '/commits/([a-f0-9]{40})$') { return @{sha=$Matches[1];commit=@{committer=@{date=$script:commitDate}}} }
    if ($Path -match '/contents/build/LibraryPackages.props\?ref=') {
        return @{encoding='base64';content=[Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes('<Project><PropertyGroup><Version Condition="default">1.0.0-rc.1</Version></PropertyGroup></Project>'))}
    }
    if ($Path -match '/workflows/([^/]+)/runs\?') {
        $values=$script:lists[$Matches[1]]
        return @{total_count=@($values).Count;workflow_runs=@($values)}
    }
    if ($Path -match '/runs/(\d+)/attempts/(\d+)/jobs\?') {
        $values=$script:jobs[[int]$Matches[1]]
        return @{total_count=@($values).Count;jobs=@($values)}
    }
    if ($Path -match '/runs/(\d+)$') { return $script:runs[[int]$Matches[1]] }
    throw "Unexpected test request: $Path"
}
function Resolve-TestPlan { Get-LibraryReleasePlan $script:context '' $false $read }

$sdk = @{version='10.0.404'; rollForward='latestPatch'; allowPrerelease=$false}
foreach ($selected in @('10.0.404','10.0.405','10.0.499')) {
    Assert-LibraryPackageSdk $sdk $selected
    $script:checks++
}
foreach ($selected in @('10.0.403','10.0.399','10.0.500','10.1.405','11.0.405','10.0.405-preview.1','10.0.405.0','invalid','')) {
    Assert-Rejected { Assert-LibraryPackageSdk $sdk $selected } "Reject incompatible package SDK '$selected'."
}
$sdk.rollForward = 'disable'
Assert-LibraryPackageSdk $sdk '10.0.404'
$script:checks++
Assert-Rejected { Assert-LibraryPackageSdk $sdk '10.0.405' } 'Disabling roll-forward requires the exact SDK.'
Assert-Rejected { Assert-LibraryPackageSdk @{} '10.0.405' } 'Missing SDK configuration must fail closed.'

Reset-Evidence
$first=Resolve-TestPlan
Assert-True ($first.ready -and $first.publish -and $first.deployments.Count -eq 2) 'Both successful deployments should release.'
Assert-True ($first.sourceCommit -eq ('a'*40) -and $first.sourceCommit -ne $context.sha) 'Use the deployed SHA, not the newer default-branch SHA.'
Assert-True ($first.version.Length -le 64) 'Automatic versions must fit NuGet limits.'
Assert-True ($first.version -ceq ('1.0.0-ci.1796529600.g'+('a'*40))) 'Version must derive from immutable commit metadata.'
$context.event.workflow_run.id=22
$second=Resolve-TestPlan
Assert-True ($second.version -ceq $first.version) 'Both completion events must derive one version.'
$runs[22].run_attempt=2; $jobs[22][0].run_attempt=2
Assert-True ((Resolve-TestPlan).version -ceq $first.version) 'Reruns must not allocate another version.'
$script:commitDate=[DateTime]::Parse('2026-12-06T04:00:00Z',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::RoundtripKind)
Assert-True ((Resolve-TestPlan).version -ceq $first.version) 'JSON date conversion must not change the UTC version.'
$script:commitDate='2026-12-05T23:00:00-05:00'
Assert-True ((Resolve-TestPlan).version -ceq $first.version) 'Equivalent timestamp offsets must produce the same version.'


Reset-Evidence
$lists['master_sengoku-dispatcher.yml']=@()
Assert-True (!(Resolve-TestPlan).ready) 'One completed deployment is insufficient.'
foreach ($status in @('failure','cancelled','timed_out','skipped','neutral')) {
    Reset-Evidence; $runs[22].conclusion=$status
    Assert-True (!(Resolve-TestPlan).ready) "A $status sibling must block publication."
}
Reset-Evidence; $runs[22].status='in_progress'; $runs[22].conclusion=$null
Assert-True (!(Resolve-TestPlan).ready) 'A running sibling must block publication.'
Reset-Evidence; $runs[11].conclusion='failure'
Assert-True (!(Resolve-TestPlan).ready) 'A failed triggering deployment must block publication.'

foreach ($field in @('head_sha','head_branch','event','path')) {
    Reset-Evidence; $runs[22][$field]='untrusted'
    Assert-Rejected { Resolve-TestPlan } "Reject wrong deployment $field."
}
Reset-Evidence; $runs[22].head_repository.id=1
Assert-Rejected { Resolve-TestPlan } 'A fork cannot supply release evidence.'
Reset-Evidence; $runs[22].repository.full_name='other/repo'
Assert-Rejected { Resolve-TestPlan } 'Reject another repository.'
Reset-Evidence; $context.ref='refs/heads/feature'
Assert-Rejected { Resolve-TestPlan } 'Feature branches cannot publish.'
Assert-True ($requests.Count -eq 0) 'Reject untrusted branch before GitHub requests.'
Reset-Evidence; $context.eventName='pull_request'
Assert-Rejected { Resolve-TestPlan } 'Pull request contexts cannot publish.'

foreach ($status in @('skipped','failure','cancelled')) {
    Reset-Evidence; $jobs[22][0].steps[-1].conclusion=$status
    Assert-True (!(Resolve-TestPlan).ready) "A $status readiness step must block even when the job reports success."
}
Reset-Evidence; $jobs[22][0].steps=@($jobs[22][0].steps | Select-Object -First 2)
Assert-True (!(Resolve-TestPlan).ready) 'Missing readiness evidence must block.'
Reset-Evidence; $jobs[22][0].conclusion='skipped'
Assert-True (!(Resolve-TestPlan).ready) 'A skipped deploy job must block.'
Reset-Evidence; $jobs[22]=@()
Assert-True (!(Resolve-TestPlan).ready) 'No deploy job must block.'
Reset-Evidence; $jobs[22][0].head_sha='c'*40
Assert-True (!(Resolve-TestPlan).ready) 'Readiness for another commit must block.'
Reset-Evidence; $runs[22].run_attempt=2
Assert-True (!(Resolve-TestPlan).ready) 'Previous-attempt readiness must not authorize a rerun.'
Reset-Evidence
$new=$runs[22] | ConvertTo-Json -Depth 8 | ConvertFrom-Json -AsHashtable
$new.id=23; $new.conclusion='failure'; $runs[23]=$new; $lists['master_sengoku-dispatcher.yml']+=@($new)
Assert-True (!(Resolve-TestPlan).ready) 'Do not choose an older success over the newest failed run.'

Reset-Evidence; $context.eventName='workflow_dispatch'; $context.sha='a'*40
$manual=Get-LibraryReleasePlan $context '1.0.1-rc.1' $true $read
Assert-True ($manual.ready -and $manual.version -eq '1.0.1-rc.1') 'Manual releases retain explicit versions and the deployment gate.'
$runs[22].conclusion='failure'
Assert-True (!(Get-LibraryReleasePlan $context '1.0.1-rc.1' $true $read).ready) 'Manual publishing must not bypass failed deployments.'
$context.ref='refs/heads/feature'; $requests=@()
$validation=Get-LibraryReleasePlan $context '0.0.0-test.1' $false $read
Assert-True ($validation.ready -and !$validation.publish -and $requests.Count -eq 0) 'Feature branch validation must not require privileged evidence or publish.'
Assert-Rejected { Get-LibraryReleasePlan $context "1.0.0`nsource=bad" $false $read } 'Reject output-injection version input.'

$script:pages=0
$pageReader={param($Path) $script:pages++; if ($Path -match 'page=1$') { @{total_count=101;jobs=@(1..100)} } else { @{total_count=101;jobs=@(101)} }}
$collection=Get-ReleaseCollection '/test?filter=latest' 'jobs' $pageReader
Assert-True ($collection.Count -eq 101 -and $pages -eq 2) 'Read all deployment evidence pages.'
Assert-Rejected { Get-ReleaseCollection '/test?filter=latest' 'jobs' { @{total_count=2;jobs=@(1)} } } 'Reject truncated evidence.'
Assert-Rejected { Get-ReleaseCollection '/test?filter=latest' 'jobs' { @{total_count=1000;jobs=@()} } } 'Reject oversized evidence rather than guessing completeness.'
Assert-Rejected { Get-ReleaseCollection '/test?filter=latest' 'jobs' { throw 'Transport failed' } } 'Propagate API failures; never infer success.'

$manifest=@('Sengoku.Observability','SengokuProvider.Library','SengokuDispatcher.Library') | ForEach-Object { @{id=$_;sha256=('a'*64)} }
$plan=Get-PackagePublicationPlan $manifest @{}
Assert-True ($plan.uploadIds.Count -eq 3 -and $plan.verifiedExistingIds.Count -eq 0) 'A new release must upload the complete graph.'
$existing=@{}; foreach ($entry in $manifest) { $existing[$entry.id]=@{sha256=$entry.sha256;deleted=$false} }
$plan=Get-PackagePublicationPlan $manifest $existing
Assert-True ($plan.uploadIds.Count -eq 0 -and $plan.verifiedExistingIds.Count -eq 3) 'An identical complete release must be a verified no-op.'
$existing.Remove('SengokuProvider.Library'); $existing.Remove('SengokuDispatcher.Library')
$plan=Get-PackagePublicationPlan $manifest $existing
Assert-True (($plan.uploadIds -join ',') -eq 'SengokuProvider.Library,SengokuDispatcher.Library') 'A partial release must resume only missing packages in dependency order.'
$existing['Sengoku.Observability'].sha256='b'*64
Assert-Rejected { Get-PackagePublicationPlan $manifest $existing } 'Mismatched existing bytes must block the entire release.'
$existing['Sengoku.Observability']=@{sha256=('a'*64);deleted=$true}
Assert-Rejected { Get-PackagePublicationPlan $manifest $existing } 'Deleted immutable versions cannot be reused.'
$existing['Sengoku.Observability']=@{deleted=$false}
Assert-Rejected { Get-PackagePublicationPlan $manifest $existing } 'Unverified existing packages must not be treated as duplicates.'
Write-Host "PASS $script:checks library release automation checks."
