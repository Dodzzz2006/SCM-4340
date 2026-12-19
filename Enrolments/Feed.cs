using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Training;

class Feed(Rules rules)
{
    readonly ConcurrentDictionary<Channel<object>,string> listeners = new();
    public void Publish(Entry row, ActionKind kind, int remainingCapacity)
    {
        string eventType = kind switch { ActionKind.Reserve => "Created", ActionKind.Adjust => "Updated", _ => "Cancelled" };
        foreach (var (queue, id) in listeners)
            if (id == row.ResourceId && !queue.Writer.TryWrite(new {
                transactionId = row.TransactionId, resourceId = id, eventType, remainingCapacity
            })) queue.Writer.TryComplete();
    }

    public async Task Connect(HttpContext c)
    {
        if (!c.WebSockets.IsWebSocketRequest) { c.Response.StatusCode = 400; return; }
        using var socket = await c.WebSockets.AcceptWebSocketAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(c.RequestAborted);
        var queue = Channel.CreateBounded<object>(64);
        try
        {
            await Task.WhenAny(Receive(), Send());
        }
        finally
        {
            stop.Cancel();
            listeners.TryRemove(queue, out _);
            socket.Abort();
        }

        async Task Send()
        {
            await foreach (var item in queue.Reader.ReadAllAsync(stop.Token))
                await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(item), WebSocketMessageType.Text, true, stop.Token);
        }
        async Task Receive()
        {
            byte[] buffer = new byte[2048];
            while (!stop.IsCancellationRequested)
            {
                int used = 0;
                WebSocketReceiveResult part;
                do {
                    if (used == buffer.Length) return;
                    part = await socket.ReceiveAsync(new ArraySegment<byte>(buffer,used,buffer.Length-used), stop.Token);
                    if (part.MessageType != WebSocketMessageType.Text) return;
                    used += part.Count;
                } while (!part.EndOfMessage);
                try
                {
                    var msg = JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0,used));
                    if (msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("resourceId", out var field) &&
                        field.ValueKind == JsonValueKind.String && field.GetString() is string id && rules.Resources.ContainsKey(id))
                    {
                        listeners[queue] = id;
                        await queue.Writer.WriteAsync(new { subscribed = id }, stop.Token);
                        continue;
                    }
                }
                catch (JsonException) { }
                await queue.Writer.WriteAsync(new { error = "Send JSON with a known resourceId" }, stop.Token);
            }
        }
    }
}
