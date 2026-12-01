# The split that made month end worse

Companion sample for the article of the same name (*Justified Complexity*, nstanev.com).

A gym takes bookings and charges a fee for each. The code has two modules, Bookings and Billing, and one interface between them. The same image runs in four shapes, and a small client sends the same requests to each and prints what the shape costs.

| Shape | Containers | How Bookings reaches Billing |
| --- | --- | --- |
| Monolith | `monolith` (2 CPUs) | A method call, on the same connection and in the same transaction |
| Two copies of the monolith | `copy-a`, `copy-b` (1 CPU each), one database | The same method call. The demo sends statements to the second copy |
| Split, call | `bookings`, `billing` (1 CPU each), two databases | An HTTP call inside the booking request |
| Split, outbox | `bookings-outbox`, `billing` (1 CPU each), two databases | A row written with the booking; a dispatcher delivers it over HTTP |

Every shape has two CPUs in total. The endpoint code is identical in all four; only the registered `IBilling` differs.

## Run it

Requires Docker only. Start PostgreSQL and the six containers (the first run builds the image):

```bash
docker compose up -d --build
```

Run the demo client:

```bash
docker compose run --rm demo
```

Output on my machine:

```text
1. One booking: save it and charge the fee. 300 requests, one at a time.
   monolith:       median   5.8 ms, p95   7.1 ms
   split, call:    median   7.3 ms, p95   8.5 ms
   split, outbox:  median   5.4 ms, p95   6.6 ms

2. A page of 50 bookings, each with its charge. Median of 20 requests.
   one lookup per booking:  monolith   39.9 ms   split   76.3 ms
   one lookup per page:     monolith    3.2 ms   split    4.2 ms

3. Billing is down. 10 bookings.
   monolith:       no such state. While the process is up, Billing is up
   split, call:    10 x 502. bookings 0, charges 0   <- nobody can book
   split, outbox:  10 x 201. bookings 10, charges 0   <- booked; the charge waits
                   Billing comes back. bookings 10, charges 10

4. Billing does its work but answers after 1.5 s. Bookings waits 0.5 s for it. 10 bookings.
   monolith:       10 x 201. bookings 10, charges 10   <- slow, and consistent
   split, call:    10 x 504. bookings 0, charges 10   <- charged for bookings that do not exist
   split, outbox:  10 x 201. bookings 10, charges 10   <- delivered more than once, charged once

5. Month end: 4 statements render while bookings keep arriving. Every shape has 2 CPUs in total.
   monolith, 2 CPUs:
      before:   100 bookings, median   5.9 ms, p95    8.1 ms, over 50 ms: 0
      during:    51 bookings, median   9.2 ms, p95   54.6 ms, over 50 ms: 22
   two copies of the monolith, 1 CPU each:
      before:   100 bookings, median   5.8 ms, p95    6.9 ms, over 50 ms: 0
      during:   179 bookings, median   5.8 ms, p95    6.8 ms, over 50 ms: 0
   split, call, 1 CPU each:
      before:   100 bookings, median   7.7 ms, p95    9.0 ms, over 50 ms: 0
      during:    68 bookings, median  53.5 ms, p95   79.8 ms, over 50 ms: 44
   split, outbox, 1 CPU each:
      before:   100 bookings, median   5.7 ms, p95    7.4 ms, over 50 ms: 0
      during:   188 bookings, median   5.6 ms, p95    6.9 ms, over 50 ms: 0
```

Steps 3 and 4 are checked: the client exits with code 1 if a status code or a row count differs. Steps 1, 2 and 5 are timings and change from run to run; the client only prints them. The number of bookings in the "during" lines differs between shapes because the client books until the statements are done, and they finish sooner on two CPUs than on one.

The demo can be run again without a restart. Each run tags its own rows.

When you're done:

```bash
docker compose --profile demo down
```

## What each step shows

1. **A call across the line costs a round trip.** The split with a call adds an HTTP request and a second commit to every booking.
2. **A loop over the other module gets more expensive.** One lookup per booking is 50 queries in the monolith and 50 HTTP requests after the split. One lookup per page is cheap in both.
3. **Availability.** With a call in the request, Bookings is up only while Billing is. With the outbox, bookings are accepted and the charges wait.
4. **A timeout is not a "no".** Billing writes the charge and answers late. The caller gives up and rolls its booking back, and the charge stays. With the outbox the charge is delivered again until Billing confirms it, and Billing's primary key makes the repeats harmless.
5. **Isolation needs a process line that the request does not cross.** The split with a call is slower at month end than the monolith, because every booking waits for the busy Billing service. A second copy of the monolith isolates the bookings, and so does the split once the booking stops waiting for Billing.

## The code

- [`src/Bookings.cs`](src/Bookings.cs): the two endpoints, the `Work` class that opens one transaction over the request's `DbContext`s, `OutboxBilling` and the `ChargeDispatcher`.
- [`src/Billing.cs`](src/Billing.cs): `IBilling`, its in-process and HTTP implementations, Billing's endpoints and the statement.
- [`src/Program.cs`](src/Program.cs): picks the shape from the `Role` and `Charging` settings.
- [`src/Demo.cs`](src/Demo.cs): the client.

## Or run one shape with the .NET SDK

Requires Docker and the .NET 10 SDK. Start only the database, then the monolith:

```bash
docker compose up -d --wait db
```

```bash
dotnet run --project src
```

The monolith listens on `http://localhost:5088`:

```bash
curl -i "http://localhost:5088/members/1/bookings?lookup=batch"
```

The demo client needs all six containers, so run it with Docker.

## Notes

- **The limits of the demo.** "Down" and "slow" are switches inside Billing, not a stopped container or a real network fault. In the slow case Billing writes the charge first and delays only the answer. That is one of the cases a timeout can hide; in another, the request never arrived. The caller can't tell them apart, which is the point.
- **The statement is pure CPU on a thread of its own.** It hashes a buffer a fixed number of times. A real statement would also read from the database, which the sample leaves out so that step 5 measures one thing.
- **The CPU limit is a quota.** Docker stops a container that has used its share of a 100 ms period until the next period starts. Four render threads use up two CPUs' worth in about 50 ms, and everything else in that container waits with them. That is where the 50 to 80 ms in step 5 come from.
- **Two copies of the monolith need a router.** The demo client plays that part by sending statements to the second copy. In production it is one path rule in the reverse proxy.
- **The outbox here is the smallest that works.** One dispatcher per database, polling every 100 ms, rows deleted after delivery. [samples/outbox](../outbox) shows several dispatchers sharing a table, and an inbox on the consumer.
- **With the outbox the member hears "booked" before the charge is made.** If a charge can be refused, the booking needs a state for that, and someone has to decide what the member sees.
- **The transaction in the split with a call stays open during the HTTP request.** It is kept that way so the endpoint code is the same in every shape. It also holds a database connection for as long as Billing takes to answer.
- The schema is dropped and recreated when the containers start. Use migrations in a real project.
- Ports `5088` to `5093` (the six containers) and `55440` (PostgreSQL) differ from the other samples, so you can run them side by side.
