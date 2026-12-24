// ¿Puede un servicio de Stratum guardar sus datos en MongoDB? Cada prueba es algo que Stratum hace hoy con PostgreSQL o
// SQL Server. Ninguna para a las demás: al final sale la lista, y con ella se decide qué se genera y qué no.
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using MongoDB.EntityFrameworkCore.Extensions;
using Stratum.Messaging;
using Stratum.Messaging.EntityFrameworkCore;

Console.OutputEncoding = System.Text.Encoding.UTF8;
var server = args.Length > 0 ? args[0] : "mongodb://localhost:27117/?directConnection=true";
var database = "stratum_prueba_" + Guid.NewGuid().ToString("N")[..8];

var builder = Host.CreateApplicationBuilder();
builder.Services.AddDbContext<ShopContext>(o => o.UseMongoDB(server, database));
builder.AddStratumMessaging("prueba").UseInMemory().UseEntityFramework<ShopContext>();
using var host = builder.Build();   // no se arranca: aqui solo se usan sus piezas, una a una
var provider = host.Services;
var suite = new Suite(provider);

await suite.Try("Crear la base de datos con su modelo (EnsureCreated)", db => db.Database.EnsureCreatedAsync());

await suite.Try("Guardar y leer: decimal, fecha, enumerado, lista de valores y objetos dentro", async db =>
{
    var order = Order.New("P-1");
    db.Orders.Add(order);
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    var read = await db.Orders.SingleAsync(o => o.Id == order.Id);
    Equal(12.35m, read.Total);
    Equal(order.CreatedAt, read.CreatedAt);
    Equal(OrderStatus.Pending, read.Status);
    Equal(2, read.Tags.Count);
    Equal("SKU-1", read.Lines.Single().Sku);
    Equal("EUR", read.Price.Currency);
});

await suite.Try("Listar: filtrar, ordenar, paginar, contar y buscar sin mayúsculas", async db =>
{
    db.Orders.AddRange(Order.New("L-1"), Order.New("L-2"), Order.New("L-3"));
    await db.SaveChangesAsync();
    var query = db.Orders.AsNoTracking().Where(o => o.Number.ToLower().Contains("l-") && o.Status == OrderStatus.Pending);
    Equal(3, await query.CountAsync());
    var page = await query.OrderByDescending(o => o.Number).ThenBy(o => o.Id).Skip(1).Take(1).ToListAsync();
    Equal("L-2", page.Single().Number);
});

await suite.Try("El dato y su evento (outbox) se guardan juntos", async db =>
{
    db.Orders.Add(Order.New("O-1"));
    db.Set<OutboxMessage>().Add(Message("O-1"));
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    Equal(1, await db.Set<OutboxMessage>().CountAsync(m => m.Payload == "O-1"));
});

await suite.Try("…y si uno falla, no se guarda ninguno", async db =>
{
    var repeated = Message("O-2");
    db.Set<OutboxMessage>().Add(repeated);
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    db.Orders.Add(Order.New("O-2"));
    db.Set<OutboxMessage>().Add(new OutboxMessage { Id = repeated.Id, Topic = "t", Type = "t", Payload = "otro", OccurredAt = DateTime.UtcNow });
    await Fails<DbUpdateException>(() => db.SaveChangesAsync());
    db.ChangeTracker.Clear();
    Equal(0, await db.Orders.CountAsync(o => o.Number == "O-2"));
});

await suite.Try("El outbox de Stratum entrega lo pendiente en orden (IOutboxStore)", async (db, scope) =>
{
    var store = scope.GetRequiredService<IOutboxStore>();
    var pending = await store.FetchPendingAsync(50, DateTime.UtcNow.AddMinutes(1), CancellationToken.None);
    True(pending.Count > 0, "no encuentra ninguno");
    foreach (var message in pending) { message.SentAt = DateTime.UtcNow; }
    await store.SaveAsync(CancellationToken.None);
    db.ChangeTracker.Clear();
    Equal(0, (await store.FetchPendingAsync(50, DateTime.UtcNow.AddMinutes(1), CancellationToken.None)).Count);
});

await suite.Try("El inbox de Stratum: un mensaje repetido se procesa una vez (IInbox)", async (db, scope) =>
{
    var inbox = scope.GetRequiredService<IInbox>();
    async Task Handle(CancellationToken c) { db.Orders.Add(Order.New("I-1")); await db.SaveChangesAsync(c); }
    Equal(true, await inbox.ExecuteOnceAsync("m-1", "handler", Handle, CancellationToken.None));
    Equal(false, await inbox.ExecuteOnceAsync("m-1", "handler", Handle, CancellationToken.None));
    Equal(1, await db.Orders.CountAsync(o => o.Number == "I-1"));
});

await suite.Try("…y si el handler falla, no queda nada a medias", async (db, scope) =>
{
    var inbox = scope.GetRequiredService<IInbox>();
    await Fails<InvalidOperationException>(() => inbox.ExecuteOnceAsync("m-2", "handler", async c =>
    {
        db.Orders.Add(Order.New("I-2"));
        await db.SaveChangesAsync(c);
        throw new InvalidOperationException("fallo a propósito");
    }, CancellationToken.None));
    db.ChangeTracker.Clear();
    Equal(0, await db.Orders.CountAsync(o => o.Number == "I-2"));
});

await suite.Try("El diario de mensajes recibidos (IMessageJournal), con su clave doble", async (db, scope) =>
{
    var journal = scope.GetRequiredService<IMessageJournal>();
    await journal.PurgeAsync(DateTime.UtcNow.AddDays(-7), CancellationToken.None);
    await journal.SentSinceAsync(DateTime.UtcNow.AddDays(-1), 10, CancellationToken.None);
});

await suite.Try("Un dato único no se repite (índice único)", async db =>
{
    db.Orders.Add(Order.New("U-1", code: "UNICO"));
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    db.Orders.Add(Order.New("U-2", code: "UNICO"));
    await Fails<DbUpdateException>(() => db.SaveChangesAsync());
});

await suite.Try("Dos personas a la vez: la segunda se entera (versión de fila, If-Match)", async (db, scope) =>
{
    var order = Order.New("V-1");
    db.Orders.Add(order);
    await db.SaveChangesAsync();
    using var other = provider.CreateScope();
    var db2 = other.ServiceProvider.GetRequiredService<ShopContext>();
    var theirs = await db2.Orders.SingleAsync(o => o.Id == order.Id);
    order.Number = "V-1a";
    await db.SaveChangesAsync();
    theirs.Number = "V-1b";
    await Fails<DbUpdateConcurrencyException>(() => db2.SaveChangesAsync());
});

await suite.Try("Borrar con ExecuteDelete y su evento en la misma transacción", async db =>
{
    var order = Order.New("D-1");
    db.Orders.Add(order);
    await db.SaveChangesAsync();
    await using (var transaction = await db.Database.BeginTransactionAsync())
    {
        Equal(1, await db.Orders.Where(o => o.Id == order.Id).ExecuteDeleteAsync());
        await transaction.RollbackAsync();
    }

    db.ChangeTracker.Clear();
    Equal(1, await db.Orders.CountAsync(o => o.Id == order.Id));
});

await suite.Try("Relación 1-N con Include (Stratum la usa en los detalles)", async db =>
{
    var customer = new Customer { Id = Guid.NewGuid(), Name = "Ana" };
    customer.Orders.Add(Order.New("R-1"));
    db.Customers.Add(customer);
    await db.SaveChangesAsync();
    db.ChangeTracker.Clear();
    Equal(1, (await db.Customers.Include(c => c.Orders).SingleAsync(c => c.Id == customer.Id)).Orders.Count);
});

await suite.Try("Borrar la base de datos de la prueba", db => db.Database.EnsureDeletedAsync());

Console.WriteLine();
Console.WriteLine($"MongoDB.EntityFrameworkCore {typeof(MongoDB.EntityFrameworkCore.Extensions.MongoDbContextOptionsExtensions).Assembly.GetName().Version} · EF Core {typeof(DbContext).Assembly.GetName().Version}");
foreach (var (name, problem) in suite.Results)
{
    Console.WriteLine($"{(problem is null ? "SI " : "NO ")} {name}{(problem is null ? string.Empty : $"\n      {problem}")}");
}

Console.WriteLine();
Console.WriteLine($"{suite.Results.Count(r => r.Problem is null)} de {suite.Results.Count}. Pegale esta lista a Claude, tal cual.");
return 0;   // un NO tambien es una respuesta

static OutboxMessage Message(string payload) => new() { Id = Guid.NewGuid(), Topic = "shop.order.created", Type = "OrderCreated", Payload = payload, OccurredAt = DateTime.UtcNow };

static void Equal<T>(T expected, T got) => True(EqualityComparer<T>.Default.Equals(expected, got), $"esperaba {expected} y hay {got}");

static void True(bool condition, string message) { if (!condition) { throw new WrongException(message); } }

static async Task Fails<TException>(Func<Task> action) where TException : Exception
{
    try { await action(); }
    catch (TException) { return; }
    catch (Exception ex) { throw new WrongException($"esperaba {typeof(TException).Name} y da {ex.GetType().Name}: {ex.Message}"); }

    throw new WrongException($"esperaba {typeof(TException).Name} y no ha fallado");
}

/// <summary>Las pruebas, una detras de otra, cada una con su contexto: si una falla, se apunta y sigue la siguiente.</summary>
public sealed class Suite(IServiceProvider provider)
{
    public List<(string Name, string? Problem)> Results { get; } = [];

    public Task Try(string name, Func<ShopContext, Task> test) => Try(name, (db, _) => test(db));

    public async Task Try(string name, Func<ShopContext, IServiceProvider, Task> test)
    {
        try
        {
            using var scope = provider.CreateScope();
            await test(scope.ServiceProvider.GetRequiredService<ShopContext>(), scope.ServiceProvider);
            Results.Add((name, null));
        }
        catch (Exception ex)
        {
            while (ex.InnerException is not null) { ex = ex.InnerException; }
            var text = $"{ex.GetType().Name}: {ex.Message}".ReplaceLineEndings(" ");
            Results.Add((name, text.Length > 300 ? text[..300] + "..." : text));
        }
    }
}

public sealed class WrongException(string message) : Exception(message);

public enum OrderStatus { Pending, Paid }

public sealed class Money { public decimal Amount { get; set; } public string Currency { get; set; } = "EUR"; }

public sealed class OrderLine { public string Sku { get; set; } = string.Empty; public int Quantity { get; set; } }

public sealed class Customer { public Guid Id { get; set; } public string Name { get; set; } = string.Empty; public List<Order> Orders { get; set; } = []; }

public sealed class Order
{
    public Guid Id { get; set; }
    public string Number { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
    public decimal Total { get; set; }
    public DateTime CreatedAt { get; set; }
    public OrderStatus Status { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<OrderLine> Lines { get; set; } = [];
    public Money Price { get; set; } = new();
    public Guid? CustomerId { get; set; }
    public long Version { get; set; }

    public static Order New(string number, string? code = null) => new()
    {
        Id = Guid.NewGuid(), Number = number, Code = code ?? Guid.NewGuid().ToString("N"), Total = 12.35m,
        CreatedAt = new DateTime(2026, 12, 24, 6, 30, 0, DateTimeKind.Utc), Tags = ["a", "b"],
        Lines = [new OrderLine { Sku = "SKU-1", Quantity = 2 }], Price = new Money { Amount = 12.35m },
    };
}

public sealed class ShopContext(DbContextOptions<ShopContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();

    public DbSet<Customer> Customers => Set<Customer>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(order =>
        {
            order.ToCollection("orders");
            order.HasIndex(o => o.Code).IsUnique();
            order.Property(o => o.Version).IsRowVersion();
            order.OwnsMany(o => o.Lines);
            order.OwnsOne(o => o.Price);
        });
        modelBuilder.Entity<Customer>(customer =>
        {
            customer.ToCollection("customers");
            customer.HasMany(c => c.Orders).WithOne().HasForeignKey(o => o.CustomerId);
        });
        modelBuilder.AddStratumMessaging();
    }
}
