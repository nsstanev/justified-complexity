using System.Diagnostics;
using System.Net.Http.Json;

namespace ServiceSplit;

// Sends the same requests to every shape and prints what each one costs.
// Steps 3 and 4 are checked: anything unexpected is reported and the process exits with code 1.
// Steps 1, 2 and 5 are timings. They change from run to run and are only printed.
public static class Demo
{
    private const int Statements = 4;
    private const int SlowMs = 50;

    public static async Task RunAsync(string[] urls)
    {
        if (urls.Length != 6)
        {
            Console.WriteLine("Usage: demo <monolith> <copy-a> <copy-b> <bookings> <bookings-outbox> <billing>");
            Environment.ExitCode = 2;
            return;
        }

        using var monolith = Client(urls[0]);
        using var copyA = Client(urls[1]);
        using var copyB = Client(urls[2]);
        using var split = Client(urls[3]);
        using var outbox = Client(urls[4]);
        using var billing = Client(urls[5]);
        foreach (var client in new[] { monolith, copyA, copyB, split, outbox, billing })
        {
            await WaitAsync(client);
        }

        var unexpected = new List<string>();
        var run = Guid.NewGuid().ToString("N")[..6]; // tags this run's rows, so the demo can be repeated
        var shapes = new[] { ("monolith", monolith), ("split, call", split), ("split, outbox", outbox) };

        // Warm up every path once, so that no step pays for JIT compilation or a first connection.
        foreach (var client in new[] { monolith, copyA, split, outbox })
        {
            for (var i = 0; i < 30; i++)
            {
                await BookAsync(client, $"{run}-warmup");
                await client.GetAsync($"/members/{Seed.MemberWithHistory}/bookings?lookup=each");
                await client.GetAsync($"/members/{Seed.MemberWithHistory}/bookings?lookup=batch");
            }
        }

        Console.WriteLine("1. One booking: save it and charge the fee. 300 requests, one at a time.");
        foreach (var (label, client) in shapes)
        {
            var times = new List<double>();
            for (var i = 0; i < 300; i++)
            {
                times.Add((await BookAsync(client, $"{run}-one")).Ms);
                await Task.Delay(5);
            }

            Console.WriteLine($"   {label + ":",-15} median {Median(times),5:0.0} ms, p95 {P95(times),5:0.0} ms");
        }

        Console.WriteLine();
        Console.WriteLine($"2. A page of {Seed.HistorySize} bookings, each with its charge. Median of 20 requests.");
        foreach (var (label, lookup) in new[] { ("one lookup per booking", "each"), ("one lookup per page", "batch") })
        {
            var line = $"   {label + ":",-24}";
            foreach (var (shape, client) in new[] { ("monolith", monolith), ("split", split) })
            {
                var times = new List<double>();
                for (var i = 0; i < 20; i++)
                {
                    var watch = Stopwatch.StartNew();
                    using var response = await client.GetAsync($"/members/{Seed.MemberWithHistory}/bookings?lookup={lookup}");
                    var rows = await response.Content.ReadFromJsonAsync<List<BookingRow>>() ?? [];
                    times.Add(watch.Elapsed.TotalMilliseconds);
                    if (rows.Count != Seed.HistorySize || rows.Any(r => !r.Charged))
                    {
                        unexpected.Add($"step 2, {shape}, {lookup}: expected {Seed.HistorySize} charged bookings, got {rows.Count(r => r.Charged)} of {rows.Count}");
                    }
                }

                line += $" {shape} {Median(times),6:0.0} ms  ";
            }

            Console.WriteLine(line);
        }

        Console.WriteLine();
        Console.WriteLine("3. Billing is down. 10 bookings.");
        Console.WriteLine("   monolith:       no such state. While the process is up, Billing is up");
        await SetModeAsync(billing, "down");
        var codes = await BookManyAsync(split, $"{run}-down-call", 10);
        var (saved, charged) = await CountAsync(split, billing, $"{run}-down-call");
        Console.WriteLine($"   split, call:    {Summary(codes)}. bookings {saved}, charges {charged}   <- nobody can book");
        if (codes.Any(c => c != 502) || saved != 0 || charged != 0) unexpected.Add("step 3, split with a call: expected 10 x 502 and nothing saved");

        codes = await BookManyAsync(outbox, $"{run}-down-outbox", 10);
        (saved, charged) = await CountAsync(outbox, billing, $"{run}-down-outbox");
        Console.WriteLine($"   split, outbox:  {Summary(codes)}. bookings {saved}, charges {charged}   <- booked; the charge waits");
        if (codes.Any(c => c != 201) || saved != 10 || charged != 0) unexpected.Add("step 3, split with an outbox: expected 10 x 201, 10 bookings and no charges yet");
        await SetModeAsync(billing, "ok");
        charged = await WaitForChargesAsync(billing, $"{run}-down-outbox", 10);
        Console.WriteLine($"                   Billing comes back. bookings {saved}, charges {charged}");
        if (charged != 10) unexpected.Add($"step 3, split with an outbox: expected 10 charges after Billing came back, got {charged}");

        Console.WriteLine();
        Console.WriteLine("4. Billing does its work but answers after 1.5 s. Bookings waits 0.5 s for it. 10 bookings.");
        await SetModeAsync(monolith, "slow");
        codes = await BookManyAsync(monolith, $"{run}-slow", 10);
        await SetModeAsync(monolith, "ok");
        (saved, charged) = await CountAsync(monolith, monolith, $"{run}-slow");
        Console.WriteLine($"   monolith:       {Summary(codes)}. bookings {saved}, charges {charged}   <- slow, and consistent");
        if (codes.Any(c => c != 201) || saved != 10 || charged != 10) unexpected.Add("step 4, monolith: expected 10 x 201, 10 bookings and 10 charges");

        await SetModeAsync(billing, "slow");
        codes = await BookManyAsync(split, $"{run}-slow-call", 10);
        charged = await WaitForChargesAsync(billing, $"{run}-slow-call", 10); // Billing finishes the charges nobody is waiting for
        saved = await split.GetFromJsonAsync<int>($"/admin/bookings/count?tag={run}-slow-call");
        Console.WriteLine($"   split, call:    {Summary(codes)}. bookings {saved}, charges {charged}   <- charged for bookings that do not exist");
        if (codes.Any(c => c != 504) || saved != 0 || charged != 10) unexpected.Add("step 4, split with a call: expected 10 x 504, 0 bookings and 10 charges");

        codes = await BookManyAsync(outbox, $"{run}-slow-outbox", 10);
        await WaitForChargesAsync(billing, $"{run}-slow-outbox", 10);
        await Task.Delay(3000); // room for the dispatcher's retries; a second charge would show up here
        (saved, charged) = await CountAsync(outbox, billing, $"{run}-slow-outbox");
        await SetModeAsync(billing, "ok");
        Console.WriteLine($"   split, outbox:  {Summary(codes)}. bookings {saved}, charges {charged}   <- delivered more than once, charged once");
        if (codes.Any(c => c != 201) || saved != 10 || charged != 10) unexpected.Add("step 4, split with an outbox: expected 10 x 201, 10 bookings and 10 charges");

        Console.WriteLine();
        Console.WriteLine($"5. Month end: {Statements} statements render while bookings keep arriving. Every shape has 2 CPUs in total.");
        await MonthEndAsync("monolith, 2 CPUs:", monolith, monolith, $"{run}-month");
        await MonthEndAsync("two copies of the monolith, 1 CPU each:", copyA, copyB, $"{run}-month");
        await MonthEndAsync("split, call, 1 CPU each:", split, billing, $"{run}-month-call");
        await MonthEndAsync("split, outbox, 1 CPU each:", outbox, billing, $"{run}-month-outbox");

        if (unexpected.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("UNEXPECTED");
            foreach (var line in unexpected)
            {
                Console.WriteLine($"   {line}");
            }

            Environment.ExitCode = 1;
        }
    }

    private static async Task<int> WaitForChargesAsync(HttpClient billing, string tag, int expected)
    {
        var charged = 0;
        for (var attempt = 0; attempt < 100 && charged < expected; attempt++)
        {
            await Task.Delay(100);
            charged = await billing.GetFromJsonAsync<int>($"/admin/billing/count?tag={tag}");
        }

        return charged;
    }

    // Starts the statements on one target, then books on the other until the statements are done.
    private static async Task MonthEndAsync(string label, HttpClient bookingsTarget, HttpClient statementsTarget, string tag)
    {
        var quiet = new List<double>();
        for (var i = 0; i < 100; i++)
        {
            quiet.Add((await BookAsync(bookingsTarget, tag)).Ms);
            await Task.Delay(20);
        }

        var statements = Task.WhenAll(Enumerable.Range(1, Statements).Select(async member =>
        {
            using var response = await statementsTarget.PostAsync($"/billing/statements/{member}", null);
            response.EnsureSuccessStatusCode();
        }));

        var busy = new List<double>();
        var failed = 0;
        while (!statements.IsCompleted)
        {
            var (code, ms) = await BookAsync(bookingsTarget, tag);
            busy.Add(ms);
            if (code != 201) failed++;
            await Task.Delay(20);
        }

        await statements;
        Console.WriteLine($"   {label}");
        Console.WriteLine($"      before:  {quiet.Count,4} bookings, median {Median(quiet),5:0.0} ms, p95 {P95(quiet),6:0.0} ms, over {SlowMs} ms: {quiet.Count(t => t > SlowMs)}");
        Console.WriteLine($"      during:  {busy.Count,4} bookings, median {Median(busy),5:0.0} ms, p95 {P95(busy),6:0.0} ms, over {SlowMs} ms: {busy.Count(t => t > SlowMs)}"
            + (failed > 0 ? $", failed: {failed}" : ""));
    }

    private static async Task<(int Code, double Ms)> BookAsync(HttpClient http, string tag)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            using var response = await http.PostAsJsonAsync("/bookings",
                new NewBooking(MemberId: 2, Class: "Yoga", StartsAt: new DateTime(2026, 10, 1, 18, 0, 0, DateTimeKind.Utc), Fee: 12.00m, Tag: tag));
            return ((int)response.StatusCode, watch.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (0, watch.Elapsed.TotalMilliseconds); // no answer at all
        }
    }

    private static async Task<int[]> BookManyAsync(HttpClient http, string tag, int count) =>
        [.. (await Task.WhenAll(Enumerable.Range(0, count).Select(_ => BookAsync(http, tag)))).Select(r => r.Code)];

    private static async Task<(int Bookings, int Charges)> CountAsync(HttpClient bookings, HttpClient billing, string tag) =>
        (await bookings.GetFromJsonAsync<int>($"/admin/bookings/count?tag={tag}"),
         await billing.GetFromJsonAsync<int>($"/admin/billing/count?tag={tag}"));

    private static async Task SetModeAsync(HttpClient http, string mode)
    {
        using var response = await http.PostAsync($"/admin/billing/mode/{mode}", null);
        response.EnsureSuccessStatusCode();
    }

    private static string Summary(int[] codes) =>
        string.Join(", ", codes.GroupBy(c => c).OrderBy(g => g.Key).Select(g => $"{g.Count()} x {(g.Key == 0 ? "no answer" : g.Key)}"));

    private static double Median(List<double> times) => Percentile(times, 0.50);

    private static double P95(List<double> times) => Percentile(times, 0.95);

    private static double Percentile(List<double> times, double p)
    {
        var sorted = times.Order().ToArray();
        return sorted[Math.Min(sorted.Length - 1, (int)Math.Ceiling(p * sorted.Length) - 1)];
    }

    private static HttpClient Client(string baseUrl) => new() { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromSeconds(60) };

    private static async Task WaitAsync(HttpClient http)
    {
        for (var attempt = 0; attempt < 60; attempt++)
        {
            try
            {
                using var response = await http.GetAsync("/health");
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (HttpRequestException)
            {
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }

        throw new InvalidOperationException($"{http.BaseAddress} did not start.");
    }
}
