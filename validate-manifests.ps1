#requires -Version 7.4
$ErrorActionPreference='Stop'
$PSNativeCommandUseErrorActionPreference=$true
$rev=git rev-parse HEAD
$dir="$PSScriptRoot/.local/manifest-check"
New-Item -ItemType Directory -Force $dir | Out-Null
Copy-Item k8s/namespace.yaml,assignment-config.json -Destination $dir
(Get-Content k8s/app.yaml -Raw).Replace('REVISION',$rev) | Set-Content "$dir/app.yaml"
@'
apiVersion: kustomize.config.k8s.io/v1beta1
kind: Kustomization
namespace: scm-4340
resources: [namespace.yaml, app.yaml]
configMapGenerator:
- name: rules
  files: [assignment-config.json]
generatorOptions:
  disableNameSuffixHash: true
'@ | Set-Content "$dir/kustomization.yaml"
# Inspect the rendered YAML locally without contacting an API server.
$lines=kubectl kustomize $dir
$rendered=$lines -join "`n"
"Offline manifest check at $rev (no cluster access)"
foreach ($pattern in @('^kind: Namespace$','^kind: ConfigMap$','^kind: Deployment$','^kind: Service$',
    '^ +replicas: 1$','^ +type: ClusterIP$','^ +readinessProbe:$')) {
    $expected=if ($pattern -eq '^kind: Namespace$') {1} else {2}
    $count=($lines -match $pattern).Count
    if ($count -ne $expected) { throw "Expected $expected instances of $pattern, got $count" }
}
foreach ($marker in @("scm-4340-enrolments:$rev","scm-4340-capacity:$rev",'secretKeyRef:',
    'key: SigningKey','namespace: scm-4340','CapacityUrl: http://capacity:5102','assignment-config.json:')) {
    if (!$rendered.Contains($marker)) { throw "Missing manifest value: $marker" }
}
$lines | Where-Object {$_ -match '^(kind:|  name:|  namespace:| +image:|  replicas:|  type: ClusterIP)'}
'PASS offline rendering, resource counts, image tags and configuration references'
