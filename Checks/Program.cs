using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Grpc.Net.Client;
using Grpc.Core;
using Training;

var mode = args.FirstOrDefault() ?? "all";
bool remote = mode is "smoke" or "watch";
string root = remote ? "http://127.0.0.1:5101" : "http://127.0.0.1:5211";
var wsUrl = new Uri(root.Replace("http:", "ws:") + "/ws");
using var http = new HttpClient { BaseAddress = new Uri(root), Timeout = TimeSpan.FromSeconds(12) };
if (!remote) Environment.SetEnvironmentVariable("SigningKey", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
byte[] key = Convert.FromBase64String(Environment.GetEnvironmentVariable("SigningKey")!);
string Token(string role = "User", string iss = "training", string aud = "enrolments", int minutes = 10, bool bad = false)
{
    string Part(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+','-').Replace('/','_');
    string data = Part(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" })) + "." +
        Part(JsonSerializer.SerializeToUtf8Bytes(new { role, iss, aud, exp = DateTimeOffset.UtcNow.AddMinutes(minutes).ToUnixTimeSeconds() }));
    return data + "." + Part(HMACSHA256.HashData(bad ? RandomNumberGenerator.GetBytes(32) : key, Encoding.ASCII.GetBytes(data)));
}
string user = Token(), admin = Token("Administrator");
const string r1 = "4340-R1", r2 = "4340-R2";
void Assert(bool ok, string label)
{
    if (!ok) throw new Exception(label);
}
async Task Ready(string path = "/ready")
{
    for (int i = 0; i < 45; i++) {
        try { if ((await http.GetAsync(path)).IsSuccessStatusCode) return; }
        catch (HttpRequestException) { } catch (TaskCanceledException) { }
        await Task.Delay(300);
    }
    throw new Exception("Not ready: " + path);
}
async Task<JsonNode> Rest(string verb, int status, string id = "", object? body = null, string? token = null)
{
    using var request = new HttpRequestMessage(new HttpMethod(verb), "/enrolments" + (id == "" ? "" : "/" + id));
    if (token != "") request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? user);
    if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
    using var response = await http.SendAsync(request);
    var text = await response.Content.ReadAsStringAsync();
    Assert((int)response.StatusCode == status, $"{verb} expected {status}, got {response.StatusCode}: {text}");
    var json = JsonNode.Parse(text)!;
    if (status >= 400) Assert(json["error"] != null, "Error envelope missing");
    else {
        Assert(Guid.TryParse((string?)json["transactionId"],out _), "Missing UUID");
        if (id != "") Assert(id == (string?)json["transactionId"], "Wrong transaction");
    }
    return json;
}
Task<JsonNode> Post(object count, int status = 201, string course = r1, string team = "Team-A") =>
    Rest("POST",status,body:new { team,resourceId=course,seats=count });
Task<JsonNode> Put(string id, object seats, int status = 200) => Rest("PUT",status,id,new { seats },admin);
Task<JsonNode> Delete(string id, int status = 200) => Rest("DELETE",status,id,token:admin);

async Task Soap(int expected, string course = r1, bool fault = false)
{
    using var msg = new HttpRequestMessage(HttpMethod.Post,"/soap");
    msg.Headers.Add("SOAPAction","\"urn:training/GetAvailability\"");
    msg.Content = new StringContent(File.ReadAllText("clients/get.xml").Replace(r1,course),Encoding.UTF8,"text/xml");
    using var response = await http.SendAsync(msg);
    var text = await response.Content.ReadAsStringAsync();
    Assert(response.Version == System.Net.HttpVersion.Version11 && response.Content.Headers.ContentType?.MediaType == "text/xml"
        && (int)response.StatusCode == (fault ? 500 : 200), "SOAP transport: " + text);
    XNamespace s = "http://schemas.xmlsoap.org/soap/envelope/", t = "urn:training";
    var body = XDocument.Parse(text).Element(s+"Envelope")?.Element(s+"Body");
    if (fault) Assert(body?.Element(s+"Fault")?.Element("faultstring")?.Value == "Unknown course", text);
    else Assert((int?)body?.Element(t+"GetAvailabilityResponse")?.Element(t+"GetAvailabilityResult") == expected,text);
    if (mode == "all" && (fault || expected == 4357 || expected == 4360)) {
        Directory.CreateDirectory("evidence");
        File.WriteAllText("evidence/soap-" + (fault ? "fault" : expected.ToString()) + ".xml",text);
    }
}
async Task State(Subscriber sub, string id, int count, int left, string? kind = null)
{
    if (id != "") {
        var entry = await Rest("GET",count == 0 ? 404 : 200,id);
        if (count != 0) Assert((int?)entry["seats"] == count && (string?)entry["resourceId"] == r1 &&
            (string?)entry["team"] == "Team-A","Stored enrolment changed");
    }
    await Soap(left);
    if (kind != null) {
        var e = await sub.Next();
        Assert((string?)e["transactionId"] == id && (string?)e["resourceId"] == r1 &&
            (string?)e["eventType"] == kind && (int?)e["remainingCapacity"] == left, e.ToString());
    }
    await sub.Quiet();
    Console.WriteLine($"SOAP {left} WS {kind ?? "none (300ms)"} id={id} activeSeats={count}");
}
async Task Baseline(Subscriber sub)
{
    Console.Write("01 initial "); await State(sub,"",0,4360);
    var created = await Post(3);
    string id = (string)created["transactionId"]!;
    Console.Write("02 POST 201 "); await State(sub,id,3,4357,"Created");
    await Post(3,409); Console.Write("03 duplicate 409 "); await State(sub,id,3,4357);
    await Put(id,5); Console.Write("04 PUT 200 "); await State(sub,id,5,4355,"Updated");
    await Put(id,6,400); Console.Write("05 PUT 400 "); await State(sub,id,5,4355);
    await Rest("DELETE",403,id); Console.Write("06 DELETE 403 "); await State(sub,id,5,4355);
    await Delete(id); Console.Write("07 DELETE 200 GET 404 "); await State(sub,id,0,4360,"Cancelled");
    await Delete(id,404); Console.Write("08 DELETE 404 "); await State(sub,id,0,4360);
    await Soap(0,"missing",true);
    Console.WriteLine("SOAP 1.1 Fault 500 Unknown course");
    string again = (string)(await Post(1))["transactionId"]!;
    Assert(id != again,"Reused ID");
    await State(sub,again,1,4359,"Created");
    await Delete(again); await State(sub,again,0,4360,"Cancelled");
}

async Task Security(Subscriber sub)
{
    var id = (string)(await Post(1))["transactionId"]!;
    await State(sub,id,1,4359,"Created");
    foreach (var (label,token) in new[] { ("missing",""), ("malformed","broken"), ("signature",Token(bad:true)),
        ("expired",Token(minutes:-1)), ("issuer",Token(iss:"other")), ("audience",Token(aud:"other")) }) {
        await Rest("DELETE",401,id,token:token);
        using var ws = new ClientWebSocket();
        ws.Options.CollectHttpResponseDetails = true;
        if (token != "") ws.Options.SetRequestHeader("Authorization","Bearer " + token);
        try { await ws.ConnectAsync(wsUrl,new CancellationTokenSource(5000).Token); throw new Exception("Upgrade allowed"); }
        catch (WebSocketException) { Assert((int)ws.HttpStatusCode == 401,"Handshake status"); }
        Console.Write($"JWT {label} REST/WS 401 "); await State(sub,id,1,4359);
    }
    await Rest("PUT",403,id,new { seats=2 }); Console.Write("User PUT 403 "); await State(sub,id,1,4359);
    foreach (var body in new object[] { new { team="B", seats=2 },new {resourceId=r2,seats=2},new {seats=1.5}, new {seats=0} }) {
        await Rest("PUT",400,id,body,admin); Console.Write("Immutable or invalid PUT 400 "); await State(sub,id,1,4359);
    }
}

async Task Extra(Subscriber sub)
{
    foreach (var n in new double[]{-1,0,1.5,6}) {
        await Post(n,400); Console.Write($"POST {n} 400 "); await State(sub,"",0,4360);
    }
    await Post(1,404,"unknown"); Console.Write("Unknown course 404 "); await State(sub,"",0,4360);
    var id = (string)(await Post(5))["transactionId"]!;
    await State(sub,id,5,4355,"Created");
    await Put(id,1); await State(sub,id,1,4359,"Updated");
    await Post(1,course:r2);
    await Soap(4364,r2); Console.Write("Same team R2 "); await State(sub,id,1,4359);
    await Soap(4370,"4340-R3");
    await Delete(id); await State(sub,id,0,4360,"Cancelled");
    var results = await Task.WhenAll(Enumerable.Range(0,10).Select(async _ => {
        using var req = new HttpRequestMessage(HttpMethod.Post,"/enrolments");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer",user);
        req.Content = new StringContent("{\"team\":\"Team-A\",\"resourceId\":\"4340-R1\",\"seats\":3}",Encoding.UTF8,"application/json");
        using var res = await http.SendAsync(req);
        Assert((int)res.StatusCode is 201 or 409,"Unexpected concurrent result");
        return (string?)JsonNode.Parse(await res.Content.ReadAsStringAsync())!["transactionId"];
    }));
    id = results.Single(x => x != null)!;
    Console.Write("10 concurrent requests, one winner "); await State(sub,id,3,4357,"Created");
}

async Task LedgerChecks(Subscriber sub)
{
    await Post(3,409); Console.Write("2 available, 3 requested 409 "); await State(sub,"",0,2);
    var id = (string)(await Post(1))["transactionId"]!;
    await State(sub,id,1,1,"Created");
    await Put(id,3,409); await State(sub,id,1,1);
    await Delete(id); await State(sub,id,0,2,"Cancelled");
    using var channel = GrpcChannel.ForAddress("http://127.0.0.1:5212");
    var b = new Seats.SeatsClient(channel);
    Change Request(int n) => new() { OperationId=Guid.NewGuid().ToString(),TransactionId=Guid.NewGuid().ToString(),
        ResourceId=r1, Kind=ActionKind.Reserve,Seats=n };
    async Task Reject(Change req, StatusCode code, int left) {
        try { await b.ApplyAsync(req); throw new Exception("Accepted invalid gRPC"); }
        catch (RpcException e) { Assert(e.StatusCode == code,e.Message); }
        await Soap(left);
    }
    await Reject(Request(-1),StatusCode.InvalidArgument,2);
    await Reject(Request(6),StatusCode.InvalidArgument,2);
    var changes = Enumerable.Range(0,8).Select(_ => Request(2)).ToArray();
    var outcomes = await Task.WhenAll(changes.Select(async c => {
        try { await b.ApplyAsync(c); return c; }
        catch (RpcException ex) when(ex.StatusCode == StatusCode.ResourceExhausted) { return null; }
    }));
    var won = outcomes.Single(c => c != null)!;
    await b.ApplyAsync(won);
    await Soap(0);
    var release = won.Clone();
    release.Kind = ActionKind.Release;
    release.Seats = 0;
    await Reject(release,StatusCode.AlreadyExists,0);
    release.OperationId = Guid.NewGuid().ToString();
    await b.ApplyAsync(release);
    await b.ApplyAsync(release);
    release.OperationId = Guid.NewGuid().ToString();
    await Reject(release,StatusCode.FailedPrecondition,2);
    Console.WriteLine("gRPC concurrent reserves, idempotent replay, invalid quantity and duplicate release passed");
}

if (mode == "watch") {
    using var watch = new Subscriber();
    await watch.Open(wsUrl,user);
    await watch.Watch();
    return;
}
foreach (var scenario in mode == "all" ? new[]{"baseline","extra","security","small","outage","boundary"} : new[]{mode}) {
    Console.WriteLine("CASE " + scenario);
    using var fixture = remote ? null : new Fixture(scenario=="small",scenario=="outage");
    await Ready(scenario=="outage" ? "/openapi.json" : "/ready");
    using var sub = new Subscriber();
    await sub.Open(wsUrl,user);
    switch(scenario) {
        case "baseline": case "smoke": await Baseline(sub); break;
        case "extra": await Extra(sub); break;
        case "security": await Security(sub); break;
        case "small": await LedgerChecks(sub); break;
        case "outage":
            await Post(3,503); await sub.Quiet();
            Console.WriteLine("B process absent: POST 503, quiet");
            fixture!.StartB(); await Ready(); await State(sub,"",0,4360);
            var id = (string)(await Post(3))["transactionId"]!;
            await State(sub,id,3,4357,"Created");
            fixture.Disconnect();
            await Put(id,5,503); await sub.Quiet();
            await Delete(id,503); await sub.Quiet();
            await Post(1,503,team:"Other"); await sub.Quiet();
            await Rest("GET",200,id);
            fixture.Connect(); await Ready();
            Console.Write("TCP outage PUT DELETE POST 503, restored without reset "); await State(sub,id,3,4357);
            await Post(1,409); await State(sub,id,3,4357);
            break;
        case "boundary":
            int max = JsonNode.Parse(File.ReadAllText("assignment-config.json"))!["maximumSeats"]!.GetValue<int>();
            await Post(max+1,400); await State(sub,"",0,4360);
            string tx = (string)(await Post(max))["transactionId"]!;
            await State(sub,tx,max,4360-max,"Created");
            await Put(tx,max+1,400); await State(sub,tx,max,4360-max);
            Console.WriteLine($"PASS {max} accepted, {max+1} rejected on POST and PUT");
            break;
        default: throw new Exception("Unknown case");
    }
    Console.WriteLine("PASS " + scenario);
}
