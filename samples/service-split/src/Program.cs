using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;
using ServiceSplit;

// "dotnet run -- demo <six base addresses>" runs the demo client. See compose.yaml for the order.
if (args is ["demo", ..])
{
    await Demo.RunAsync(args[1..]);
    return;
}

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddProblemDetails();
builder.Services.AddSingleton<BillingSwitch>();
builder.Services.AddScoped<Work>();

// One codebase, three ways to run it:
//   monolith  Bookings and Billing in one process, on one database
//   bookings  Bookings alone; it reaches Billing over HTTP, by a call in the request or through an outbox
//   billing   Billing alone
var role = builder.Configuration["Role"] ?? "monolith";
var hasBookings = role is "monolith" or "bookings";
var hasBilling = role is "monolith" or "billing";
var connectionString = builder.Configuration.GetConnectionString("Db")!;

if (role == "monolith")
{
    // One connection per request, shared by both modules, so one transaction can cover both.
    builder.Services.AddScoped(_ => new NpgsqlConnection(connectionString));
    builder.Services.AddDbContext<BookingsDb>((services, o) => o.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));
    builder.Services.AddDbContext<BillingDb>((services, o) => o.UseNpgsql(services.GetRequiredService<NpgsqlConnection>()));
    builder.Services.AddScoped<IBilling>(services => services.GetRequiredService<InProcessBilling>());
}
else if (role == "bookings")
{
    builder.Services.AddDbContext<BookingsDb>(o => o.UseNpgsql(connectionString));
    builder.Services.AddHttpClient<HttpBilling>(http =>
    {
        http.BaseAddress = new Uri(builder.Configuration["Billing:BaseUrl"]!);
        http.Timeout = TimeSpan.FromMilliseconds(builder.Configuration.GetValue("Billing:TimeoutMs", 500));
    });

    // Charging: "call" waits for Billing inside the request. "outbox" writes a row and lets a dispatcher deliver it.
    if (builder.Configuration["Charging"] == "outbox")
    {
        builder.Services.AddScoped<IBilling, OutboxBilling>();
        builder.Services.AddHostedService<ChargeDispatcher>();
    }
    else
    {
        builder.Services.AddScoped<IBilling>(services => services.GetRequiredService<HttpBilling>());
    }
}
else
{
    builder.Services.AddDbContext<BillingDb>(o => o.UseNpgsql(connectionString));
}

if (hasBookings)
{
    builder.Services.AddScoped<DbContext>(services => services.GetRequiredService<BookingsDb>());
}

if (hasBilling)
{
    builder.Services.AddScoped<InProcessBilling>();
    builder.Services.AddScoped<DbContext>(services => services.GetRequiredService<BillingDb>());
}

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();

// A fresh schema on every start keeps the demo repeatable. Real projects use migrations.
// The second copy of the monolith shares the first one's database and leaves it alone.
if (builder.Configuration.GetValue("ResetDatabase", true))
{
    await Seed.ResetAsync(connectionString, hasBookings, hasBilling);
}

if (hasBookings)
{
    app.MapBookings();
}

if (hasBilling)
{
    app.MapBilling();
}

app.MapGet("/health", () => new { role });

app.Run();

public static class Seed
{
    public const int MemberWithHistory = 1;
    public const int HistorySize = 50;

    // Member 1 has 50 bookings, all charged. Both sides derive the same ids, so the split services agree without talking.
    public static async Task ResetAsync(string connectionString, bool bookings, bool billing)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                if (bookings)
                {
                    await using var db = new BookingsDb(new DbContextOptionsBuilder<BookingsDb>().UseNpgsql(connectionString).Options);
                    await CreateAsync(db, "bookings, pending_charges");
                    db.Bookings.AddRange(Enumerable.Range(1, HistorySize).Select(n => new Booking
                    {
                        Id = IdOf(n), MemberId = MemberWithHistory, Class = n % 2 == 0 ? "Yoga" : "Spinning",
                        StartsAt = new DateTime(2026, 9, 1, 18, 0, 0, DateTimeKind.Utc).AddDays(n), Fee = 12.00m, Tag = "seed",
                    }));
                    await db.SaveChangesAsync();
                }

                if (billing)
                {
                    await using var db = new BillingDb(new DbContextOptionsBuilder<BillingDb>().UseNpgsql(connectionString).Options);
                    await CreateAsync(db, "charges");
                    db.Charges.AddRange(Enumerable.Range(1, HistorySize).Select(n => new Charge
                    {
                        BookingId = IdOf(n), MemberId = MemberWithHistory, Amount = 12.00m,
                        ChargedAt = new DateTime(2026, 9, 1, 12, 0, 0, DateTimeKind.Utc), Tag = "seed",
                    }));
                    await db.SaveChangesAsync();
                }

                return;
            }
            catch (Exception) when (attempt < 5)
            {
                // Several containers create their databases at the same moment; PostgreSQL refuses some of them. Try again.
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }
    }

    private static async Task CreateAsync(DbContext db, string table)
    {
        var creator = db.GetService<Microsoft.EntityFrameworkCore.Storage.IRelationalDatabaseCreator>();
        if (!await creator.ExistsAsync())
        {
            await creator.CreateAsync();
        }

#pragma warning disable EF1002 // the table name is a constant from this file
        await db.Database.ExecuteSqlRawAsync($"DROP TABLE IF EXISTS {table}");
#pragma warning restore EF1002
        await creator.CreateTablesAsync();
    }

    private static Guid IdOf(int n) => new(n, 0, 0, new byte[8]);
}
