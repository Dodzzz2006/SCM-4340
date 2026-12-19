using Grpc.Core;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Training;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(k => k.ConfigureEndpointDefaults(e => e.Protocols = HttpProtocols.Http2));
builder.WebHost.UseUrls(builder.Configuration["Listen"] ?? "http://127.0.0.1:5102");
builder.Services.AddGrpc();
builder.Services.AddSingleton(new Ledger(Rules.Load()));
var app = builder.Build();
app.MapGrpcService<CapacityService>();
app.Run();

class CapacityService(Ledger ledger) : Seats.SeatsBase
{
    public override Task<Balance> Availability(Course request, ServerCallContext context) =>
        Task.FromResult(ledger.Read(request.ResourceId));
    public override Task<Balance> Apply(Change request, ServerCallContext context) =>
        Task.FromResult(ledger.Apply(request));
}

class Ledger(Rules rules)
{
    readonly object gate = new();
    readonly Dictionary<string, (string Course, int Count)> reservations = new();
    readonly Dictionary<string, (Change Request, int Left)> receipts = new();
    static RpcException Reject(StatusCode code, string error) => new(new Status(code, error));

    public Balance Read(string id)
    {
        lock (gate)
            return rules.Resources.TryGetValue(id, out var left)
                ? new Balance { RemainingCapacity = left }
                : throw Reject(StatusCode.NotFound, "Unknown course");
    }

    public Balance Apply(Change c)
    {
        lock (gate)
        {
            if (!Guid.TryParseExact(c.OperationId, "D", out _) || !Guid.TryParseExact(c.TransactionId, "D", out _))
                throw Reject(StatusCode.InvalidArgument, "Expected UUIDs");
            if (receipts.TryGetValue(c.OperationId, out var previous))
                return previous.Request.Equals(c) ? new Balance { RemainingCapacity = previous.Left }
                    : throw Reject(StatusCode.AlreadyExists, "Operation ID reused");

            int left = Read(c.ResourceId).RemainingCapacity;
            bool exists = reservations.TryGetValue(c.TransactionId, out var old);
            if (c.Kind is not (ActionKind.Reserve or ActionKind.Adjust or ActionKind.Release) ||
                (c.Kind == ActionKind.Release ? c.Seats != 0 : !rules.Valid(c.Seats)))
                throw Reject(StatusCode.InvalidArgument, "Invalid change");
            // A zero-seat tombstone prevents a second release or reuse of a cancelled ID.
            if (c.Kind == ActionKind.Reserve ? exists : !exists || old.Course != c.ResourceId || old.Count == 0)
                throw Reject(StatusCode.FailedPrecondition, "Reservation conflict");
            int after = left + old.Count - c.Seats;
            if (after < 0) throw Reject(StatusCode.ResourceExhausted, "Insufficient capacity");
            rules.Resources[c.ResourceId] = after;
            reservations[c.TransactionId] = (c.ResourceId, c.Seats);
            receipts.Add(c.OperationId, (c.Clone(), after));
            return new Balance { RemainingCapacity = after };
        }
    }
}
