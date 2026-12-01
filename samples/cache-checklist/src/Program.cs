using CacheChecklist;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;

// "dotnet run -- demo" runs the demo client against an API that is already running.
if (args is ["demo", ..])
{
    return await Demo.RunAsync(args.Length > 1 ? args[1] : "http://localhost:5094");
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDbContext<CatalogDb>(o => o.UseNpgsql(builder.Configuration.GetConnectionString("Db")));
builder.Services.AddScoped<PriceQuery>();
builder.Services.AddMemoryCache();
builder.Services.AddHybridCache(); // in-process only here; add a distributed cache and it becomes the second level

var app = builder.Build();
await Seed.ResetAsync(app.Services);

var lifetime = TimeSpan.FromMinutes(5);

// No cache: every request asks PostgreSQL.
app.MapGet("/prices/{sku}", async (string sku, int customer, PriceQuery query, CancellationToken ct) =>
    await query.LoadAsync(sku, customer, ct) is { } price
        ? Results.Ok(new PriceResponse(sku, customer, price))
        : Results.NotFound());

// The first cache, as it is usually written: look, miss, load, store.
// Three things are wrong with it, and none of them shows in a test with one user and one price.
app.MapGet("/first/prices/{sku}", async (string sku, int customer, IMemoryCache cache, PriceQuery query, CancellationToken ct) =>
{
    var key = $"price:{sku}"; // the customer is missing from the key

    if (!cache.TryGetValue(key, out decimal price))
    {
        // Every request that arrives while the entry is missing runs the query.
        if (await query.LoadAsync(sku, customer, ct) is not { } loaded)
        {
            return Results.NotFound();
        }

        price = loaded;
        cache.Set(key, price, lifetime); // and nothing removes it when the price changes
    }

    return Results.Ok(new PriceResponse(sku, customer, price));
});

// The cache after the checklist.
app.MapGet("/checked/prices/{sku}", async (
    string sku, int customer, HybridCache cache, PriceQuery query, IConfiguration config, HttpContext http, CancellationToken ct) =>
{
    // A switch: with Caching__Enabled=false every request goes to the database again.
    if (!config.GetValue("Caching:Enabled", true))
    {
        http.Response.Headers["X-Cache"] = "off";
        return await query.LoadAsync(sku, customer, ct) is { } direct
            ? Results.Ok(new PriceResponse(sku, customer, direct))
            : Results.NotFound();
    }

    var loadedNow = false;
    var price = await cache.GetOrCreateAsync(
        $"price:{sku}:{customer}", // everything that changes the answer is in the key
        async token =>
        {
            loadedNow = true;
            return await query.LoadAsync(sku, customer, token); // runs once, however many requests are waiting for this key
        },
        new HybridCacheEntryOptions { Expiration = lifetime, LocalCacheExpiration = lifetime },
        tags: [$"sku:{sku}"], // lets a price change remove the entries of every customer
        cancellationToken: ct);

    http.Response.Headers["X-Cache"] = loadedNow ? "miss" : "hit";
    return price is { } found ? Results.Ok(new PriceResponse(sku, customer, found)) : Results.NotFound();
});

// A price change. It removes what the checked cache holds for this product.
// The first cache has no such step: its write path was written before anyone asked who removes the entry.
app.MapPut("/prices/{sku}", async (string sku, PriceChange change, CatalogDb db, HybridCache cache, CancellationToken ct) =>
{
    var changed = await db.Products.Where(p => p.Sku == sku)
        .ExecuteUpdateAsync(s => s.SetProperty(p => p.ListPrice, change.ListPrice), ct);
    if (changed == 0)
    {
        return Results.NotFound();
    }

    await cache.RemoveByTagAsync($"sku:{sku}", ct); // after the commit, so a reader can't put the old price back
    return Results.NoContent();
});

// For the demo: the missing index, the query counter and a clean start.
app.MapPost("/admin/index", async (CatalogDb db, CancellationToken ct) =>
{
    await db.Database.ExecuteSqlRawAsync("CREATE INDEX IF NOT EXISTS ix_products_sku ON products (sku)", ct);
    return Results.NoContent();
});

app.MapGet("/admin/queries", () => Results.Ok(PriceQuery.Executed));

app.MapPost("/admin/reset", async (CatalogDb db, IMemoryCache first, HybridCache hybrid, CancellationToken ct) =>
{
    await db.Database.ExecuteSqlRawAsync("DROP INDEX IF EXISTS ix_products_sku", ct);
    (first as MemoryCache)?.Clear();
    await hybrid.RemoveByTagAsync("*", ct);
    PriceQuery.ResetCounter();
    return Results.NoContent();
});

app.MapGet("/health", () => Results.Ok());

app.Run();
return 0;
