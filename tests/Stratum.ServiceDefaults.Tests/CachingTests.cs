using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Stratum.ServiceDefaults.Tests;

public sealed class CachingTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _host = Build(enabled: true);
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ShopContext>().Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        _host.Dispose();
        await _connection.DisposeAsync();
    }

    private IHost Build(bool enabled)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Caching:Enabled"] = enabled ? "true" : "false" });
        builder.AddStratumCaching("shop").WithEntities<ShopContext>(addInterceptors: true, typeof(Customer), typeof(Order));
        builder.Services.AddDbContext<ShopContext>(options => options.UseSqlite(_connection));
        return builder.Build();
    }

    [Fact]
    public async Task ReadsAreCachedUntilTheEntityIsSaved()
    {
        var reads = new Reads(_host);
        var order = new Order { Id = Guid.NewGuid(), Number = "A-1" };

        Assert.Equal(1, await reads.OrderAsync());
        Assert.Equal(1, await reads.OrderAsync());   // cached

        await SaveAsync(db => db.Orders.Add(order));
        Assert.Equal(2, await reads.OrderAsync());   // added: forgotten
        Assert.Equal(2, await reads.OrderAsync());

        await SaveAsync(db => db.Orders.Single(o => o.Id == order.Id).Number = "A-2");
        Assert.Equal(3, await reads.OrderAsync());   // changed

        await SaveAsync(db => db.Orders.Remove(db.Orders.Single(o => o.Id == order.Id)));
        Assert.Equal(4, await reads.OrderAsync());   // deleted
    }

    [Fact]
    public async Task AChangeToAnItemOfAListForgetsItsEntity()
    {
        var reads = new Reads(_host);
        var order = new Order { Id = Guid.NewGuid(), Number = "B-1", Lines = [new OrderLine { Product = "Tea", Quantity = 1 }] };
        await SaveAsync(db => db.Orders.Add(order));
        Assert.Equal(1, await reads.OrderAsync());

        await SaveAsync(db => db.Orders.Single(o => o.Id == order.Id).Lines[0].Quantity = 2);   // owned: loaded with its order

        Assert.Equal(2, await reads.OrderAsync());
    }

    [Fact]
    public async Task DeletingARowForgetsTheEntitiesThatPointToIt()
    {
        var reads = new Reads(_host);
        var customer = new Customer { Id = Guid.NewGuid(), Name = "Ana" };
        await SaveAsync(db => db.Customers.Add(customer));
        Assert.Equal(1, await reads.OrderAsync());

        await SaveAsync(db => db.Customers.Remove(db.Customers.Single(c => c.Id == customer.Id)));

        Assert.Equal(2, await reads.OrderAsync());   // its orders went with it (cascade)
    }

    [Fact]
    public async Task OtherEntitiesKeepTheirReads()
    {
        var reads = new Reads(_host);
        Assert.Equal(1, await reads.OrderAsync());

        await SaveAsync(db => db.Notes.Add(new Note { Id = Guid.NewGuid(), Text = "hi" }));   // not cached, points to nothing

        Assert.Equal(1, await reads.OrderAsync());
        Assert.Equal(1, await reads.NoteAsync());
        Assert.Equal(2, await reads.NoteAsync());   // Note isn't cached: always read
    }

    [Fact]
    public async Task InATransactionTheReadsAreForgottenAgainOnCommit()
    {
        var reads = new Reads(_host);
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        db.Orders.Add(new Order { Id = Guid.NewGuid(), Number = "C-1" });
        await db.SaveChangesAsync();

        Assert.Equal(1, await reads.OrderAsync());   // read (and cached) before the commit
        await transaction.CommitAsync();

        Assert.Equal(2, await reads.OrderAsync());
    }

    [Fact]
    public async Task InvalidateDeletedAsyncForgetsAfterExecuteDelete()
    {
        var reads = new Reads(_host);
        var customer = new Customer { Id = Guid.NewGuid(), Name = "Eva" };
        await SaveAsync(db => db.Customers.Add(customer));
        Assert.Equal(1, await reads.OrderAsync());

        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopContext>();
        await db.Customers.Where(c => c.Id == customer.Id).ExecuteDeleteAsync();
        Assert.Equal(1, await reads.OrderAsync());   // ExecuteDelete doesn't go through SaveChanges

        await scope.ServiceProvider.GetRequiredService<EntityCache>().InvalidateDeletedAsync<Customer>(db);
        Assert.Equal(2, await reads.OrderAsync());   // the orders pointing to it
    }

    [Fact]
    public async Task DisabledAlwaysReads()
    {
        using var host = Build(enabled: false);
        var reads = new Reads(host);

        Assert.Equal(1, await reads.OrderAsync());
        Assert.Equal(2, await reads.OrderAsync());
    }

    private async Task SaveAsync(Action<ShopContext> change)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ShopContext>();
        change(db);
        await db.SaveChangesAsync();
    }

    /// <summary>Counts how many times each read reaches its "database".</summary>
    private sealed class Reads(IHost host)
    {
        private int _orders;
        private int _notes;

        public ValueTask<int> OrderAsync() =>
            host.Services.GetRequiredService<EntityCache>().GetOrCreateAsync<Order, int>("all", _ => ValueTask.FromResult(++_orders));

        public ValueTask<int> NoteAsync() =>
            host.Services.GetRequiredService<EntityCache>().GetOrCreateAsync<Note, int>("all", _ => ValueTask.FromResult(++_notes));
    }
}

public sealed class Customer
{
    public Guid Id { get; set; }

    public string Name { get; set; } = string.Empty;
}

public sealed class Order
{
    public Guid Id { get; set; }

    public string Number { get; set; } = string.Empty;

    public Guid? CustomerId { get; set; }

    public List<OrderLine> Lines { get; set; } = [];
}

public sealed class OrderLine
{
    public string Product { get; set; } = string.Empty;

    public int Quantity { get; set; }
}

public sealed class Note
{
    public Guid Id { get; set; }

    public string Text { get; set; } = string.Empty;
}

public sealed class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
{
    public DbSet<Customer> Customers => Set<Customer>();

    public DbSet<Order> Orders => Set<Order>();

    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        // As Stratum maps the lists: a table of their own with a key of their own (generated by every database).
        modelBuilder.Entity<Order>().OwnsMany(o => o.Lines, lines =>
        {
            lines.WithOwner().HasForeignKey("OrderId");
            lines.Property<int>("Id");
            lines.HasKey("Id");
        });
        modelBuilder.Entity<Order>().HasOne<Customer>().WithMany().HasForeignKey(o => o.CustomerId).OnDelete(DeleteBehavior.Cascade);
    }
}
