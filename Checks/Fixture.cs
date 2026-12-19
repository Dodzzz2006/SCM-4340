using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

// Every local case gets new processes. The TCP relay can sever an established HTTP/2 link.
sealed class Fixture : IDisposable
{
    readonly List<Process> children = new();
    readonly List<TcpClient> sockets = new();
    TcpListener? relay;
    readonly string path = Path.GetTempFileName();
    public Fixture(bool small, bool disconnected)
    {
        try
        {
            var json = JsonNode.Parse(File.ReadAllText("assignment-config.json"))!;
            if (small) json["resources"]!["4340-R1"] = 2;
            File.WriteAllText(path, json.ToJsonString());
            if (!disconnected) StartB();
            Start("Enrolments", 5211);
        }
        catch { Dispose(); throw; }
    }

    public void StartB()
    {
        Start("Capacity", 5212);
        Connect();
    }

    void Start(string name, int port)
    {
        using (var check = new TcpListener(IPAddress.Loopback, port)) check.Start();
        var info = new ProcessStartInfo("dotnet", $"{name}/bin/Debug/net10.0/{name}.dll") {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = false
        };
        info.Environment["Listen"] = $"http://127.0.0.1:{port}";
        info.Environment["CapacityUrl"] = "http://127.0.0.1:5213";
        info.Environment["RULES_PATH"] = path;
        info.Environment["Logging__LogLevel__Default"] = "Warning";
        if (name == "Capacity") info.Environment.Remove("SigningKey");
        var child = Process.Start(info)!;
        children.Add(child);
        
    }

    public void Connect()
    {
        var listener = new TcpListener(IPAddress.Loopback, 5213);
        listener.Start();
        relay = listener;
        _ = Task.Run(async () => {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch { break; }
                lock (sockets) {
                    if (relay != listener) { client.Dispose(); break; }
                    sockets.Add(client);
                }
                _ = Forward(client);
            }
        });
    }

    static async Task Forward(TcpClient client)
    {
        using (client)
        using (var backend = new TcpClient())
        try {
            await backend.ConnectAsync(IPAddress.Loopback, 5212);
            var a = client.GetStream();
            var b = backend.GetStream();
            await Task.WhenAny(a.CopyToAsync(b), b.CopyToAsync(a));
        } catch (Exception) { client.Dispose(); }
    }

    public void Disconnect()
    {
        lock (sockets) {
            relay?.Stop();
            relay = null;
            foreach (var s in sockets) s.Dispose();
            sockets.Clear();
        }
    }

    public void Dispose()
    {
        Disconnect();
        foreach (var p in children) {
            if (!p.HasExited) p.Kill(true);
            p.WaitForExit();
            p.Dispose();
        }
        File.Delete(path);
    }
}
