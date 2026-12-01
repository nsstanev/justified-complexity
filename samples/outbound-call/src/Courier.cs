using System.Collections.Concurrent;

namespace OutboundCall;

public sealed record Quote(string Postcode, decimal Price, bool Estimated)
{
    // What the shop shows when the courier does not answer in time.
    public static Quote Standard(string postcode) => new(postcode, 6.90m, Estimated: true);
}

public sealed record PickupRequest(int OrderId);

public sealed record Pickup(Guid Id, int OrderId);

public sealed record CourierStats(long Requests, long QuotesFinished, int Pickups);

// The courier's state: how it behaves right now, and what it has done. All of it in memory.
public sealed class CourierState
{
    private long _requests;
    private long _quotesFinished;

    public string Mode { get; set; } = "ok"; // ok | slow | down | late-first
    public TimeSpan Delay { get; set; } = TimeSpan.Zero;

    public ConcurrentBag<Pickup> Pickups { get; } = [];
    public ConcurrentDictionary<string, Pickup> ByKey { get; } = new();
    public ConcurrentDictionary<int, bool> SeenOrders { get; } = new();

    public void CountRequest() => Interlocked.Increment(ref _requests);

    public void CountQuoteFinished() => Interlocked.Increment(ref _quotesFinished);

    public CourierStats Stats => new(Interlocked.Read(ref _requests), Interlocked.Read(ref _quotesFinished), Pickups.Count);

    public void Reset()
    {
        Mode = "ok";
        Delay = TimeSpan.Zero;
        Interlocked.Exchange(ref _requests, 0);
        Interlocked.Exchange(ref _quotesFinished, 0);
        Pickups.Clear();
        ByKey.Clear();
        SeenOrders.Clear();
    }
}

public static class CourierEndpoints
{
    public static void MapCourier(this WebApplication app)
    {
        // A delivery quote. Working it out takes as long as the current mode says.
        // The token is the request's: when the caller hangs up, the work stops.
        app.MapGet("/quotes/{postcode}", async (string postcode, CourierState state, CancellationToken ct) =>
        {
            state.CountRequest();
            if (state.Mode == "down")
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            if (state.Mode == "slow")
            {
                await Task.Delay(state.Delay, ct);
            }

            state.CountQuoteFinished();
            return Results.Ok(new Quote(postcode, 4.90m, Estimated: false));
        });

        // Books a courier to collect a parcel. A request that carries an Idempotency-Key it has seen before
        // gets the first pickup back and books nothing. A request without a key is always a new pickup.
        app.MapPost("/pickups", async (PickupRequest request, HttpContext http, CourierState state) =>
        {
            state.CountRequest();
            if (state.Mode == "down")
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }

            var key = http.Request.Headers["Idempotency-Key"].ToString();
            var pickup = key.Length > 0
                ? state.ByKey.GetOrAdd(key, _ => Book(state, request.OrderId))
                : Book(state, request.OrderId);

            // "late-first": the first request for an order is booked at once and answered late.
            // The delay ignores cancellation on purpose: the work is done, only the answer is slow.
            if (state.Mode == "late-first" && state.SeenOrders.TryAdd(request.OrderId, true))
            {
                await Task.Delay(state.Delay, CancellationToken.None);
            }

            return Results.Created($"/pickups/{pickup.Id}", pickup);
        });

        // For the demo: set the behaviour, read the counters, start again.
        app.MapPost("/admin/mode/{mode}", (string mode, int? ms, CourierState state) =>
        {
            state.Mode = mode;
            state.Delay = TimeSpan.FromMilliseconds(ms ?? 0);
            return Results.NoContent();
        });

        app.MapGet("/admin/stats", (CourierState state) => Results.Ok(state.Stats));

        app.MapPost("/admin/reset", (CourierState state) =>
        {
            state.Reset();
            return Results.NoContent();
        });
    }

    private static Pickup Book(CourierState state, int orderId)
    {
        var pickup = new Pickup(Guid.NewGuid(), orderId);
        state.Pickups.Add(pickup);
        return pickup;
    }
}
