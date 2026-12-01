using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;

namespace OutboundCall;

// Makes the courier slow, failing or late, sends the same requests to the shop's three kinds of call
// and prints what the courier saw. The counts are checked: anything unexpected is reported
// and the process exits with code 1. The seconds are only printed.
public static class Demo
{
    private const int Customers = 20;

    public static async Task<int> RunAsync(string shopUrl, string courierUrl)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        using var courier = new HttpClient { BaseAddress = new Uri(courierUrl) };
        using var shop = new HttpClient { BaseAddress = new Uri(shopUrl), Timeout = TimeSpan.FromMinutes(3) };
        await WaitAsync(courier);
        await WaitAsync(shop);

        // One client per customer, each with an open connection, so that their requests really leave together.
        var customers = Enumerable.Range(0, Customers)
            .Select(_ => new HttpClient { BaseAddress = new Uri(shopUrl), Timeout = TimeSpan.FromMinutes(3) }).ToArray();
        foreach (var customer in customers) (await customer.GetAsync("/health")).EnsureSuccessStatusCode();

        var unexpected = new List<string>();

        Console.WriteLine($"1. The courier takes 5 s to answer. {Customers} customers ask for a delivery quote.");
        foreach (var (label, path) in new[] { ("bare call", "/bare"), ("checked call", "/checked") })
        {
            await ResetAsync(courier, shop, "slow", 5000);
            var watch = Stopwatch.StartNew();
            var quotes = await Task.WhenAll(customers.Select(c => c.GetFromJsonAsync<Quote>($"{path}/quotes/1000")));
            var seconds = watch.Elapsed.TotalSeconds;

            var estimated = quotes.Count(q => q!.Estimated);
            var note = estimated == 0 ? "everyone waited for the courier" : "the standard rate, marked as an estimate";
            Console.WriteLine($"   {label + ":",-14} {Customers} answers after {seconds,4:F1} s, {estimated,2} of them estimates   <- {note}");
            if (estimated != (path == "/bare" ? 0 : Customers)) unexpected.Add($"{path}: {estimated} estimates");
        }

        Console.WriteLine();
        Console.WriteLine("2. The courier is failing: every request gets a 503. 40 quotes, one after another.");
        foreach (var (label, path) in new[] { ("retry loop", "/retrying"), ("checked call", "/checked") })
        {
            await ResetAsync(courier, shop, "down");
            for (var i = 0; i < 40; i++)
            {
                using var response = await shop.GetAsync($"{path}/quotes/1000");
            }

            var requests = (await StatsAsync(courier)).Requests;
            var note = path == "/retrying" ? "four for every quote" : "then the circuit opened and the shop stopped asking";
            Console.WriteLine($"   {label + ":",-14} {requests,3} requests reached the failing courier   <- {note}");
            if (path == "/retrying" && requests != 160) unexpected.Add($"{path}: {requests} requests, expected 160");
            if (path == "/checked" && requests >= 80) unexpected.Add($"{path}: {requests} requests, expected far fewer than 160");
        }

        Console.WriteLine();
        Console.WriteLine("3. The courier books the pickup but answers after 1.5 s the first time. 10 orders, one pickup each.");
        foreach (var (label, path, firstOrder) in new[] { ("retry loop", "/retrying", 100), ("checked call", "/checked", 200) })
        {
            await ResetAsync(courier, shop, "late-first", 1500);
            var confirmed = 0;
            for (var order = firstOrder; order < firstOrder + 10; order++)
            {
                using var response = await shop.PostAsync($"{path}/orders/{order}/pickup", null);
                if (response.IsSuccessStatusCode) confirmed++;
            }

            var pickups = (await StatsAsync(courier)).Pickups;
            var note = pickups == 10 ? "the retry carried the same key" : "the courier comes twice for every parcel";
            Console.WriteLine($"   {label + ":",-14} {confirmed} orders confirmed, {pickups} pickups booked   <- {note}");
            if (confirmed != 10) unexpected.Add($"{path}: {confirmed} orders confirmed, expected 10");
            if (pickups != (path == "/retrying" ? 20 : 10)) unexpected.Add($"{path}: {pickups} pickups");
        }

        Console.WriteLine();
        Console.WriteLine($"4. A quote takes the courier 2 s. {Customers} customers ask and close the page after 0.2 s.");
        foreach (var (label, path) in new[] { ("bare call", "/bare"), ("checked call", "/checked") })
        {
            await ResetAsync(courier, shop, "slow", 2000);
            await Task.WhenAll(customers.Select(async c =>
            {
                using var gone = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
                try
                {
                    using var response = await c.GetAsync($"{path}/quotes/1000", gone.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }));

            await Task.Delay(3000); // long enough for the courier to finish whatever it is still doing
            var finished = (await StatsAsync(courier)).QuotesFinished;
            var note = finished == 0 ? "the courier stopped when the customers left" : "work that nobody was waiting for";
            Console.WriteLine($"   {label + ":",-14} the courier finished {finished,2} quotes   <- {note}");
            if (finished != (path == "/bare" ? Customers : 0)) unexpected.Add($"{path}: the courier finished {finished} quotes");
        }

        await ResetAsync(courier, shop, "ok");
        foreach (var customer in customers) customer.Dispose();

        if (unexpected.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("UNEXPECTED:");
            foreach (var line in unexpected) Console.WriteLine($"   {line}");
            return 1;
        }

        return 0;
    }

    // A clean courier in the given mode. Before the mode is set, one checked call goes through
    // while the courier is healthy: if an earlier step opened the shop's circuit breaker, that call closes it.
    private static async Task ResetAsync(HttpClient courier, HttpClient shop, string mode, int ms = 0)
    {
        await Task.Delay(1500); // longer than the breaker stays open
        (await courier.PostAsync("/admin/reset", null)).EnsureSuccessStatusCode();
        (await shop.GetAsync("/checked/quotes/1000")).EnsureSuccessStatusCode();
        (await courier.PostAsync("/admin/reset", null)).EnsureSuccessStatusCode();
        (await courier.PostAsync($"/admin/mode/{mode}?ms={ms}", null)).EnsureSuccessStatusCode();
    }

    private static async Task<CourierStats> StatsAsync(HttpClient courier) =>
        (await courier.GetFromJsonAsync<CourierStats>("/admin/stats"))!;

    private static async Task WaitAsync(HttpClient http)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            try
            {
                using var response = await http.GetAsync("/health");
                if (response.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException)
            {
            }

            await Task.Delay(500);
        }

        throw new InvalidOperationException($"{http.BaseAddress} did not start.");
    }
}
