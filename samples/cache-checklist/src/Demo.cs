using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;

namespace CacheChecklist;

// Asks for prices through three endpoints (no cache, the first cache, the cache after the checklist)
// and prints what each one answered. Steps 2 to 5 are checked: anything unexpected is reported
// and the process exits with code 1. Steps 1 and 6 are timings and are only printed.
public static class Demo
{
    private const string None = "/prices";
    private const string First = "/first/prices";
    private const string Checked = "/checked/prices";

    public static async Task<int> RunAsync(string baseUrl)
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        using var http = new HttpClient { BaseAddress = new Uri(baseUrl), Timeout = TimeSpan.FromMinutes(2) };
        await WaitForApiAsync(http);
        (await http.PostAsync("/admin/reset", null)).EnsureSuccessStatusCode();

        var unexpected = new List<string>();
        var random = new Random();

        // Every run uses its own products, so the demo can run again without a restart.
        var start = random.Next(1, Seed.Products - 1000);
        string Sku(int offset) => $"SKU-{start + offset:D7}";
        var popular = Enumerable.Range(0, 20).Select(Sku).ToArray();

        Console.WriteLine("1. The price lookup is slow, so the team adds a cache. 200 lookups over 20 popular products.");
        var slow = await MedianAsync(http, None, popular, 200);
        await MedianAsync(http, First, popular, 20); // fill it
        var cached = await MedianAsync(http, First, popular, 200);
        Console.WriteLine($"   no cache:       median {slow,6:F1} ms");
        Console.WriteLine($"   first cache:    median {cached,6:F1} ms");

        Console.WriteLine();
        Console.WriteLine("2. A price changes. 10 lookups afterwards.");
        foreach (var (label, path, sku, staleExpected) in new[] { ("first cache", First, Sku(100), true), ("checked cache", Checked, Sku(101), false) })
        {
            var before = await PriceAsync(http, path, sku, 1);
            var after = before + 5;
            (await http.PutAsJsonAsync($"/prices/{sku}", new PriceChange(after))).EnsureSuccessStatusCode();

            var answers = new List<decimal>();
            for (var i = 0; i < 10; i++) answers.Add(await PriceAsync(http, path, sku, 1));

            var old = answers.Count(a => a == before);
            var note = old > 0 ? "the old price, until the entry expires in 5 minutes" : "the write removed the entry";
            Console.WriteLine($"   {label + ":",-15} {before:F2} -> {after:F2}. Served: {Describe(answers)}   <- {note}");
            if (old != (staleExpected ? 10 : 0)) unexpected.Add($"{path}: {old} of 10 answers were the old price");
        }

        Console.WriteLine();
        Console.WriteLine("3. Customer 2 has a 20% discount, customer 1 has none. Customer 2 asks first, then customer 1.");
        foreach (var (label, path, sku, leakExpected) in new[] { ("first cache", First, Sku(200), true), ("checked cache", Checked, Sku(201), false) })
        {
            var list = await PriceAsync(http, None, sku, 1);
            var discounted = await PriceAsync(http, path, sku, 2);
            var full = await PriceAsync(http, path, sku, 1);

            var note = full == list ? "each customer gets their own price" : "customer 1 is shown customer 2's price";
            Console.WriteLine($"   {label + ":",-15} list price {list:F2}. Customer 2: {discounted:F2}. Customer 1: {full:F2}   <- {note}");
            if ((full != list) != leakExpected) unexpected.Add($"{path}: customer 1 got {full}, list price {list}");
        }

        Console.WriteLine();
        Console.WriteLine("4. The cache is empty and 50 requests for one product arrive together.");

        // One client per caller, each with an open connection, so that the 50 requests really leave together.
        var callers = Enumerable.Range(0, 50).Select(_ => new HttpClient { BaseAddress = http.BaseAddress }).ToArray();
        foreach (var caller in callers) (await caller.GetAsync("/health")).EnsureSuccessStatusCode();

        foreach (var (label, path, sku) in new[] { ("first cache", First, Sku(300)), ("checked cache", Checked, Sku(301)) })
        {
            var queriesBefore = await QueriesAsync(http);
            var watch = Stopwatch.StartNew();
            await Task.WhenAll(callers.Select(caller => PriceAsync(caller, path, sku, 1)));
            var elapsed = watch.Elapsed.TotalMilliseconds;
            var queries = await QueriesAsync(http) - queriesBefore;

            Console.WriteLine($"   {label + ":",-15} {queries,2} {(queries == 1 ? "query reached" : "queries reached")} the database, all 50 answered after {elapsed,4:F0} ms");
            if (path == Checked && queries != 1) unexpected.Add($"{path}: {queries} queries for one key, expected 1");
            if (path == First && queries < 2) unexpected.Add($"{path}: {queries} queries, expected one per waiting request");
        }

        foreach (var caller in callers) caller.Dispose();

        Console.WriteLine();
        Console.WriteLine("5. Is the cache hit at all? 200 lookups through the checked cache.");
        var busy = Enumerable.Range(400, 20).Select(Sku).ToArray();
        var hits = await HitsAsync(http, busy, 200);
        Console.WriteLine($"   20 popular products:   {hits,3} of 200 answered from the cache");
        if (hits != 180) unexpected.Add($"popular products: {hits} hits, expected 180");

        var anywhere = Enumerable.Range(0, 200).Select(_ => $"SKU-{random.Next(1, Seed.Products + 1):D7}").ToArray();
        hits = await HitsAsync(http, anywhere, 200);
        Console.WriteLine($"   the whole catalogue:   {hits,3} of 200 answered from the cache");

        Console.WriteLine();
        Console.WriteLine("6. What nobody measured: the query. Add the missing index and ask again, with no cache.");
        (await http.PostAsync("/admin/index", null)).EnsureSuccessStatusCode();
        var indexed = await MedianAsync(http, None, popular, 200);
        Console.WriteLine($"   no cache, no index:   median {slow,6:F1} ms");
        Console.WriteLine($"   no cache, index:      median {indexed,6:F1} ms");
        Console.WriteLine($"   first cache:          median {cached,6:F1} ms");

        if (unexpected.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine("UNEXPECTED:");
            foreach (var line in unexpected) Console.WriteLine($"   {line}");
            return 1;
        }

        return 0;
    }

    private static async Task<decimal> PriceAsync(HttpClient http, string path, string sku, int customer)
    {
        var response = await http.GetFromJsonAsync<PriceResponse>($"{path}/{sku}?customer={customer}");
        return response!.Price;
    }

    private static async Task<double> MedianAsync(HttpClient http, string path, string[] skus, int requests)
    {
        var times = new List<double>(requests);
        for (var i = 0; i < requests; i++)
        {
            var watch = Stopwatch.StartNew();
            await PriceAsync(http, path, skus[i % skus.Length], 1);
            times.Add(watch.Elapsed.TotalMilliseconds);
        }

        times.Sort();
        return times[times.Count / 2];
    }

    // A lookup that did not reach the database was answered from the cache.
    private static async Task<long> HitsAsync(HttpClient http, string[] skus, int requests)
    {
        var before = await QueriesAsync(http);
        for (var i = 0; i < requests; i++) await PriceAsync(http, Checked, skus[i % skus.Length], 1);
        return requests - (await QueriesAsync(http) - before);
    }

    private static async Task<long> QueriesAsync(HttpClient http) => await http.GetFromJsonAsync<long>("/admin/queries");

    private static string Describe(List<decimal> answers) =>
        string.Join(", ", answers.GroupBy(a => a).Select(g => $"{g.Count()} x {g.Key:F2}"));

    private static async Task WaitForApiAsync(HttpClient http)
    {
        for (var attempt = 0; attempt < 120; attempt++)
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

        throw new InvalidOperationException("The API did not start.");
    }
}
