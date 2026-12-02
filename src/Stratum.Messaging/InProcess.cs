using System.Collections.Concurrent;
using System.Threading.Channels;

namespace Stratum.Messaging;

/// <summary>
/// The broker of a modular monolith: the services of a system run as modules of one process (each with its own
/// dependency injection container) and their events go from one to another without leaving it. One instance per
/// process (<see cref="Shared"/>), chosen with <c>Messaging:Transport = in-process</c> (see
/// <see cref="MessagingBuilder.UseBroker"/>).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="SendAsync"/> returns when every module subscribed to the topic has processed the event (or after
/// <see cref="AckTimeout"/>): only then does the publisher's outbox mark it sent. If the process stops before, the outbox
/// sends it again when it starts, and each module's inbox ignores what it had already processed. Nothing is lost.
/// </para>
/// <para>
/// A module that subscribes late (it was still starting) gets the events of the last <see cref="Retention"/> first, like
/// a new consumer group reading from the earliest offset.
/// </para>
/// </remarks>
public sealed class InProcessTransport : IMessageTransport
{
    /// <summary>The process's broker: every module of the monolith uses this one.</summary>
    public static InProcessTransport Shared { get; } = new();

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Subscriber> _subscribers = new(StringComparer.Ordinal);
    private readonly LinkedList<(MessageEnvelope Envelope, DateTime SentAt)> _retained = new();
    private readonly ConcurrentQueue<MessageEnvelope> _deadLetters = new();
    private readonly TimeProvider _time;

    public InProcessTransport(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>How long the sender waits for the modules to process an event before considering it delivered anyway.</summary>
    public TimeSpan AckTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Events kept for modules that subscribe later (they were starting).</summary>
    public TimeSpan Retention { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>At most this many events are kept for late subscribers.</summary>
    public int MaxRetained { get; init; } = 10_000;

    /// <summary>Events a module couldn't process after its retries (the last 1000).</summary>
    public IReadOnlyCollection<MessageEnvelope> DeadLetters => [.. _deadLetters];

    /// <summary>The modules (subscriptions) listening right now.</summary>
    public IReadOnlyCollection<string> Subscriptions
    {
        get
        {
            lock (_lock)
            {
                return [.. _subscribers.Keys];
            }
        }
    }

    public async Task SendAsync(MessageEnvelope envelope, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        List<Task> deliveries = [];
        lock (_lock)
        {
            var now = _time.GetUtcNow().UtcDateTime;
            _retained.AddLast((envelope, now));
            while (_retained.Count > MaxRetained || (_retained.First is { } first && now - first.Value.SentAt > Retention))
            {
                _retained.RemoveFirst();
            }

            foreach (var subscriber in _subscribers.Values.Where(s => s.Topics.Contains(envelope.Topic)))
            {
                deliveries.Add(subscriber.Enqueue(envelope));
            }
        }

        if (deliveries.Count == 0)
        {
            return;
        }

        try
        {
            await Task.WhenAll(deliveries).WaitAsync(AckTimeout, _time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Still being processed (a slow handler retrying): delivered; the module keeps it in memory.
        }
    }

    public async Task ConsumeAsync(
        IReadOnlyCollection<string> topics,
        string subscription,
        Func<MessageEnvelope, CancellationToken, Task<ConsumeResult>> onMessage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(topics);
        ArgumentException.ThrowIfNullOrWhiteSpace(subscription);
        ArgumentNullException.ThrowIfNull(onMessage);

        Subscriber subscriber;
        lock (_lock)
        {
            if (!_subscribers.TryGetValue(subscription, out subscriber!))
            {
                subscriber = new Subscriber();
                _subscribers[subscription] = subscriber;
            }

            foreach (var topic in topics.Where(subscriber.Topics.Add))
            {
                foreach (var (envelope, _) in _retained.Where(r => r.Envelope.Topic == topic))
                {
                    _ = subscriber.Enqueue(envelope);   // the inbox ignores what this module had already processed
                }
            }
        }

        try
        {
            await foreach (var delivery in subscriber.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    if (await onMessage(delivery.Envelope, cancellationToken).ConfigureAwait(false) == ConsumeResult.DeadLetter)
                    {
                        _deadLetters.Enqueue(delivery.Envelope);
                        while (_deadLetters.Count > 1000)
                        {
                            _deadLetters.TryDequeue(out _);
                        }
                    }
                }
                finally
                {
                    delivery.Processed.TrySetResult();
                }
            }
        }
        finally
        {
            // The module stops: what it hadn't processed doesn't hold the senders (their outbox already has it).
            lock (_lock)
            {
                if (_subscribers.TryGetValue(subscription, out var current) && current == subscriber)
                {
                    _subscribers.Remove(subscription);
                }
            }

            subscriber.Close();
        }
    }

    private sealed record Delivery(MessageEnvelope Envelope, TaskCompletionSource Processed);

    private sealed class Subscriber
    {
        private readonly Channel<Delivery> _channel = Channel.CreateUnbounded<Delivery>(new UnboundedChannelOptions { SingleReader = true });

        public HashSet<string> Topics { get; } = new(StringComparer.Ordinal);

        public ChannelReader<Delivery> Reader => _channel.Reader;

        public Task Enqueue(MessageEnvelope envelope)
        {
            var delivery = new Delivery(envelope, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            if (!_channel.Writer.TryWrite(delivery))
            {
                delivery.Processed.TrySetResult();   // closed: nobody will process it here
            }

            return delivery.Processed.Task;
        }

        public void Close()
        {
            _channel.Writer.TryComplete();
            while (_channel.Reader.TryRead(out var pending))
            {
                pending.Processed.TrySetResult();
            }
        }
    }
}
