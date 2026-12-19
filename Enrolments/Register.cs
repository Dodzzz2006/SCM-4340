using Training;
using Grpc.Core;
using System.Text.Json.Serialization;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
record Create(string Team, string ResourceId, int Seats);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
record Edit(int Seats);
record Entry(string TransactionId, string Team, string ResourceId, int Seats);
record Pending(Change Change, Entry Entry);

class Register(Seats.SeatsClient client, Rules rules, Feed feed)
{
    readonly SemaphoreSlim gate = new(1);
    readonly Dictionary<string, Entry> active = new();
    Pending? pending;
    static DateTime Deadline => DateTime.UtcNow.AddSeconds(3);
    static IResult Error(int status, string error) => Results.Json(new { error }, statusCode:status);

    public async Task<int> Read(string resource)
    {
        await gate.WaitAsync();
        try
        {
            await Reconcile();
            return await Available(resource);
        }
        finally { gate.Release(); }
    }

    async Task<int> Available(string resource) =>
        (await client.AvailabilityAsync(new Course { ResourceId = resource }, deadline:Deadline)).RemainingCapacity;

    // Retry an uncertain write with its original operation ID before serving more state.
    async Task Reconcile()
    {
        if (pending is null) return;
        var (change, row) = pending;
        Balance result;
        try { result = await client.ApplyAsync(change, deadline:Deadline); }
        catch (RpcException ex) when (ex.StatusCode is StatusCode.InvalidArgument or StatusCode.NotFound
            or StatusCode.FailedPrecondition or StatusCode.AlreadyExists ||
            ex.StatusCode == StatusCode.ResourceExhausted && ex.Status.Detail == "Insufficient capacity")
        {
            pending = null;
            throw;
        }
        if (change.Kind == ActionKind.Release) active.Remove(row.TransactionId);
        else active[row.TransactionId] = row;
        pending = null;
        feed.Publish(row, change.Kind, result.RemainingCapacity);
    }

    public async Task<IResult> Handle(string? id = null, Create? create = null, Edit? edit = null, bool cancel = false)
    {
        await gate.WaitAsync();
        try
        {
            await Reconcile();
            Entry row;
            if (create != null)
            {
                if (string.IsNullOrWhiteSpace(create.Team) || string.IsNullOrWhiteSpace(create.ResourceId))
                    return Error(400, "Team and resourceId are required");
                row = new(Guid.NewGuid().ToString(), create.Team.Trim(), create.ResourceId, create.Seats);
            }
            else
            {
                if (id == null || !active.TryGetValue(id, out var original)) return Error(404, "Enrolment not found");
                if (!cancel && edit == null) return Results.Ok(original);
                row = edit == null ? original : original with { Seats = edit.Seats };
            }
            if (!rules.Valid(row.Seats)) return Error(400, $"Use 1 to {rules.MaximumSeats} seats");
            if (active.Values.Any(x => x.TransactionId != row.TransactionId && x.ResourceId == row.ResourceId &&
                StringComparer.OrdinalIgnoreCase.Equals(x.Team, row.Team))) return Error(409, "Already enrolled");

            // Read-only probe rejects a disconnected dependency before submitting any write.
            await Available(row.ResourceId);
            pending = new(new Change {
                TransactionId = row.TransactionId, ResourceId = row.ResourceId, OperationId = Guid.NewGuid().ToString(),
                Kind = cancel ? ActionKind.Release : edit != null ? ActionKind.Adjust : ActionKind.Reserve,
                Seats = cancel ? 0 : row.Seats
            }, row);
            await Reconcile();
            return create != null ? Results.Created("/enrolments/" + row.TransactionId, row) : Results.Ok(row);
        }
        catch (RpcException e)
        {
            if (pending != null) return Error(503, "Outcome pending reconciliation. Check state before retrying.");
            return e.StatusCode switch
            {
                StatusCode.NotFound => Error(404, "Unknown course"),
                StatusCode.InvalidArgument => Error(400, "Invalid change"),
                StatusCode.ResourceExhausted or StatusCode.FailedPrecondition or StatusCode.AlreadyExists
                    => Error(409, e.Status.Detail),
                _ => Error(503, "Capacity unavailable")
            };
        }
        finally { gate.Release(); }
    }
}
