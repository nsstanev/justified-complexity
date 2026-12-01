using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace ServiceSplit;

// The Bookings module: its table, and the two endpoints that need Billing.
// The code is the same in every shape. Only the IBilling it is given changes.

public sealed class Booking
{
    public Guid Id { get; set; }
    public int MemberId { get; set; }
    public required string Class { get; set; }
    public DateTime StartsAt { get; set; }
    public decimal Fee { get; set; }
    public required string Tag { get; set; } // lets the demo count the rows of one step
}

// A charge that Billing has not been told about yet. Only the outbox shape writes these.
public sealed class PendingCharge
{
    public Guid BookingId { get; set; }
    public int MemberId { get; set; }
    public decimal Amount { get; set; }
    public required string Tag { get; set; }
}

public sealed class BookingsDb(DbContextOptions<BookingsDb> options) : DbContext(options)
{
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<PendingCharge> PendingCharges => Set<PendingCharge>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Booking>(b =>
        {
            b.ToTable("bookings");
            b.Property(x => x.Fee).HasPrecision(10, 2);
            b.HasIndex(x => x.MemberId);
        });
        model.Entity<PendingCharge>(p =>
        {
            p.ToTable("pending_charges");
            p.HasKey(x => x.BookingId);
            p.Property(x => x.Amount).HasPrecision(10, 2);
        });
    }
}

public sealed record NewBooking(int MemberId, string Class, DateTime StartsAt, decimal Fee, string Tag);

public sealed record BookingRow(Guid Id, string Class, DateTime StartsAt, decimal Fee, bool Charged);

// One transaction over every DbContext of the request.
// In the monolith that is Bookings and Billing, because they share a connection. After the split it is Bookings alone.
public sealed class Work(IEnumerable<DbContext> contexts)
{
    public async Task<IDbContextTransaction> BeginAsync(CancellationToken ct)
    {
        var all = contexts.ToArray();
        var transaction = await all[0].Database.BeginTransactionAsync(ct);
        foreach (var other in all[1..])
        {
            await other.Database.UseTransactionAsync(transaction.GetDbTransaction(), ct);
        }

        return transaction;
    }
}

// The split done properly: "charge" means writing a row next to the booking, in the same transaction.
// Bookings no longer waits for Billing. A dispatcher delivers the row later.
public sealed class OutboxBilling(BookingsDb db, HttpBilling http) : IBilling
{
    public async Task ChargeAsync(NewCharge charge, CancellationToken ct)
    {
        db.PendingCharges.Add(new PendingCharge
        {
            BookingId = charge.BookingId, MemberId = charge.MemberId, Amount = charge.Amount, Tag = charge.Tag,
        });
        await db.SaveChangesAsync(ct);
    }

    public Task<bool> IsChargedAsync(Guid bookingId, CancellationToken ct) => http.IsChargedAsync(bookingId, ct);

    public Task<IReadOnlyCollection<Guid>> GetChargedAsync(IReadOnlyCollection<Guid> bookingIds, CancellationToken ct) =>
        http.GetChargedAsync(bookingIds, ct);
}

// Delivers pending charges to Billing and deletes each row once Billing has accepted it.
// A charge can be delivered twice (Billing answered late, or this process stopped before the delete),
// so Billing has to accept the same charge twice without charging twice. Its primary key does that.
// One dispatcher per database is assumed here; samples/outbox shows how several share a table.
public sealed class ChargeDispatcher(IServiceScopeFactory scopes, ILogger<ChargeDispatcher> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<BookingsDb>();
                var http = scope.ServiceProvider.GetRequiredService<HttpBilling>();

                foreach (var pending in await db.PendingCharges.OrderBy(p => p.BookingId).Take(50).ToListAsync(stoppingToken))
                {
                    await http.ChargeAsync(new NewCharge(pending.BookingId, pending.MemberId, pending.Amount, pending.Tag), stoppingToken);
                    db.PendingCharges.Remove(pending);
                    await db.SaveChangesAsync(stoppingToken);
                }
            }
            catch (Exception ex) when (ex is BillingUnavailableException or BillingTimeoutException)
            {
                // Billing is away or slow. The rows stay where they are; the next tick tries again.
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The charge dispatcher failed; it will try again.");
            }
        }
    }
}

public static class BookingsModule
{
    public static void MapBookings(this WebApplication app)
    {
        // Save the booking and charge the fee. Both or neither: that is what the transaction is for.
        app.MapPost("/bookings", async (NewBooking request, BookingsDb db, IBilling billing, Work work, CancellationToken ct) =>
        {
            await using var transaction = await work.BeginAsync(ct);

            var booking = new Booking
            {
                Id = Guid.CreateVersion7(), MemberId = request.MemberId, Class = request.Class,
                StartsAt = request.StartsAt, Fee = request.Fee, Tag = request.Tag,
            };
            db.Bookings.Add(booking);
            await db.SaveChangesAsync(ct);

            try
            {
                await billing.ChargeAsync(new NewCharge(booking.Id, booking.MemberId, booking.Fee, booking.Tag), ct);
            }
            catch (BillingUnavailableException)
            {
                return Results.Problem(title: "Billing is unavailable", statusCode: StatusCodes.Status502BadGateway);
            }
            catch (BillingTimeoutException)
            {
                // Billing did not answer in time. Whether it charged the member is unknown here.
                return Results.Problem(title: "Billing did not answer in time", statusCode: StatusCodes.Status504GatewayTimeout);
            }

            await transaction.CommitAsync(ct);
            return Results.Created($"/bookings/{booking.Id}", new { booking.Id });
        });

        // A member's bookings, each with "has it been charged?". The answer lives in Billing.
        // lookup=each asks Billing once per booking. lookup=batch asks once for the page.
        app.MapGet("/members/{memberId:int}/bookings", async (int memberId, string? lookup, BookingsDb db, IBilling billing, CancellationToken ct) =>
        {
            var bookings = await db.Bookings.AsNoTracking()
                .Where(b => b.MemberId == memberId)
                .OrderBy(b => b.StartsAt)
                .ToListAsync(ct);

            var charged = new HashSet<Guid>();
            if (lookup == "batch")
            {
                charged = [.. await billing.GetChargedAsync([.. bookings.Select(b => b.Id)], ct)];
            }
            else
            {
                foreach (var booking in bookings)
                {
                    if (await billing.IsChargedAsync(booking.Id, ct))
                    {
                        charged.Add(booking.Id);
                    }
                }
            }

            return bookings.Select(b => new BookingRow(b.Id, b.Class, b.StartsAt, b.Fee, charged.Contains(b.Id)));
        });

        app.MapGet("/admin/bookings/count", async (string tag, BookingsDb db, CancellationToken ct) =>
            await db.Bookings.CountAsync(b => b.Tag == tag, ct));
    }
}
