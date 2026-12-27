using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Instrumentation.StackExchangeRedis;
using OpenTelemetry.Trace;
using ThreeCommerce.BuildingBlocks.Infrastructure.Observability;
using ThreeCommerce.BuildingBlocks.Infrastructure.Redis;
using ThreeCommerce.BuildingBlocks.Infrastructure.Streams;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit E17 (ADR-0107): the opt-in Valkey span instrumentation (beta, <c>Telemetry:Redis:Tracing=true</c>) is built
/// against StackExchange.Redis 2.x, while the services run 3.x (a rewritten IO core with "no API changes"). This pins
/// that, through the production <c>AddRedis</c> + <c>AddServiceTelemetry</c> wiring, a command against a real Redis
/// still yields a span from the instrumentation's source, parented to the trace that issued it.
/// </summary>
[Trait("Category", "Integration")]
[Collection(RedisCollection.Name)]
public sealed class RedisTracingTests(RedisFixture fixture)
{
    [Fact]
    public async Task A_command_inside_a_trace_produces_a_redis_span_with_StackExchange_Redis_3()
    {
        var captured = new List<Activity>();
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = "Development" });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "",
            ["ConnectionStrings:Redis"] = fixture.ConnectionString,
            [OtelExtensions.RedisTracingSetting] = "true",
        });
        builder.AddRedis();
        builder.AddServiceTelemetry("redis-trace-probe");
        builder.Services.Configure<StackExchangeRedisInstrumentationOptions>(o => o.FlushInterval = TimeSpan.FromMilliseconds(100));
        builder.Services.ConfigureOpenTelemetryTracerProvider(t => t.AddProcessor(new Capture(captured)));
        using var host = builder.Build();
        _ = host.Services.GetRequiredService<TracerProvider>();

        var connection = host.Services.GetRequiredService<IRedisConnection>();
        _ = connection.Multiplexer;
        await Eventually.PollAsync(() => Task.FromResult(connection.IsAvailable), TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(100));
        Assert.True(connection.IsAvailable, "Redis connection never became available");

        string traceId;
        using var source = new ActivitySource(StreamTracing.ActivitySourceName); // a source the provider listens to
        using (var parent = source.StartActivity("redis-trace-probe.request"))
        {
            Assert.NotNull(parent);
            traceId = parent.TraceId.ToString();
            await connection.Database!.StringSetAsync($"e17:{Guid.NewGuid():N}", "v", TimeSpan.FromMinutes(1));
        }

        await Eventually.PollAsync(
            () => Task.FromResult(Snapshot(captured).Any(a => a.Source.Name == OtelExtensions.RedisActivitySource)),
            TimeSpan.FromSeconds(15), TimeSpan.FromMilliseconds(100));

        var span = Assert.Single(Snapshot(captured), a => a.Source.Name == OtelExtensions.RedisActivitySource);
        Assert.Equal(traceId, span.TraceId.ToString());
        Assert.Contains("SET", span.DisplayName, StringComparison.OrdinalIgnoreCase);
    }

    private static List<Activity> Snapshot(List<Activity> captured)
    {
        lock (captured)
            return [.. captured];
    }

    private sealed class Capture(List<Activity> sink) : BaseProcessor<Activity>
    {
        public override void OnEnd(Activity data)
        {
            lock (sink)
                sink.Add(data);
        }
    }
}
