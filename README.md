# Training · SCM-4340

Training lets a team book seats on a course. Assignment **4340** starts with **4360** seats on 4340-R1, **4365** on 4340-R2 and **4370** on 4340-R3. One active entry per trimmed, case-insensitive team and exact course ID is allowed. A team can join other courses. Cancellation frees the pair. Seat counts are integers from 1 through 5.

## How it works

```text
client -- REST / WS (JWT, HTTP/1.1) --> A Enrolments :5101
tester -- SOAP 1.1 (internal) --------> A     |
                                             | typed gRPC (h2c)
                                             v
                                       B Capacity :5102
```

A owns active transactions. B owns reservations, remaining seats and operation receipts. Both read the same assignment-config.json at startup. Change maximumSeats there only. Resource keys carry their capacities. The other fields describe the assignment. Set RULES_PATH to use an absolute alternative path in both processes. Docker copies this file and kind mounts a ConfigMap from it. Restart both after edits. OpenAPI describes the official configuration.

A serializes validation, calls and local commits with one async lock. PUT accepts seats only. It rejects team and resourceId fields, even when unchanged. Uniqueness excludes the current UUID. A calls Availability before a write. B validates Apply under a lock and computes available + previous seats − requested seats. A cancelled reservation retains a tombstone. B rejects a second release under a different operation ID. Replaying the identical operation returns its recorded balance. See [proto](contracts/capacity.proto), [register](Enrolments/Register.cs) and [ledger](Capacity/Program.cs).

A definitive rejection leaves business state unchanged. A disconnected preflight returns 503 without a write. If Apply loses its reply, A reports an **unknown outcome** with 503 and keeps the exact change. A later readiness, SOAP or transaction request replays it before serving state, so a previously uncertain change can finish later. Only confirmation allows local commit and event publication. Do not treat that 503 as a cancellation. Check the affected ID and SOAP before retrying. For a create with a lost response the caller may lack the generated ID. There is no recovery lookup by team.

These are single-instance in-memory services. An independent restart can split their state. Stop traffic and reset both. There is no durable outbox, distributed commit, persistent deduplication or event replay. Slow clients can disconnect, subscriptions are best effort, and receipt storage grows until reset. Use dummy data in an isolated development environment. No public listeners, ingress or public reset endpoint.

## Install and build

Use Windows with PowerShell 7.4+, Git and the .NET 10 SDK. Recorded environment: Windows build 26300, PowerShell 7.6.9, Git 2.56.0.windows.2, SDK 10.0.302 and installed .NET / ASP.NET Core runtime 10.0.10. Install a serviced .NET 10 runtime before continued use. Direct packages are Grpc.AspNetCore and Grpc.Tools 2.85.0, Google.Protobuf 3.36.2, CoreWCF.Http 1.8.1, JwtBearer and Microsoft.Bcl.Cryptography 10.0.16. Each project includes packages.lock.json. The free Checks console runner uses .NET assertions and exits nonzero on a failure.

Run all commands from the cloned root. Use PowerShell 7, including for the scripts. Initial restore needs NuGet connectivity. NuGet packages, HTTP cache and scratch files stay under ignored .local on the project drive. The pipeline uses .local/tmp and restores TEMP and TMP on exit.

```powershell
git status -sb
. ./dev.ps1
dotnet restore Training.slnx -m:1 --locked-mode
dotnet build Training.slnx -m:1 --no-restore
dotnet Checks/bin/Debug/net10.0/Checks.dll all
```

Each local case starts fresh processes on 127.0.0.1 ports 5211–5213. Keep these free. Run just one by replacing all with baseline, extra, small, security, outage or boundary. The small fixture overwrites only its temporary R1 capacity. Outage starts A without B, then starts B and breaks the live TCP relay without restarting either service. This exercises real unavailability and a controlled network cut. Receipt replay is tested directly. Loss of an Apply response mid-flight is not injected. Quiet checks wait 300 ms with the receive still pending. The all run writes actual SOAP envelopes under evidence.

## Local client session

In terminal 1 create a temporary key. Launch a second PowerShell **from that session** to inherit it. In the child shell run the server script.

```powershell
$env:SigningKey=[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
Start-Process pwsh -WorkingDirectory $PWD
# In the new window
./local.ps1
```

Press Enter there to stop both processes and rerun ./local.ps1 for clean state. For independent startup use these commands in separate shells instead. Only A needs SigningKey. The default Listen values are loopback. Never expose plaintext REST, SOAP, ws or h2c to other networks.

```powershell
dotnet Capacity/bin/Debug/net10.0/Capacity.dll
# Another shell with the key
$env:CapacityUrl='http://127.0.0.1:5102'
dotnet Enrolments/bin/Debug/net10.0/Enrolments.dll
```

In terminal 1 use the following. Do not print or save the tokens. The generator issues 20-minute HS256 dummy tokens with issuer training and audience enrolments. A validates these values, expiry and signature. User can create/read and subscribe. Administrator can also update and cancel.

```powershell
$user=./token.ps1 User
$admin=./token.ps1 Administrator
$headers=@{Authorization="Bearer $user"}
Start-Process pwsh -WorkingDirectory $PWD -ArgumentList '-NoExit -Command "dotnet Checks/bin/Debug/net10.0/Checks.dll watch"'
# Wait for the subscription acknowledgement
./clients/rest.ps1
```

The console keeps one socket at ws://127.0.0.1:5101/ws. Its handshake carries the Bearer header. Send {"resourceId":"4340-R1"} and expect {"subscribed":"4340-R1"}. It prints Created, Updated and Cancelled with transactionId, resourceId and remainingCapacity. Close with Ctrl+C. The client first exercises a bad subscription.

For a manual SOAP comparison, use this sequence on a fresh pair. The SOAP request is internal and unauthenticated. A queries B on every read. [WSDL](contracts/availability.wsdl) and [sample request](clients/get.xml) describe the wire format.

```powershell
function Read-Course {
  curl.exe --http1.1 -sS -H 'Content-Type: text/xml' -H 'SOAPAction: "urn:training/GetAvailability"' --data-binary '@clients/get.xml' http://127.0.0.1:5101/soap
}
Read-Course
$base='http://127.0.0.1:5101/enrolments'
$row=Invoke-RestMethod $base -Method Post -Headers $headers -ContentType application/json -Body '{"team":"Team-A","resourceId":"4340-R1","seats":3}'
Invoke-RestMethod "$base/$($row.transactionId)" -Headers $headers
Read-Course
```

Expect 4360 then 4357. Replacing the resource in the XML with unknown gives HTTP 500 and a SOAP Client Fault. [Initial](evidence/soap-4360.xml), [after](evidence/soap-4357.xml) and [fault](evidence/soap-fault.xml) are captured responses. GET /openapi.json serves the [OpenAPI 3 contract](contracts/openapi.json) for a local Swagger viewer. POST returns 201 and Location. GET, PUT and DELETE return 200 with the active or removed entry. Cancelled IDs return 404. Invalid JSON or seats return 400, unsupported types 415, missing or bad JWT 401, insufficient role 403 and conflicts 409. Error bodies use an error string.

## Deployment and cleanup

On 19 December 2026, commit `724490e` passed the [full pipeline](evidence/pipeline.log). All six local cases passed before image creation. The same smoke scenario passed on a Docker network, on Kubernetes v1.37.0, and after replacing the capacity pod and resetting both services. The [live checks](evidence/deployment.log) recorded two ready replicas in total, one per service. An [earlier build](evidence/docker-build-interruption.log) stopped when the registry connection failed. Retrying the image downloads resolved that failure.

The [test gate check](evidence/test-gate.log) intentionally held port 5212 in a separate clone. The test process failed and the pipeline returned exit code 1 before Docker or Kubernetes operations. The successful deployment was left running.

Requires Docker Desktop running Linux containers, kind and kubectl. Installed for this run: WSL 3.0.5.0, Docker Desktop 4.103.0, Docker CLI 29.10.2, kind 0.33.0 and kubectl 1.38.0. Windows required a restart to activate the virtualization features. See [host checks](evidence/deployment.log). Check virtualization, WSL2 or another supported Linux backend, disk, installation permissions and cluster context first. Use a lab machine or contact the course team if local clusters are unavailable. Keep port 5101 free. Use the isolated lab cluster only.

```powershell
docker version
kind version
kubectl version --client
kubectl config get-contexts
git status -sb
./pipeline.ps1 -DockerOnly
./pipeline.ps1
```

After Windows feature installation, restart Windows, check wsl --status for virtualization errors, start Docker Desktop in Linux container mode and wait for docker version to return a Server section. Run ./validate-manifests.ps1 for an offline Kustomize render. This checks resource counts, references and image tags. Use the full pipeline to verify the live rollout.

The DockerOnly invocation builds and runs both containers and cleans them up. The full invocation repeats that gate, creates or reuses kind cluster scm-4340 with its own kubeconfig, verifies kind-scm-4340, loads the images and deploys to namespace scm-4340. A random runtime Secret is piped to kubectl. The script replaces the capacity pod, logs the two pod names, restarts both Deployments and reruns the same smoke scenario. Changes are confined to the dedicated cluster. Deploying resets all lab data. The pipeline requires committed source and ignores evidence changes. Offline mode uses a previously populated package cache and skips NuGet audit during restore. Docker still requires cached or downloadable images and packages.

Equivalent manual Docker commands after passing the tests:

```powershell
$rev=git rev-parse HEAD
docker build -f Capacity/Dockerfile -t "scm-4340-capacity:$rev" .
docker build -f Enrolments/Dockerfile -t "scm-4340-enrolments:$rev" .
docker network create training-local
docker run -d --rm --network training-local --name training-b --network-alias capacity "scm-4340-capacity:$rev"
docker run -d --rm --network training-local --name training-a -p 127.0.0.1:5101:5101 -e SigningKey -e CapacityUrl=http://capacity:5102 "scm-4340-enrolments:$rev"
dotnet Checks/bin/Debug/net10.0/Checks.dll smoke
docker stop training-a training-b
docker network rm training-local
```

Generate SigningKey as above before manual docker run. Only A is mapped to loopback. For kind after deployment, use the following in a fresh PowerShell. The cluster key is read into memory for testing. Do not echo it. Never commit kubeconfig or any secret output.

```powershell
$env:KUBECONFIG="$PWD/.local/kind.yaml"
if ((kubectl config current-context) -ne 'kind-scm-4340') { throw 'Wrong cluster' }
kubectl -n scm-4340 get deploy,svc,pods
$env:SigningKey=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String((kubectl -n scm-4340 get secret jwt -o jsonpath='{.data.SigningKey}')))
Start-Process pwsh -ArgumentList '-NoExit -Command "kubectl -n scm-4340 port-forward --address 127.0.0.1 svc/enrolments 5101:5101"'
# After forwarding starts
dotnet Checks/bin/Debug/net10.0/Checks.dll smoke
# Stop forwarding before a paired reset
kubectl -n scm-4340 rollout restart deployment/capacity deployment/enrolments
kubectl -n scm-4340 rollout status deployment/capacity
kubectl -n scm-4340 rollout status deployment/enrolments
# Only when finished with the entire dedicated cluster
kind delete cluster --name scm-4340
Remove-Item Env:SigningKey,Env:KUBECONFIG -ErrorAction SilentlyContinue
```

## Evidence and authorship

See [audit](AUDIT.md) and [Arabic rehearsal](REHEARSAL.md). The assignment brief and personalized instructions supplied the requirements. OpenAI Codex generated the implementation, tests, scripts and documentation and ran local checks. Git commits identify that assistance. Generated gRPC stubs come from Grpc.Tools. External libraries are listed above. No other student's code, evidence or tests were used. The [security advisory](https://github.com/advisories/GHSA-jhxf-6qff-p2jg) informed the package update. Review the code, reproduce the evidence yourself and check permitted assistance and disclosure with the course team. An individual demonstration remains required.
