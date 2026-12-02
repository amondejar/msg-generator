using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Stratum.Messaging.Tests;

/// <summary>The modular monolith's broker: modules of one process, each with its own container.</summary>
public sealed class InProcessTests
{
    private static MessageEnvelope Envelope(string topic, string id = "m-1") => new()
    {
        MessageId = id,
        Topic = topic,
        Source = "catalog",
        Payload = "{}",
        OccurredAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task SendWaitsUntilEveryModuleHasProcessedTheEvent()
    {
        var transport = new InProcessTransport();
        using var stop = new CancellationTokenSource();
        var processed = new List<string>();
        var release = new TaskCompletionSource();
        var orders = transport.ConsumeAsync(["catalog.product-created"], "orders", async (e, ct) =>
        {
            await release.Task.WaitAsync(ct);
            lock (processed) { processed.Add("orders"); }
            return ConsumeResult.Completed;
        }, stop.Token);
        var mailer = transport.ConsumeAsync(["catalog.product-created"], "mailer", (e, ct) =>
        {
            lock (processed) { processed.Add("mailer"); }
            return Task.FromResult(ConsumeResult.Completed);
        }, stop.Token);
        await WaitForAsync(() => transport.Subscriptions.Count == 2);

        var send = transport.SendAsync(Envelope("catalog.product-created"), CancellationToken.None);
        await Task.Delay(100);
        Assert.True(!send.IsCompleted, "the sender waits for orders, still processing");

        release.SetResult();
        await send.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, processed.Count);

        await stop.CancelAsync();
        await Task.WhenAll(Swallow(orders), Swallow(mailer));
    }

    [Fact]
    public async Task AModuleThatSubscribesLateGetsTheRecentEvents()
    {
        var transport = new InProcessTransport();
        await transport.SendAsync(Envelope("catalog.product-created", "m-1"), CancellationToken.None);   // nobody listening yet
        await transport.SendAsync(Envelope("catalog.product-deleted", "m-2"), CancellationToken.None);

        using var stop = new CancellationTokenSource();
        var received = new List<string>();
        var consumer = transport.ConsumeAsync(["catalog.product-created"], "orders", (e, ct) =>
        {
            lock (received) { received.Add(e.MessageId); }
            return Task.FromResult(ConsumeResult.Completed);
        }, stop.Token);

        await WaitForAsync(() => { lock (received) { return received.Count == 1; } });
        Assert.Equal("m-1", Assert.Single(received));
        await stop.CancelAsync();
        await Swallow(consumer);
    }

    [Fact]
    public async Task AStoppedModuleDoesntHoldTheSenders()
    {
        var transport = new InProcessTransport();
        using var stop = new CancellationTokenSource();
        var consumer = transport.ConsumeAsync(["t"], "orders", async (e, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return ConsumeResult.Completed;
        }, stop.Token);
        await WaitForAsync(() => transport.Subscriptions.Count == 1);

        var first = transport.SendAsync(Envelope("t", "m-1"), CancellationToken.None);
        var second = transport.SendAsync(Envelope("t", "m-2"), CancellationToken.None);
        await stop.CancelAsync();
        await Swallow(consumer);

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(transport.Subscriptions);
    }

    [Fact]
    public async Task ASlowModuleDelaysTheSenderAtMostTheAckTimeout()
    {
        var transport = new InProcessTransport { AckTimeout = TimeSpan.FromMilliseconds(200) };
        using var stop = new CancellationTokenSource();
        var consumer = transport.ConsumeAsync(["t"], "orders", async (e, ct) =>
        {
            await Task.Delay(Timeout.Infinite, ct);
            return ConsumeResult.Completed;
        }, stop.Token);
        await WaitForAsync(() => transport.Subscriptions.Count == 1);

        await transport.SendAsync(Envelope("t"), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        await stop.CancelAsync();
        await Swallow(consumer);
    }

    [Fact]
    public async Task WhatAModuleCantProcessGoesToTheDeadLetters()
    {
        var transport = new InProcessTransport();
        using var stop = new CancellationTokenSource();
        var consumer = transport.ConsumeAsync(["t"], "orders", (e, ct) => Task.FromResult(ConsumeResult.DeadLetter), stop.Token);
        await WaitForAsync(() => transport.Subscriptions.Count == 1);

        await transport.SendAsync(Envelope("t", "bad"), CancellationToken.None);

        Assert.Equal("bad", Assert.Single(transport.DeadLetters).MessageId);
        await stop.CancelAsync();
        await Swallow(consumer);
    }

    [Theory]
    [InlineData("in-process", true)]
    [InlineData("In-Process", true)]
    [InlineData(null, false)]
    public void UseBrokerPicksTheProcessBrokerOnlyInAMonolith(string? transport, bool inProcess)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Messaging:Transport"] = transport }).Build();
        var services = new ServiceCollection();
        var builder = new MessagingBuilder(services, new HandlerRegistry());
        var brokerCalled = false;

        builder.UseBroker(configuration, b =>
        {
            brokerCalled = true;
            b.UseInMemory();
        });

        using var provider = services.BuildServiceProvider();
        Assert.Equal(!inProcess, brokerCalled);
        Assert.Equal(inProcess, ReferenceEquals(provider.GetRequiredService<IMessageTransport>(), InProcessTransport.Shared));
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++)
        {
            await Task.Delay(20);
        }

        Assert.True(condition(), "timed out waiting");
    }

    private static async Task Swallow(Task consumer)
    {
        try
        {
            await consumer;
        }
        catch (OperationCanceledException)
        {
            // stopped
        }
    }
}
