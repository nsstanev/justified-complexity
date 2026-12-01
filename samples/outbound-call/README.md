# Before your service calls another one

Companion sample for the article of the same name (*Justified Complexity*, nstanev.com).

A web shop asks a courier service for delivery quotes and books a pickup for every order. The shop reaches the courier in three ways, and a small client makes the courier slow, failing or late and counts what each kind of call does.

| Shop endpoints | The call behind them |
| --- | --- |
| `/bare/...` | `HttpClient` with its defaults: a 100-second timeout, no retry, no cancellation token |
| `/retrying/...` | A 0.5-second timeout and a hand-written loop that tries four times, at once, for reads and writes alike |
| `/checked/...` | A timeout per try and in total, two retries with backoff, a circuit breaker, an `Idempotency-Key` on the booking, the request's cancellation token, an answer for "no answer" and one log line |

## Run it

Requires Docker only. Start the two services (the first run builds the image):

```bash
docker compose up -d --build
```

Run the demo client. It takes about a minute, most of it waiting:

```bash
docker compose run --rm demo
```

Output on my machine:

```text
1. The courier takes 5 s to answer. 20 customers ask for a delivery quote.
   bare call:     20 answers after  5.3 s,  0 of them estimates   <- everyone waited for the courier
   checked call:  20 answers after  0.7 s, 20 of them estimates   <- the standard rate, marked as an estimate

2. The courier is failing: every request gets a 503. 40 quotes, one after another.
   retry loop:    160 requests reached the failing courier   <- four for every quote
   checked call:    9 requests reached the failing courier   <- then the circuit opened and the shop stopped asking

3. The courier books the pickup but answers after 1.5 s the first time. 10 orders, one pickup each.
   retry loop:    10 orders confirmed, 20 pickups booked   <- the courier comes twice for every parcel
   checked call:  10 orders confirmed, 10 pickups booked   <- the retry carried the same key

4. A quote takes the courier 2 s. 20 customers ask and close the page after 0.2 s.
   bare call:     the courier finished 20 quotes   <- work that nobody was waiting for
   checked call:  the courier finished  0 quotes   <- the courier stopped when the customers left
```

The counts are checked: the client exits with code 1 if they differ. The one exception is the 9 in step 2, which depends on when the circuit breaker opens; the client only checks that it is far below 160. The seconds change a little from run to run.

The demo can be run again without a restart.

When you're done:

```bash
docker compose --profile demo down
```

## What each step shows

1. **Without a timeout of your own, you wait as long as the other side takes.** `HttpClient` gives up after 100 seconds. The checked call gives up after half a second and answers with the standard rate.
2. **A retry loop multiplies the load on a service that is already failing.** Four tries for every quote. The checked call retries twice with a growing pause, and its circuit breaker stops sending when nearly everything fails.
3. **A retried write is done twice unless it can be recognised.** The courier booked the pickup and answered late; the caller timed out and sent it again. With an `Idempotency-Key` the courier returns the first pickup.
4. **Work goes on after the caller has left unless someone tells it to stop.** The bare endpoint does not pass a cancellation token, so the courier finishes every quote. The checked endpoint passes it, the connection closes and the courier stops.

## The code

- [`src/Shop.cs`](src/Shop.cs): the three clients (`BareCourier`, `RetryingCourier`, `CheckedCourier`) and the shop's endpoints.
- [`src/Program.cs`](src/Program.cs): the three `HttpClient` registrations, with the resilience settings of the checked one.
- [`src/Courier.cs`](src/Courier.cs): the courier, its modes and its counters.
- [`src/Demo.cs`](src/Demo.cs): the client.

## Or run it with the .NET SDK

Requires the .NET 10 SDK. Start the courier and the shop in two terminals:

```bash
dotnet run --project src -- --Role=courier --Urls=http://localhost:5096
```

```bash
dotnet run --project src
```

In a third terminal, run the client:

```bash
dotnet run --project src -- demo
```

The shop listens on `http://localhost:5095`:

```bash
curl -i "http://localhost:5095/checked/quotes/1000"
```

## Notes

- **The limits of the demo.** "Slow", "failing" and "late" are switches inside the courier, not a real network fault. In the late case the courier books the pickup first and delays only its answer. That is one of the cases a timeout can hide; in another, the request never arrived. The caller can't tell them apart.
- **The courier keeps everything in memory**, including the idempotency keys. A real service stores the key with the booking, in one transaction. See [samples/duplicate-charge](../duplicate-charge).
- **The key is made from the order**, so a retry by the handler and a second click by the customer carry the same key.
- **The timeouts are short on purpose**, to keep the demo to a minute. Choose yours from what the other service's latency looks like and from how long your own caller will wait.
- **The circuit breaker's numbers are the sample's.** It opens when 8 of at least 10 calls within 4 seconds have failed, and tries again after a second. The demo pauses between steps and sends one healthy call, so that each step starts with the circuit closed.
- **Each demo customer has its own `HttpClient`** with an open connection, so that 20 requests leave together.
- Ports `5095` (shop) and `5096` (courier) differ from the other samples, so you can run them side by side. There is no database.
