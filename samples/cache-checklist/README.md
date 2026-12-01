# Before you add a cache

Companion sample for the article of the same name (*Justified Complexity*, nstanev.com).

A wholesaler has a catalogue of one million products. Each customer has a negotiated discount, so the price of a product depends on who is asking. The price lookup is slow, and the team adds a cache.

The API serves the same price through three endpoints, and a small client asks each of them the same questions.

| Endpoint | What it does |
| --- | --- |
| `GET /prices/{sku}?customer=` | No cache. Every request asks PostgreSQL |
| `GET /first/prices/{sku}?customer=` | The first cache: `IMemoryCache`, look, miss, load, store, five minutes |
| `GET /checked/prices/{sku}?customer=` | The cache after the checklist: `HybridCache`, the customer in the key, a tag per product, removed when the price changes |

## Run it

Requires Docker only. Start PostgreSQL and the API (the first run builds the image and seeds one million rows):

```bash
docker compose up -d --build
```

Run the demo client:

```bash
docker compose run --rm demo
```

Output on my machine:

```text
1. The price lookup is slow, so the team adds a cache. 200 lookups over 20 popular products.
   no cache:       median   47.5 ms
   first cache:    median    0.6 ms

2. A price changes. 10 lookups afterwards.
   first cache:    13.00 -> 18.00. Served: 10 x 13.00   <- the old price, until the entry expires in 5 minutes
   checked cache:  14.00 -> 19.00. Served: 10 x 19.00   <- the write removed the entry

3. Customer 2 has a 20% discount, customer 1 has none. Customer 2 asks first, then customer 1.
   first cache:    list price 23.00. Customer 2: 18.40. Customer 1: 18.40   <- customer 1 is shown customer 2's price
   checked cache:  list price 24.00. Customer 2: 19.20. Customer 1: 24.00   <- each customer gets their own price

4. The cache is empty and 50 requests for one product arrive together.
   first cache:    50 queries reached the database, all 50 answered after  417 ms
   checked cache:   1 query reached the database, all 50 answered after   44 ms

5. Is the cache hit at all? 200 lookups through the checked cache.
   20 popular products:   180 of 200 answered from the cache
   the whole catalogue:     0 of 200 answered from the cache

6. What nobody measured: the query. Add the missing index and ask again, with no cache.
   no cache, no index:   median   47.5 ms
   no cache, index:      median    1.9 ms
   first cache:          median    0.6 ms
```

Steps 2 to 4 and the first line of step 5 are checked: the client exits with code 1 if an answer or a count differs. The milliseconds change from run to run. So do the products and their prices, because every run picks its own products; that is what lets the demo run again without a restart.

When you're done:

```bash
docker compose --profile demo down
```

## What each step shows

1. **The cache works.** Eighty times faster on the products it holds. This is the measurement that gets a cache merged.
2. **Nobody removes the entry.** The first cache has a lifetime and nothing else, so a price change is invisible for up to five minutes. The checked cache tags each entry with its product, and the write removes everything with that tag.
3. **The key says too little.** The first cache stores the price under the product alone. Whoever asks first decides what everyone else is shown. The checked cache has the customer in the key.
4. **An empty cache protects nothing.** Every request that arrives before the first answer runs the query itself. `HybridCache` runs the query once per key and gives the answer to everyone waiting.
5. **A cache helps only what is asked for twice.** Twenty products asked for ten times each are a hit nine times in ten. Two hundred lookups spread over a million products are never a hit.
6. **The query was missing an index.** With it, the lookup takes about two milliseconds and none of the steps above can happen.

## The code

- [`src/Program.cs`](src/Program.cs): the three endpoints, the price change and the demo's admin endpoints.
- [`src/Catalog.cs`](src/Catalog.cs): the two tables, the price query with its call counter, and the seed.
- [`src/Demo.cs`](src/Demo.cs): the client.

## Or run it with the .NET SDK

Requires Docker and the .NET 10 SDK. Start only the database, then the API:

```bash
docker compose up -d --wait db
```

```bash
dotnet run --project src
```

In a second terminal, run the client:

```bash
dotnet run --project src -- demo
```

The API listens on `http://localhost:5094`. The checked endpoint says in a header whether it asked the database:

```bash
curl -i "http://localhost:5094/checked/prices/SKU-0000040?customer=1"
```

## Notes

- **The limits of the demo.** There is one API instance and the cache lives in its memory. With two instances, removing an entry in one leaves it in the other. `HybridCache` with a distributed cache behind it shares the stored values, but each instance still keeps its own in-memory copy for its `LocalCacheExpiration`, so keep that short or add a library with a backplane.
- **A cache that is down is not shown.** With an in-process cache there is no such state. With Redis there is, and the lookup should then fall back to the database and not fail.
- **The switch.** `Caching__Enabled=false` makes the checked endpoint ask the database every time. The demo does not use it.
- **The first cache misses 50 times in step 4 because each caller has its own open connection.** One `HttpClient` would open the connections one after the other, and most requests would arrive after the first answer was stored.
- **The slow query is a sequential scan** over one million rows, because `sku` has no index. The demo adds the index in its last step and drops it again at the start of the next run.
- **The price change removes the cache entries after its update has committed.** Removing them first would let a reader put the old price back.
- The schema is dropped and recreated when the API starts. Use migrations in a real project.
- Ports `5094` (API) and `55441` (PostgreSQL) differ from the other samples, so you can run them side by side.
