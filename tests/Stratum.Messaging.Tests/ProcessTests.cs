using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Stratum.Ddd;
using Stratum.Messaging.EntityFrameworkCore;

namespace Stratum.Messaging.Tests;

public sealed class Reservation : AggregateRoot<Guid>
{
    public string State { get; private set; } = "pending";

    public static Reservation Create()
    {
        var reservation = new Reservation { Id = Guid.CreateVersion7() };
        reservation.Raise(new ReservationCreated(reservation.Id));
        return reservation;
    }

    public void Pay()
    {
        State = "paid";
        Raise(new ReservationPaid(Id));
    }

    public void Cancel()
    {
        State = "cancelled";
        Raise(new ReservationCancelled(Id));
    }
}

public sealed record ReservationCreated(Guid ReservationId) : DomainEvent;

public sealed record ReservationPaid(Guid ReservationId) : DomainEvent;

public sealed record ReservationCancelled(Guid ReservationId) : DomainEvent;

public sealed class ReservationDbContext(DbContextOptions<ReservationDbContext> options) : DbContext(options)
{
    public DbSet<Reservation> Reservations => Set<Reservation>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Reservation>(b =>
        {
            b.HasKey(r => r.Id);
            b.Ignore(r => r.DomainEvents);
        });
        modelBuilder.AddStratumMessaging();
        MessagingModel.ConfigureProcesses(modelBuilder.Entity<ProcessInstance>());
    }
}

/// <summary>What Stratum generates: 15 minutes to pay, or it's cancelled.</summary>
public sealed class ReservationPayment(ReservationPayment.Trouble trouble) : ProcessDefinition
{
    public sealed class Trouble
    {
        public bool Fails { get; set; }
    }

    public override string Name => "ReservationPayment";

    public override string Entity => "Reservation";

    public override IReadOnlyList<ProcessStep> Steps { get; } = [new("Payment", TimeSpan.FromMinutes(15))];

    public override ProcessSignal? SignalOf(object domainEvent) => domainEvent switch
    {
        ReservationCreated e => new ProcessSignal(e.ReservationId, null, Starts: true),
        ReservationPaid e => new ProcessSignal(e.ReservationId, "Pay"),
        ReservationCancelled e => new ProcessSignal(e.ReservationId, "Cancel"),
        _ => null,
    };

    public override string? GoesTo(string step, string operation) => operation switch { "Pay" => ProcessStatus.Completed, "Cancel" => ProcessStatus.Cancelled, _ => null };

    public override string? OnLimit(string step) => "Cancel";

    public override async Task<ProcessOutcome> RunLimitAsync(IServiceProvider services, string step, Guid entityId, CancellationToken cancellationToken)
    {
        if (trouble.Fails)
        {
            throw new InvalidOperationException("no hay manera");
        }

        var reservation = await services.GetRequiredService<ReservationDbContext>().Reservations.FindAsync([entityId], cancellationToken);
        if (reservation is not { State: "pending" })
        {
            return ProcessOutcome.NotNeeded;
        }

        reservation.Cancel();
        return ProcessOutcome.Done;
    }
}

/// <summary>Processes with a real database (SQLite): they are saved with their entity, and their time runs out once.</summary>
public sealed class ProcessTests : IAsyncLifetime
{
    private readonly SqliteConnection _connection = new("DataSource=:memory:");
    private readonly ReservationPayment.Trouble _trouble = new();
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        var builder = Host.CreateApplicationBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddDbContext<ReservationDbContext>((sp, options) => options.UseSqlite(_connection).AddInterceptors(sp.GetServices<IInterceptor>()));
        builder.AddStratumMessaging("reservations").UseInMemory().UseEntityFramework<ReservationDbContext>().Configure(o =>
        {
            o.ConsumersEnabled = false;
            o.OutboxDispatcherEnabled = false;
            o.ProcessClockEnabled = false;
        });
        builder.Services.AddSingleton(_trouble);
        builder.Services.AddSingleton<ProcessDefinition, ReservationPayment>();
        _host = builder.Build();
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ReservationDbContext>().Database.EnsureCreatedAsync();
    }

    public async Task DisposeAsync()
    {
        _host.Dispose();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task ItIsSavedWithItsEntityAndEachOperationMovesIt()
    {
        var id = await NewAsync();
        var waiting = await ProcessAsync(id);
        Assert.Equal(ProcessStatus.Running, waiting.Status);
        Assert.Equal(waiting.StartedAt.AddMinutes(15), waiting.DueAt);

        await ChangeAsync(id, r => r.Pay());

        var done = await ProcessAsync(id);
        Assert.Equal(ProcessStatus.Completed, done.Status);
        Assert.Null(done.DueAt);
    }

    [Fact]
    public async Task WhenItsTimeRunsOutItDoesWhatItSaysOnce()
    {
        var late = await NewAsync();
        var paid = await NewAsync();
        await ChangeAsync(paid, r => r.Pay());
        var clock = _host.Services.GetRequiredService<ProcessClock>();

        Assert.Equal(0, await clock.RunDueAsync(DateTimeOffset.UtcNow.AddMinutes(14)));
        Assert.Equal(1, await clock.RunDueAsync(DateTimeOffset.UtcNow.AddMinutes(16)));
        Assert.Equal(0, await clock.RunDueAsync(DateTimeOffset.UtcNow.AddMinutes(17)));

        Assert.Equal(ProcessStatus.Cancelled, (await ProcessAsync(late)).Status);
        Assert.Equal("cancelled", await StateAsync(late));
        Assert.Equal("paid", await StateAsync(paid));
    }

    [Fact]
    public async Task WhatFailsIsTriedAgainAndThenItIsStuck()
    {
        var id = await NewAsync();
        var clock = _host.Services.GetRequiredService<ProcessClock>();
        _trouble.Fails = true;
        for (var i = 1; i <= 5; i++)
        {
            await clock.RunDueAsync(DateTimeOffset.UtcNow.AddHours(3 * i));
        }

        var stuck = await ProcessAsync(id);
        Assert.Equal(ProcessStatus.Stuck, stuck.Status);
        Assert.Contains("no hay manera", stuck.LastError, StringComparison.Ordinal);

        _trouble.Fails = false;
        Assert.True((await _host.Services.GetRequiredService<ProcessDiagnostics>().RetryAsync(stuck.Id, CancellationToken.None)).Ok);
        Assert.Equal(1, await clock.RunDueAsync(DateTimeOffset.UtcNow.AddSeconds(1)));
        Assert.Equal(ProcessStatus.Cancelled, (await ProcessAsync(id)).Status);
    }

    [Fact]
    public async Task OnlyOneOfTwoInstancesMovesIt()
    {
        var id = await NewAsync();
        await using var first = _host.Services.CreateAsyncScope();
        await using var second = _host.Services.CreateAsyncScope();
        var a = first.ServiceProvider.GetRequiredService<IProcessStore>();
        var b = second.ServiceProvider.GetRequiredService<IProcessStore>();
        (await a.FindAsync("ReservationPayment", id, CancellationToken.None))!.Retry(DateTime.UtcNow);
        (await b.FindAsync("ReservationPayment", id, CancellationToken.None))!.Retry(DateTime.UtcNow);

        Assert.True(await a.SaveAsync(CancellationToken.None));
        Assert.False(await b.SaveAsync(CancellationToken.None));
    }

    [Fact]
    public async Task TheStudioSeesWhatEachOneIsWaitingFor()
    {
        await NewAsync();

        var snapshot = await _host.Services.GetRequiredService<ProcessDiagnostics>().SnapshotAsync(null, 10, CancellationToken.None);

        Assert.Null(snapshot.Problem);
        Assert.Equal(900, Assert.Single(Assert.Single(snapshot.Processes).Steps).LimitSeconds);
        Assert.Equal(1, snapshot.Counts[ProcessStatus.Running]);
        Assert.Single(snapshot.Instances);
    }

    private async Task<Guid> NewAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReservationDbContext>();
        var reservation = Reservation.Create();
        db.Reservations.Add(reservation);
        await db.SaveChangesAsync();
        return reservation.Id;
    }

    private async Task ChangeAsync(Guid id, Action<Reservation> change)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ReservationDbContext>();
        change(await db.Reservations.SingleAsync(r => r.Id == id));
        await db.SaveChangesAsync();
    }

    private async Task<string> StateAsync(Guid id)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<ReservationDbContext>().Reservations.SingleAsync(r => r.Id == id)).State;
    }

    private async Task<ProcessInstance> ProcessAsync(Guid id)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return Assert.IsType<ProcessInstance>(await scope.ServiceProvider.GetRequiredService<IProcessStore>().FindAsync("ReservationPayment", id, CancellationToken.None));
    }
}
