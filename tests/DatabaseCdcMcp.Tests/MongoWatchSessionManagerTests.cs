using System.Runtime.CompilerServices;
using System.Threading.Channels;
using DatabaseCdcMcp.Configuration;
using DatabaseCdcMcp.Domain;
using DatabaseCdcMcp.MongoDb;
using DatabaseCdcMcp.Tools;
using DatabaseCdcMcp.Watches;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DatabaseCdcMcp.Tests;

public sealed class MongoWatchSessionManagerTests
{
    private const string ConfiguredUri = "mongodb://127.0.0.1:27017/?replicaSet=rs0";

    [Fact]
    public void StartMongoDbWatchDefaultsToTenMinutes()
    {
        var durationParameter = typeof(MongoDbWatchTools)
            .GetMethod(nameof(MongoDbWatchTools.StartMongoDbWatch))!
            .GetParameters()
            .Single(parameter => parameter.Name == "durationSeconds");

        Assert.Equal(600, durationParameter.DefaultValue);
    }

    [Fact]
    public void UnconfiguredManagerRejectsStart()
    {
        var manager = CreateManager(new MongoDbCdcSettings(string.Empty, 1000));

        var exception = Assert.Throws<WatchException>(() =>
            manager.Start("demo", null, null, 30, 10));

        Assert.Contains("MONGODB_CDC_URI", exception.Message);
    }

    [Fact]
    public async Task OneHourDurationIsAccepted()
    {
        var manager = CreateManager();

        var started = manager.Start("demo", null, null, 3_600, 100);

        Assert.Equal(started.StartedAt.AddHours(1), started.ExpiresAt);

        manager.Stop(started.WatchId);
        await WaitUntilFinishedAsync(manager, started.WatchId);
    }

    [Fact]
    public void DurationLongerThanOneHourIsRejected()
    {
        var manager = CreateManager();

        var exception = Assert.Throws<WatchException>(() =>
            manager.Start("demo", null, null, 3_601, 100));

        Assert.Contains("between 1 and 3600", exception.Message);
    }

    [Fact]
    public void InvalidOperationIsRejectedBeforeStartingAStream()
    {
        var manager = CreateManager();

        var exception = Assert.Throws<WatchException>(() =>
            manager.Start("demo", null, ["truncate"], 30, 100));

        Assert.Contains("Unsupported operation", exception.Message);
    }

    [Fact]
    public async Task CapturedEventsCanBeReadIncrementally()
    {
        await using var context = await CreateContextAsync(new ChannelChangeStreamFactory());
        var manager = context.Manager;

        var started = manager.Start("demo", ["orders"], null, 30, 2);

        context.Factory.Publish(CreateEvent(ChangeOperation.Insert, "orders", resumeToken: "token-1"));
        context.Factory.Publish(CreateEvent(ChangeOperation.Update, "orders", resumeToken: "token-2"));
        await WaitUntilFinishedAsync(manager, started.WatchId);

        var status = manager.GetStatus(started.WatchId);
        Assert.Equal("completed", status.State);
        Assert.Equal("max_events_reached", status.FinishReason);
        Assert.Equal(2, status.EventCount);

        var firstPage = manager.GetEvents(started.WatchId, 0, 1);
        var first = Assert.Single(firstPage.Changes);
        Assert.Equal(1, first.Sequence);
        Assert.EndsWith(":1", first.EventId);
        Assert.Equal("token-1", first.ResumeToken);
        Assert.True(firstPage.HasMore);

        var secondPage = manager.GetEvents(started.WatchId, firstPage.NextSequence, 10);
        var second = Assert.Single(secondPage.Changes);
        Assert.Equal(2, second.Sequence);
        Assert.Equal("token-2", second.ResumeToken);
        Assert.False(secondPage.HasMore);
    }

    [Fact]
    public async Task RetentionLimitRejectsTheNextWholeEvent()
    {
        await using var context = await CreateContextAsync(new ChannelChangeStreamFactory(), maxRetainedEvents: 1);
        var manager = context.Manager;

        var started = manager.Start("demo", null, null, 30, 10);

        context.Factory.Publish(CreateEvent(ChangeOperation.Insert));
        context.Factory.Publish(CreateEvent(ChangeOperation.Update));
        await WaitUntilFinishedAsync(manager, started.WatchId);

        var status = manager.GetStatus(started.WatchId);
        Assert.Equal("watch_event_limit_reached", status.FinishReason);
        Assert.Equal(1, status.EventCount);
        Assert.Single(manager.GetEvents(started.WatchId, 0, 10).Changes);
    }

    [Fact]
    public async Task ActiveWatchCanBeStoppedAndDeleted()
    {
        var manager = CreateManager();
        var started = manager.Start("demo", ["orders"], ["insert", "update"], 30, 100);

        var targets = manager.GetCurrentTargets();
        var target = Assert.Single(targets.Watches);
        Assert.Equal("demo", target.Database);
        Assert.False(target.AllCollections);
        Assert.Equal(["orders"], target.Collections);
        Assert.Equal(["insert", "update"], target.Operations);

        manager.Stop(started.WatchId);
        var status = await WaitUntilFinishedAsync(manager, started.WatchId);
        Assert.Equal("stopped", status.State);
        Assert.Equal("stopped_by_user", status.FinishReason);
        Assert.Empty(manager.GetCurrentTargets().Watches);

        manager.Delete(started.WatchId);
        Assert.Empty(manager.GetAllSessions().Sessions);
        Assert.Throws<WatchException>(() => manager.GetStatus(started.WatchId));
    }

    [Fact]
    public async Task MultipleWatchesShareOneStreamAndReceiveOnlyMatchingEvents()
    {
        await using var context = await CreateContextAsync(new ChannelChangeStreamFactory());
        var manager = context.Manager;

        var ordersWatch = manager.Start("demo", ["orders"], ["insert"], 30, 1);
        var customersWatch = manager.Start("demo", ["customers"], ["update"], 30, 1);

        context.Factory.Publish(CreateEvent(ChangeOperation.Delete, "orders"));
        context.Factory.Publish(CreateEvent(ChangeOperation.Insert, "orders"));
        context.Factory.Publish(CreateEvent(ChangeOperation.Update, "customers"));

        var ordersStatus = await WaitUntilFinishedAsync(manager, ordersWatch.WatchId);
        var customersStatus = await WaitUntilFinishedAsync(manager, customersWatch.WatchId);

        Assert.Equal(1, context.Factory.StreamCount);
        Assert.Equal("max_events_reached", ordersStatus.FinishReason);
        Assert.Equal("max_events_reached", customersStatus.FinishReason);

        var ordersEvent = Assert.Single(manager.GetEvents(ordersWatch.WatchId, 0, 10).Changes);
        Assert.Equal("orders", ordersEvent.Collection);
        Assert.Equal(ChangeOperation.Insert, ordersEvent.Operation);

        var customersEvent = Assert.Single(manager.GetEvents(customersWatch.WatchId, 0, 10).Changes);
        Assert.Equal("customers", customersEvent.Collection);
        Assert.Equal(ChangeOperation.Update, customersEvent.Operation);
    }

    [Fact]
    public async Task StreamFailureFaultsActiveSessionsWithErrorMessage()
    {
        await using var context = await CreateContextAsync(new FailingChangeStreamFactory());
        var started = context.Manager.Start("demo", null, null, 30, 10);

        var status = await WaitUntilFinishedAsync(context.Manager, started.WatchId);

        Assert.Equal("faulted", status.State);
        Assert.Equal("listener_error", status.FinishReason);
        Assert.Contains("standalone", status.Error, StringComparison.OrdinalIgnoreCase);
    }

    private static MongoWatchSessionManager CreateManager(
        MongoDbCdcSettings? settings = null,
        int maxRetainedEvents = MongoDbCdcSettings.DefaultMaxRetainedEvents)
    {
        return new MongoWatchSessionManager(
            settings ?? new MongoDbCdcSettings(ConfiguredUri, maxRetainedEvents),
            new TestApplicationLifetime(),
            NullLogger<MongoWatchSessionManager>.Instance);
    }

    private static async Task<TestMongoWatchContext<TFactory>> CreateContextAsync<TFactory>(
        TFactory factory,
        int maxRetainedEvents = MongoDbCdcSettings.DefaultMaxRetainedEvents)
        where TFactory : IMongoDbChangeStreamFactory
    {
        var manager = CreateManager(maxRetainedEvents: maxRetainedEvents);
        var backgroundService = new MongoDbChangeStreamBackgroundService(
            factory,
            manager,
            NullLogger<MongoDbChangeStreamBackgroundService>.Instance);
        await backgroundService.StartAsync(CancellationToken.None);
        return new TestMongoWatchContext<TFactory>(manager, backgroundService, factory);
    }

    private static MongoChangeEvent CreateEvent(
        ChangeOperation operation,
        string collection = "orders",
        string database = "demo",
        string? resumeToken = "826B335F") =>
        new(
            0,
            string.Empty,
            database,
            collection,
            operation,
            operation.ToString().ToLowerInvariant(),
            new Dictionary<string, object?> { ["_id"] = "507f1f77bcf86cd799439011" },
            operation == ChangeOperation.Delete
                ? null
                : new Dictionary<string, object?> { ["_id"] = "507f1f77bcf86cd799439011" },
            operation == ChangeOperation.Update
                ? new Dictionary<string, object?> { ["status"] = "paid" }
                : null,
            operation == ChangeOperation.Update ? ["status"] : null,
            DateTimeOffset.UtcNow,
            resumeToken,
            null);

    private static async Task<MongoWatchStatusResponse> WaitUntilFinishedAsync(
        MongoWatchSessionManager manager,
        string watchId)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!timeout.IsCancellationRequested)
        {
            var status = manager.GetStatus(watchId);
            if (status.State is not ("starting" or "running"))
            {
                return status;
            }

            await Task.Delay(10, timeout.Token);
        }

        throw new TimeoutException("The watch did not finish in time.");
    }

    private sealed class ChannelChangeStreamFactory : IMongoDbChangeStreamFactory
    {
        private readonly Channel<MongoChangeEvent> _events = Channel.CreateUnbounded<MongoChangeEvent>();
        private int _streamCount;

        public int StreamCount => Volatile.Read(ref _streamCount);

        public void Publish(MongoChangeEvent change) =>
            Assert.True(_events.Writer.TryWrite(change));

        public async IAsyncEnumerable<MongoChangeEvent> ReadChangesAsync(
            Func<string, string, bool> shouldCaptureCollection,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _streamCount);

            await foreach (var change in _events.Reader.ReadAllAsync(cancellationToken))
            {
                if (shouldCaptureCollection(change.Database, change.Collection))
                {
                    yield return change;
                }
            }
        }
    }

    private sealed class FailingChangeStreamFactory : IMongoDbChangeStreamFactory
    {
        public async IAsyncEnumerable<MongoChangeEvent> ReadChangesAsync(
            Func<string, string, bool> shouldCaptureCollection,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Yield();
            if (cancellationToken.IsCancellationRequested)
            {
                yield break;
            }

            throw new MongoDbChangeStreamException(
                "MongoDB is running as a standalone server. Change Streams require a replica set or sharded cluster.");
        }
    }

    private sealed class TestMongoWatchContext<TFactory>(
        MongoWatchSessionManager manager,
        MongoDbChangeStreamBackgroundService backgroundService,
        TFactory factory) : IAsyncDisposable
        where TFactory : IMongoDbChangeStreamFactory
    {
        public MongoWatchSessionManager Manager { get; } = manager;

        public TFactory Factory { get; } = factory;

        public async ValueTask DisposeAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await backgroundService.StopAsync(timeout.Token);
            backgroundService.Dispose();
        }
    }

    private sealed class TestApplicationLifetime : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;

        public CancellationToken ApplicationStopping => CancellationToken.None;

        public CancellationToken ApplicationStopped => CancellationToken.None;

        public void StopApplication()
        {
        }
    }
}
