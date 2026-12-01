using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace ServiceSplit;

// The Billing module: its table, what it offers to other modules (IBilling), and its HTTP endpoints.

public sealed class Charge
{
    public Guid BookingId { get; set; } // primary key: one charge per booking
    public int MemberId { get; set; }
    public decimal Amount { get; set; }
    public DateTime ChargedAt { get; set; }
    public required string Tag { get; set; }
}

public sealed class BillingDb(DbContextOptions<BillingDb> options) : DbContext(options)
{
    public DbSet<Charge> Charges => Set<Charge>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Charge>(c =>
        {
            c.ToTable("charges");
            c.HasKey(x => x.BookingId);
            c.Property(x => x.Amount).HasPrecision(10, 2);
        });
    }
}

public sealed record NewCharge(Guid BookingId, int MemberId, decimal Amount, string Tag);

// What Bookings needs from Billing. Two implementations: a method call and an HTTP call.
public interface IBilling
{
    Task ChargeAsync(NewCharge charge, CancellationToken ct);
    Task<bool> IsChargedAsync(Guid bookingId, CancellationToken ct);
    Task<IReadOnlyCollection<Guid>> GetChargedAsync(IReadOnlyCollection<Guid> bookingIds, CancellationToken ct);
}

public sealed class BillingUnavailableException : Exception;

public sealed class BillingTimeoutException : Exception;

// The demo's switch: "down" refuses every charge, "slow" does the work and answers late.
public sealed class BillingSwitch(IConfiguration configuration)
{
    public string Mode { get; set; } = "ok";
    public TimeSpan SlowBy { get; } = TimeSpan.FromMilliseconds(configuration.GetValue("Billing:SlowMs", 1500));
}

// Billing in the same process: a method call on the same connection, inside the caller's transaction.
public sealed class InProcessBilling(BillingDb db, BillingSwitch billingSwitch) : IBilling
{
    public async Task ChargeAsync(NewCharge charge, CancellationToken ct)
    {
        if (billingSwitch.Mode == "down")
        {
            throw new BillingUnavailableException();
        }

        db.Charges.Add(new Charge
        {
            BookingId = charge.BookingId, MemberId = charge.MemberId, Amount = charge.Amount,
            ChargedAt = DateTime.UtcNow, Tag = charge.Tag,
        });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return; // this booking is already charged: a repeated delivery, not a second charge
        }

        if (billingSwitch.Mode == "slow")
        {
            // The charge is written. Only the answer is late, and it stays late if the caller hangs up.
            await Task.Delay(billingSwitch.SlowBy, CancellationToken.None);
        }
    }

    public Task<bool> IsChargedAsync(Guid bookingId, CancellationToken ct) =>
        db.Charges.AnyAsync(c => c.BookingId == bookingId, ct);

    public async Task<IReadOnlyCollection<Guid>> GetChargedAsync(IReadOnlyCollection<Guid> bookingIds, CancellationToken ct) =>
        await db.Charges.Where(c => bookingIds.Contains(c.BookingId)).Select(c => c.BookingId).ToListAsync(ct);
}

// Billing in another process: the same three operations over HTTP.
public sealed class HttpBilling(HttpClient http) : IBilling
{
    public async Task ChargeAsync(NewCharge charge, CancellationToken ct)
    {
        try
        {
            using var response = await http.PostAsJsonAsync("/billing/charges", charge, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new BillingUnavailableException();
            }
        }
        catch (HttpRequestException)
        {
            throw new BillingUnavailableException();
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new BillingTimeoutException(); // HttpClient.Timeout elapsed
        }
    }

    public async Task<bool> IsChargedAsync(Guid bookingId, CancellationToken ct)
    {
        using var response = await http.GetAsync($"/billing/charges/{bookingId}", ct);
        return response.IsSuccessStatusCode;
    }

    public async Task<IReadOnlyCollection<Guid>> GetChargedAsync(IReadOnlyCollection<Guid> bookingIds, CancellationToken ct)
    {
        using var response = await http.PostAsJsonAsync("/billing/charges/lookup", bookingIds, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<List<Guid>>(ct) ?? [];
    }
}

public static class BillingModule
{
    public static void MapBilling(this WebApplication app)
    {
        app.MapPost("/billing/charges", async (NewCharge charge, InProcessBilling billing) =>
        {
            try
            {
                // No request token on purpose: once Billing has started a charge it finishes it,
                // whether or not the caller is still waiting.
                await billing.ChargeAsync(charge, CancellationToken.None);
                return Results.NoContent();
            }
            catch (BillingUnavailableException)
            {
                return Results.Problem(title: "Billing is down", statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });

        app.MapGet("/billing/charges/{bookingId:guid}", async (Guid bookingId, InProcessBilling billing, CancellationToken ct) =>
            await billing.IsChargedAsync(bookingId, ct) ? Results.NoContent() : Results.NotFound());

        app.MapPost("/billing/charges/lookup", async (Guid[] bookingIds, InProcessBilling billing, CancellationToken ct) =>
            await billing.GetChargedAsync(bookingIds, ct));

        // The month-end statement. All of its cost is CPU: it hashes a buffer a fixed number of times,
        // on a thread of its own so that it does not also starve the thread pool.
        app.MapPost("/billing/statements/{memberId:int}", async (int memberId, IConfiguration configuration) =>
        {
            var rounds = configuration.GetValue("Statements:Rounds", 2000);
            var digest = await Task.Factory.StartNew(() => Render(memberId, rounds), TaskCreationOptions.LongRunning);
            return new { memberId, digest };
        });

        app.MapPost("/admin/billing/mode/{mode}", (string mode, BillingSwitch billingSwitch) =>
        {
            if (mode is not ("ok" or "down" or "slow"))
            {
                return Results.BadRequest();
            }

            billingSwitch.Mode = mode;
            return Results.NoContent();
        });

        app.MapGet("/admin/billing/count", async (string tag, BillingDb db, CancellationToken ct) =>
            await db.Charges.CountAsync(c => c.Tag == tag, ct));
    }

    private static string Render(int memberId, int rounds)
    {
        var page = new byte[1024 * 1024];
        new Random(memberId).NextBytes(page);
        var hash = new byte[32];
        for (var round = 0; round < rounds; round++)
        {
            SHA256.HashData(page, hash);
            hash.CopyTo(page, 0);
        }

        return Convert.ToHexString(hash, 0, 8);
    }
}
