#requires -Version 7.4
param([switch]$Offline,[switch]$DockerOnly)
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
Set-Location $PSScriptRoot
. ./dev.ps1
New-Item -ItemType Directory -Force .local,evidence | Out-Null
$log='evidence/pipeline.log'
$sha=git rev-parse HEAD
if (git status --porcelain -- . ':(exclude)evidence') { throw 'Commit source changes before deployment' }
"Commit $sha UTC $([DateTime]::UtcNow.ToString('o')) offline=$Offline" | Set-Content $log
function Record-Step([string]$Message) { $Message | Tee-Object -FilePath $log -Append }
function Start-Smoke {
    for ($i=0;$i -lt 60;$i++) {
        try { Invoke-RestMethod http://127.0.0.1:5101/ready -TimeoutSec 5 | Out-Null; break }
        catch { Start-Sleep 1 }
    }
    if ($i -eq 60) { throw 'Readiness failed' }
    dotnet Checks/bin/Debug/net10.0/Checks.dll smoke | Tee-Object -FilePath $log -Append
}
$oldKey=$env:SigningKey
$stage='restore'
try {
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
    $stage='Docker preflight'
    docker version
    $stage='Docker build'
    $a="scm-4340-enrolments:$sha"
    $b="scm-4340-capacity:$sha"
    docker build -f Capacity/Dockerfile -t $b .
    docker build -f Enrolments/Dockerfile -t $a .
    Record-Step "Built $a $b"
    $env:SigningKey=[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $stage='Docker network smoke'
    $net="scm-4340-$PID"
    $ids=@()
    docker network create $net | Out-Null
    try {
        $ids+=docker run -d --rm --network $net --network-alias capacity $b
        $ids+=docker run -d --rm --network $net -p 127.0.0.1:5101:5101 -e SigningKey -e CapacityUrl=http://capacity:5102 $a
        Record-Step "Docker $net containers $ids"
        Start-Smoke
    } finally {
        foreach ($id in $ids) { docker rm -f $id | Out-Null }
        docker network rm $net | Out-Null
    }
    if ($DockerOnly) { Record-Step 'PASS Docker only'; return }
    $stage='kind cluster'
    $ns='scm-4340'
    $ctx='kind-scm-4340'
    $cfg="$PSScriptRoot/.local/kind.yaml"
    if (@(kind get clusters) -notcontains $ns) {
        kind create cluster --name $ns --kubeconfig $cfg --wait 120s
    } else { kind export kubeconfig --name $ns --kubeconfig $cfg }
    $target=kubectl --kubeconfig $cfg config current-context
    if ($target -ne $ctx) { throw 'Unexpected context' }
    function Invoke-LabKubectl { kubectl --kubeconfig $cfg --context $ctx -n $ns @args }
    Record-Step "Verified $target"
    kind load docker-image $a $b --name $ns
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
        $proc=Start-Process kubectl -ArgumentList "--kubeconfig `"$cfg`" --context $ctx -n $ns port-forward --address 127.0.0.1 service/enrolments 5101:5101" -WindowStyle Hidden -PassThru
        try { Start-Sleep 2; if ($proc.HasExited) { throw 'Port forward failed' }; Start-Smoke }
        finally { if (!$proc.HasExited) { $proc.Kill(); $proc.WaitForExit() } }
    }
    Reset-Lab
    $stage='Kubernetes smoke'
    Test-Cluster
    $stage='pod replacement'
    $old=Invoke-LabKubectl get pod -l app=capacity -o jsonpath='{.items[0].metadata.name}'
    Record-Step "Before $old"
    Invoke-LabKubectl delete pod $old --timeout=90s
    Invoke-LabKubectl rollout status deployment/capacity --timeout=150s
    $new=Invoke-LabKubectl get pod -l app=capacity -o jsonpath='{.items[0].metadata.name}'
    if (!$new -or $new -eq $old) { throw 'Replacement not confirmed' }
    Record-Step "After $new"
    Reset-Lab
    Test-Cluster
    Record-Step 'PASS full pipeline'
} catch {
    Record-Step "FAIL $stage ($($_.Exception.GetType().Name))"
    throw
} finally { $env:SigningKey=$oldKey }
