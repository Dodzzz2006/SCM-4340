#requires -Version 7.4
param([switch]$Offline,[switch]$DockerOnly)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
Set-Location $PSScriptRoot
. ./dev.ps1
New-Item -ItemType Directory -Force .local/tmp,evidence | Out-Null
$log='evidence/pipeline.log'
$sha=git rev-parse HEAD
if (git status --porcelain -- . ':(exclude)evidence') { throw 'Commit source changes before deployment' }
"Commit $sha UTC $([DateTime]::UtcNow.ToString('o')) offline=$Offline" | Set-Content $log
function Record-Step([string]$Message) { $Message | Tee-Object -FilePath $log -Append }
function Record-Pods([string]$Label) {
    $pods = Invoke-LabKubectl get pods -o json | ConvertFrom-Json
    foreach ($pod in $pods.items) {
        $ready = ($pod.status.conditions | Where-Object type -eq Ready).status
        Record-Step "$Label $($pod.metadata.name) phase=$($pod.status.phase) ready=$ready image=$($pod.spec.containers[0].image)"
        if ($ready -ne 'True') { throw 'Pod not ready' }
    }
    if ($pods.items.Count -ne 2) { throw 'Expected one pod per service' }
}
function Start-Smoke {
    for ($i=0;$i -lt 60;$i++) {
        try { Invoke-RestMethod http://127.0.0.1:5101/ready -TimeoutSec 5 | Out-Null; break }
        catch { Start-Sleep 1 }
    }
    if ($i -eq 60) { throw 'Readiness failed' }
    dotnet Checks/bin/Debug/net10.0/Checks.dll smoke | Tee-Object -FilePath $log -Append
}
$oldKey=$env:SigningKey
$oldTemp=$env:TEMP
$oldTmp=$env:TMP
$stage='restore'
try {
    $env:TEMP=$env:TMP="$PSScriptRoot/.local/tmp"
    Record-Step "Environment $([Runtime.InteropServices.RuntimeInformation]::OSDescription) PowerShell $($PSVersionTable.PSVersion)"
    if ($env:GITHUB_ACTIONS -eq 'true') { Record-Step "GitHub Actions $env:GITHUB_SERVER_URL/$env:GITHUB_REPOSITORY/actions/runs/$env:GITHUB_RUN_ID" }
    Record-Step "Restore SDK $(dotnet --version)"
    if ($Offline) {
        dotnet restore Training.slnx -m:1 --locked-mode --source $env:NUGET_PACKAGES -p:NuGetAudit=false
    } else { dotnet restore Training.slnx -m:1 --locked-mode }
    $stage='build'
    dotnet build Training.slnx -m:1 --no-restore
    Record-Step 'Build passed'
    $stage='tests'
    dotnet Checks/bin/Debug/net10.0/Checks.dll all | Tee-Object -FilePath evidence/tests.log
    Record-Step 'Tests passed. See evidence/tests.log'
    if (!$DockerOnly) {
        $stage='offline manifest rendering'
        ./validate-manifests.ps1 | Tee-Object -FilePath evidence/manifests.log
        Record-Step 'Offline manifest rendering passed. See evidence/manifests.log'
    }
    $stage='Docker preflight'
    Record-Step "Docker client $(docker --version)"
    $engine=docker version --format '{{.Server.Os}} {{.Server.Version}}'
    Record-Step "Docker server $engine"
    if ($engine -notlike 'linux *') { throw 'Linux containers required' }
    $stage='Docker build'
    $a="scm-4340-enrolments:$sha"
    $b="scm-4340-capacity:$sha"
    docker build --load -f Capacity/Dockerfile -t $b .
    docker build --load -f Enrolments/Dockerfile -t $a .
    Record-Step "Built $a $b"
    $env:SigningKey=[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $stage='Docker network smoke'
    $net="scm-4340-$PID"
    $ids=@()
    docker network create $net | Out-Null
    try {
        $ids+=docker run -d --network $net --network-alias capacity $b
        $ids+=docker run -d --network $net -p 127.0.0.1:5101:5101 -e SigningKey -e CapacityUrl=http://capacity:5102 $a
        Record-Step "Docker $net containers $ids"
        Start-Smoke
        Record-Step 'PASS Docker network smoke'
    } finally {
        foreach ($id in $ids) { docker rm -f $id | Out-Null }
        docker network rm $net | Out-Null
    }
    if ($DockerOnly) { Record-Step 'PASS Docker only'; return }
    $stage='kind cluster'
    $ns='scm-4340'
    $ctx='kind-scm-4340'
    $cfg="$PSScriptRoot/.local/kind.yaml"
    Record-Step "$(kind version) / $(kubectl version --client)"
    if (@(kind get clusters) -notcontains $ns) {
        kind create cluster --name $ns --kubeconfig $cfg --wait 120s
    } else { kind export kubeconfig --name $ns --kubeconfig $cfg }
    $target=kubectl --kubeconfig $cfg config current-context
    if ($target -ne $ctx) { throw 'Unexpected context' }
    function Invoke-LabKubectl { kubectl --cache-dir "$PSScriptRoot/.local/kube-cache" --kubeconfig $cfg --context $ctx -n $ns @args }
    Record-Step "Verified $target"
    Record-Step "Kubernetes server $(Invoke-LabKubectl version -o json | ConvertFrom-Json | ForEach-Object { $_.serverVersion.gitVersion })"
    kind load docker-image $a $b --name $ns
    Record-Step "Loaded both images into $ns"
    $stage='deploy'
    kubectl --kubeconfig $cfg --context $ctx apply -f k8s/namespace.yaml
    Invoke-LabKubectl create configmap rules --from-file=assignment-config.json --dry-run=client -o yaml | kubectl --kubeconfig $cfg --context $ctx -n $ns apply -f -
    $secret=@{apiVersion='v1';kind='Secret';metadata=@{name='jwt';namespace=$ns};stringData=@{SigningKey=$env:SigningKey}}
    $secret | ConvertTo-Json -Depth 4 | kubectl --kubeconfig $cfg --context $ctx -n $ns apply --server-side -f - | Out-Null
    (Get-Content k8s/app.yaml -Raw).Replace('REVISION',$sha) | kubectl --kubeconfig $cfg --context $ctx -n $ns apply -f -
    function Reset-Lab {
        Invoke-LabKubectl rollout restart deployment/capacity deployment/enrolments
        foreach ($name in 'capacity','enrolments') { Invoke-LabKubectl rollout status "deployment/$name" --timeout=150s }
    }
    function Test-Cluster {
        $options = if ($IsWindows) { @{WindowStyle='Hidden'} } else { @{} }
        $proc=Start-Process kubectl -ArgumentList "--kubeconfig `"$cfg`" --context $ctx -n $ns port-forward --address 127.0.0.1 service/enrolments 5101:5101" @options -PassThru
        try { Start-Sleep 2; if ($proc.HasExited) { throw 'Port forward failed' }; Start-Smoke }
        finally { if (!$proc.HasExited) { $proc.Kill(); $proc.WaitForExit() } }
    }
    Reset-Lab
    $stage='Kubernetes smoke'
    Record-Pods 'Initial'
    Test-Cluster
    Record-Step 'PASS Kubernetes smoke'
    $stage='pod replacement'
    $old=Invoke-LabKubectl get pod -l app=capacity -o jsonpath='{.items[0].metadata.name}'
    Record-Step "Before $old"
    Invoke-LabKubectl delete pod $old --timeout=90s
    Invoke-LabKubectl rollout status deployment/capacity --timeout=150s
    $new=Invoke-LabKubectl get pod -l app=capacity -o jsonpath='{.items[0].metadata.name}'
    if (!$new -or $new -eq $old) { throw 'Replacement not confirmed' }
    Record-Step "After $new"
    Record-Pods 'Replaced'
    $stage='paired reset and smoke'
    Reset-Lab
    Record-Pods 'Reset'
    Test-Cluster
    Record-Step 'PASS full pipeline'
} catch {
    Record-Step "FAIL $stage ($($_.Exception.GetType().Name))"
    throw
} finally {
    $env:SigningKey=$oldKey
    $env:TEMP=$oldTemp
    $env:TMP=$oldTmp
}
