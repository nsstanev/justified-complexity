using System.Diagnostics;
using System.Net.Http.Json;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace OutboundCall;

// 1. The call everyone writes first. HttpClient's defaults: a 100-second timeout, no retry, no cancellation.
public sealed class BareCourier(HttpClient http)
{
    public async Task<Quote> QuoteAsync(string postcode)
    {
        return (await http.GetFromJsonAsync<Quote>($"/quotes/{postcode}"))!;
    }
}

// 2. The fix everyone writes next: a short timeout (set on the HttpClient in Program.cs) and a retry loop.
public sealed class RetryingCourier(HttpClient http)
{
    private const int Attempts = 4;

    public Task<Quote> QuoteAsync(string postcode, CancellationToken ct) =>
        RetryAsync(async () => (await http.GetFromJsonAsync<Quote>($"/quotes/{postcode}", ct))!);

    public Task<Pickup> BookPickupAsync(int orderId, CancellationToken ct) =>
        RetryAsync(async () =>
        {
            using var response = await http.PostAsJsonAsync("/pickups", new PickupRequest(orderId), ct);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<Pickup>(ct))!;
        });

    // Tries again at once, on any failure, for reads and writes alike.
    private static async Task<T> RetryAsync<T>(Func<Task<T>> call)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (Exception ex) when (attempt < Attempts && ex is HttpRequestException or TaskCanceledException)
            {
            }
        }
    }
}

// 3. The call after the checklist. The timeout, the retries with backoff and the circuit breaker
// are configured on the HttpClient in Program.cs. This class adds the key, the token and the log line.
public sealed class CheckedCourier(HttpClient http, ILogger<CheckedCourier> log)
{
    public Task<Quote> QuoteAsync(string postcode, CancellationToken ct) =>
        CallAsync("quote", postcode, async () => (await http.GetFromJsonAsync<Quote>($"/quotes/{postcode}", ct))!, ct);

    public Task<Pickup> BookPickupAsync(int orderId, CancellationToken ct) =>
        CallAsync("pickup", $"order {orderId}", async () =>
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/pickups")
            {
                Content = JsonContent.Create(new PickupRequest(orderId)),
            };

            // Made from the order, so every retry of this booking carries the same key,
            // whether the handler retries it or the customer presses the button again.
            request.Headers.Add("Idempotency-Key", $"pickup-for-order-{orderId}");

            using var response = await http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<Pickup>(ct))!;
        }, ct);

    private async Task<T> CallAsync<T>(string operation, string subject, Func<Task<T>> call, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            return await call();
        }
        catch (Exception ex) when (IsNoAnswer(ex) && !ct.IsCancellationRequested)
        {
            // Which call, for what, how it ended and how long we waited. Enough to find it at the courier's end.
            log.LogWarning("Courier {Operation} for {Subject} failed: {Outcome} after {ElapsedMs} ms",
                operation, subject, Describe(ex), watch.ElapsedMilliseconds);
            throw;
        }
    }

    public static bool IsNoAnswer(Exception ex) =>
        ex is HttpRequestException or TimeoutRejectedException or BrokenCircuitException;

    private static string Describe(Exception ex) => ex switch
    {
        TimeoutRejectedException => "timed out",
        BrokenCircuitException => "not sent, the circuit is open",
        HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
        _ => ex.GetType().Name,
    };
}

public static class ShopEndpoints
{
    public static void MapShop(this WebApplication app)
    {
        // No token is taken, so none is passed on. The call goes on after the customer has left.
        app.MapGet("/bare/quotes/{postcode}", async (string postcode, BareCourier courier) =>
            Results.Ok(await courier.QuoteAsync(postcode)));

        app.MapGet("/retrying/quotes/{postcode}", async (string postcode, RetryingCourier courier, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await courier.QuoteAsync(postcode, ct));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }
        });

        app.MapPost("/retrying/orders/{orderId:int}/pickup", async (int orderId, RetryingCourier courier, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await courier.BookPickupAsync(orderId, ct));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                return Results.StatusCode(StatusCodes.Status502BadGateway);
            }
        });

        // A quote has a sensible answer when the courier gives none: the standard rate, marked as an estimate.
        app.MapGet("/checked/quotes/{postcode}", async (string postcode, CheckedCourier courier, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await courier.QuoteAsync(postcode, ct));
            }
            catch (Exception ex) when (CheckedCourier.IsNoAnswer(ex) && !ct.IsCancellationRequested)
            {
                return Results.Ok(Quote.Standard(postcode));
            }
        });

        // A booking has no such answer. "We don't know yet" is the honest one, and the key makes trying again safe.
        app.MapPost("/checked/orders/{orderId:int}/pickup", async (int orderId, CheckedCourier courier, CancellationToken ct) =>
        {
            try
            {
                return Results.Ok(await courier.BookPickupAsync(orderId, ct));
            }
            catch (Exception ex) when (CheckedCourier.IsNoAnswer(ex) && !ct.IsCancellationRequested)
            {
                return Results.Problem(
                    title: "The pickup is not confirmed yet",
                    detail: "The courier did not answer. Trying again is safe: it will not book a second pickup.",
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
    }
}
