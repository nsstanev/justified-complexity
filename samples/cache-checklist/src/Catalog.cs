using Microsoft.EntityFrameworkCore;

namespace CacheChecklist;

public sealed class Product
{
    public int Id { get; set; }
    public required string Sku { get; set; }
    public required string Name { get; set; }
    public decimal ListPrice { get; set; }
}

// Each customer has a negotiated discount, so the price of a product depends on who is asking.
public sealed class Customer
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public int DiscountPercent { get; set; }
}

public sealed class CatalogDb(DbContextOptions<CatalogDb> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Customer> Customers => Set<Customer>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        // No index on sku. That is the state the team started from, and the demo adds it in its last step.
        model.Entity<Product>(p =>
        {
            p.ToTable("products");
            p.Property(x => x.Id).HasColumnName("id");
            p.Property(x => x.Sku).HasColumnName("sku");
            p.Property(x => x.Name).HasColumnName("name");
            p.Property(x => x.ListPrice).HasColumnName("list_price").HasPrecision(10, 2);
        });

        model.Entity<Customer>(c =>
        {
            c.ToTable("customers");
            c.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            c.Property(x => x.Name).HasColumnName("name");
            c.Property(x => x.DiscountPercent).HasColumnName("discount_percent");
        });
    }
}

// The one place that reads a price from the database. It counts its calls so the demo can tell
// an answer that came from the cache from one that came from PostgreSQL.
public sealed class PriceQuery(CatalogDb db)
{
    private static long _executed;

    public static long Executed => Interlocked.Read(ref _executed);

    public static void ResetCounter() => Interlocked.Exchange(ref _executed, 0);

    public async Task<decimal?> LoadAsync(string sku, int customer, CancellationToken ct)
    {
        Interlocked.Increment(ref _executed);

        var row = await (
            from product in db.Products
            from buyer in db.Customers
            where product.Sku == sku && buyer.Id == customer
            select new { product.ListPrice, buyer.DiscountPercent }).FirstOrDefaultAsync(ct);

        return row is null ? null : Math.Round(row.ListPrice * (100 - row.DiscountPercent) / 100, 2);
    }
}

public sealed record PriceResponse(string Sku, int Customer, decimal Price);

public sealed record PriceChange(decimal ListPrice);

public static class Seed
{
    public const int Products = 1_000_000;

    // A fresh schema on every start keeps the demo repeatable. Real projects use migrations.
    public static async Task ResetAsync(IServiceProvider services)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDb>();
        await db.Database.EnsureDeletedAsync();
        await db.Database.EnsureCreatedAsync();

        db.Customers.AddRange(
            new Customer { Id = 1, Name = "Walk-in Ltd", DiscountPercent = 0 },
            new Customer { Id = 2, Name = "Key Account plc", DiscountPercent = 20 });
        await db.SaveChangesAsync();

        // List prices run from 10.00 to 99.00. SKU-0000001 costs 11.00, SKU-0000040 costs 50.00.
        await db.Database.ExecuteSqlRawAsync($"""
            INSERT INTO products (sku, name, list_price)
            SELECT 'SKU-' || lpad(g::text, 7, '0'), 'Part ' || g, 10 + (g % 90)
            FROM generate_series(1, {Products}) AS g
            """);
        await db.Database.ExecuteSqlRawAsync("ANALYZE products");
    }
}
