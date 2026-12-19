using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

sealed class Subscriber : IDisposable
{
    readonly ClientWebSocket ws = new();
    Task<JsonNode>? pending;
    public async Task Open(Uri url, string token)
    {
        ws.Options.SetRequestHeader("Authorization", "Bearer " + token);
        await ws.ConnectAsync(url, new CancellationTokenSource(6000).Token);
        await Send("invalid");
        if ((await Next())["error"] == null) throw new Exception("Missing subscription error");
        await Send("4340-R1");
        if ((string?) (await Next())["subscribed"] != "4340-R1") throw new Exception("Missing acknowledgement");
        Console.WriteLine("WS invalid subscription rejected, subscribed to 4340-R1");
    }
    Task Send(string id) => ws.SendAsync(Encoding.UTF8.GetBytes("{\"resourceId\":\"" + id + "\"}"),
        WebSocketMessageType.Text, true, CancellationToken.None);
    async Task<JsonNode> Read()
    {
        var bytes = new byte[4096];
        int count = 0;
        WebSocketReceiveResult chunk;
        do {
            chunk = await ws.ReceiveAsync(new ArraySegment<byte>(bytes,count,bytes.Length-count), CancellationToken.None);
            count += chunk.Count;
        } while (!chunk.EndOfMessage);
        return JsonNode.Parse(bytes.AsSpan(0,count))!;
    }
    public async Task Quiet()
    {
        pending ??= Read();
        if (await Task.WhenAny(pending, Task.Delay(300)) == pending)
            throw new Exception("Unexpected event: " + await pending);
    }
    public async Task<JsonNode> Next()
    {
        var msg = await (pending ?? Read()).WaitAsync(TimeSpan.FromSeconds(6));
        pending = null;
        return msg;
    }
    public async Task Watch()
    {
        while (true) Console.WriteLine(await Read());
    }
    public void Dispose() => ws.Dispose();
}
