using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;
using ThreeCommerce.BuildingBlocks.Contracts.Streams;
using ThreeCommerce.BuildingBlocks.Infrastructure.Streams;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Kafka stream lane hardening (audit F8, ADR-0034 amendment). Unit lane: a transient handler error retries then
/// succeeds; a persistent one dead-letters after N attempts. Integration lane (Postgres): two concurrent relays never
/// publish the same row (FOR UPDATE SKIP LOCKED + lease), a crashed relay's lease expires, and the durable
/// processed-event store still dedupes after a "restart" (fresh DbContext, fresh processor).
/// </summary>
public sealed class StreamLaneHardeningTests
{
    private sealed record Payload(string Status);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static StreamEventEnvelope<Payload> Envelope(Guid? eventId = null) => StreamEventEnvelope<Payload>.Create(
        eventId ?? Guid.CreateVersion7(), "OrderConfirmed", 1, DateTimeOffset.UtcNow, "ordering",
        Guid.CreateVersion7(), Guid.CreateVersion7().ToString(), "tenant:order", StreamPrivacyClass.Internal, new Payload("confirmed"));

    private sealed class FlakyHandler(int failures) : IStreamEventHandler<Payload>
    {
        public int Calls { get; private set; }

        public Task HandleAsync(StreamConsumedEvent<Payload> message, CancellationToken cancellationToken = default)
        {
            Calls++;
            if (Calls <= failures)
                throw new InvalidOperationException("transient");
            return Task.CompletedTask;
        }
    }

    private static StreamEventConsumerProcessor<Payload> Processor(
        IStreamEventHandler<Payload> handler, IStreamProcessedEventStore store, InMemoryStreamDeadLetterSink dlq, int attempts = 3) =>
        new(handler, store, dlq, NullLogger<StreamEventConsumerProcessor<Payload>>.Instance, new StreamRetryPolicy(attempts, TimeSpan.Zero));

    private static Task<StreamConsumerProcessResult> Run(StreamEventConsumerProcessor<Payload> p, StreamEventEnvelope<Payload> e) =>
        p.ProcessAsync(StreamTopics.CommerceOrders, e.PartitionKey, 1, JsonSerializer.Serialize(e, Web), new Dictionary<string, string>(), "commerce.orders.dlq");

    [Fact]
    public async Task A_transient_handler_error_is_retried_then_succeeds_without_dead_lettering()
    {
        var handler = new FlakyHandler(failures: 2);
        var dlq = new InMemoryStreamDeadLetterSink();

        var result = await Run(Processor(handler, new InMemoryStreamProcessedEventStore(), dlq), Envelope());

        Assert.Equal(StreamConsumerProcessResult.Processed, result);
        Assert.Equal(3, handler.Calls);
        Assert.Empty(dlq.Messages);
    }

    [Fact]
    public async Task A_persistent_handler_error_dead_letters_after_the_configured_attempts_and_is_not_marked_processed()
    {
        var handler = new FlakyHandler(failures: int.MaxValue);
        var dlq = new InMemoryStreamDeadLetterSink();
        var store = new InMemoryStreamProcessedEventStore();
        var envelope = Envelope();

        var result = await Run(Processor(handler, store, dlq, attempts: 4), envelope);

        Assert.Equal(StreamConsumerProcessResult.DeadLettered, result);
        Assert.Equal(4, handler.Calls);
        Assert.Single(dlq.Messages);
        Assert.False(await store.HasProcessedAsync(envelope.EventId));
    }

    [Fact]
    public async Task A_stuck_in_memory_lease_expires_and_a_second_claim_inside_the_lease_gets_nothing()
    {
        var store = new InMemoryStreamOutboxStore();
        await new StreamOutboxStager(store).StageAsync(StreamTopics.CommerceOrders, Envelope());
        var now = DateTimeOffset.UtcNow.AddSeconds(1);

        Assert.Single(await store.ClaimBatchAsync(10, now));
        Assert.Empty(await store.ClaimBatchAsync(10, now.AddSeconds(30)));
        Assert.Single(await store.ClaimBatchAsync(10, now.Add(EfStreamOutboxStore<DbContext>.DefaultLease).AddSeconds(1)));
    }

    // ---- Postgres ------------------------------------------------------------------------------------------------

    private sealed class LaneDbContext(DbContextOptions<LaneDbContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.HasDefaultSchema("lanetest"); // the raw claim SQL must be schema-qualified (ADR-0022)
            modelBuilder.ConfigureStreamOutbox().ConfigureStreamProcessedEvents();
        }
    }

    private sealed class SlowRecordingProducer : IStreamEventProducer
    {
        public ConcurrentBag<Guid> Published { get; } = [];

        public async Task<StreamPublishResult> PublishAsync<TPayload>(string topic, StreamEventEnvelope<TPayload> envelope, CancellationToken cancellationToken = default)
        {
            await Task.Delay(200, cancellationToken); // hold the batch long enough for the other relay to overlap
            Published.Add(envelope.EventId);
            return new StreamPublishResult(topic, envelope.PartitionKey, 0);
        }
    }

    [Trait("Category", "Integration")]
    public sealed class OnPostgres : IAsyncLifetime
    {
        private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:18").Build();

        public async Task InitializeAsync()
        {
            await postgres.StartAsync();
            await using var db = NewContext();
            await db.Database.EnsureCreatedAsync();
        }

        public Task DisposeAsync() => postgres.DisposeAsync().AsTask();

        private LaneDbContext NewContext() =>
            new(new DbContextOptionsBuilder<LaneDbContext>().UseNpgsql(postgres.GetConnectionString()).Options);

        [Fact]
        public async Task Two_concurrent_relays_never_publish_the_same_row()
        {
            var ids = new List<Guid>();
            await using (var seed = NewContext())
            {
                var stager = new StreamOutboxStager(new EfStreamOutboxStore<LaneDbContext>(seed));
                for (var i = 0; i < 20; i++)
                {
                    var e = Envelope();
                    ids.Add(e.EventId);
                    await stager.StageAsync(StreamTopics.CommerceOrders, e);
                }

                await seed.SaveChangesAsync();
            }

            var producer = new SlowRecordingProducer();
            Task<StreamOutboxRelayResult> RelayAsync()
            {
                var db = NewContext();
                var relay = new StreamOutboxRelay(new EfStreamOutboxStore<LaneDbContext>(db), producer, TimeProvider.System, NullLogger<StreamOutboxRelay>.Instance);
                return relay.RelayOnceAsync(batchSize: 20);
            }

            var results = await Task.WhenAll(RelayAsync(), RelayAsync(), RelayAsync());

            Assert.Equal(20, results.Sum(r => r.Published));
            Assert.Equal(ids.Order(), producer.Published.Order()); // each exactly once, none twice
            await using var check = NewContext();
            Assert.Equal(20, await check.Set<StreamOutboxMessage>().CountAsync(x => x.PublishedAt != null));
        }

        [Fact]
        public async Task A_claimed_but_never_published_row_comes_back_after_the_lease_expires()
        {
            await using (var seed = NewContext())
            {
                await new StreamOutboxStager(new EfStreamOutboxStore<LaneDbContext>(seed)).StageAsync(StreamTopics.CommerceOrders, Envelope());
                await seed.SaveChangesAsync();
            }

            var now = DateTimeOffset.UtcNow.AddSeconds(1);
            await using var crashed = NewContext();
            Assert.Single(await new EfStreamOutboxStore<LaneDbContext>(crashed).ClaimBatchAsync(10, now)); // relay dies here

            await using var other = NewContext();
            var store = new EfStreamOutboxStore<LaneDbContext>(other);
            Assert.Empty(await store.ClaimBatchAsync(10, now.AddSeconds(30)));
            Assert.Single(await store.ClaimBatchAsync(10, now.Add(EfStreamOutboxStore<LaneDbContext>.DefaultLease).AddSeconds(1)));
        }

        [Fact]
        public async Task Durable_dedupe_survives_a_restart()
        {
            var envelope = Envelope();
            var firstHandler = new FlakyHandler(0);
            await using (var db1 = NewContext())
            {
                var p = Processor(firstHandler, new EfStreamProcessedEventStore<LaneDbContext>(db1, TimeProvider.System), new InMemoryStreamDeadLetterSink());
                Assert.Equal(StreamConsumerProcessResult.Processed, await Run(p, envelope));
            }

            // "restart": brand-new context, store and processor — only the database is shared
            var secondHandler = new FlakyHandler(0);
            await using var db2 = NewContext();
            var p2 = Processor(secondHandler, new EfStreamProcessedEventStore<LaneDbContext>(db2, TimeProvider.System), new InMemoryStreamDeadLetterSink());

            Assert.Equal(StreamConsumerProcessResult.Duplicate, await Run(p2, envelope));
            Assert.Equal(0, secondHandler.Calls);

            // a racing second mark of the same id is a no-op, not a crash
            await new EfStreamProcessedEventStore<LaneDbContext>(db2, TimeProvider.System).MarkProcessedAsync(envelope.EventId);
        }
    }
}
