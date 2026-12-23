using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.Streams;

public static class StreamConsumerServiceCollectionExtensions
{
    public static IServiceCollection AddStreamConsumer<TPayload, THandler>(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName)
        where THandler : class, IStreamEventHandler<TPayload>
    {
        services.Configure<StreamConsumerOptions>(configuration.GetSection(sectionName));
        services.AddScoped<IStreamEventHandler<TPayload>, THandler>();
        services.AddScoped<StreamEventConsumerProcessor<TPayload>>();
        // In-memory dedupe is for tests / DbContext-less hosts only: it is lost on restart or rebalance.
        // Supply a DbContext (AddStreamConsumer<TPayload, THandler, TDbContext>) for the durable store.
        services.TryAddSingleton<IStreamProcessedEventStore, InMemoryStreamProcessedEventStore>();
        services.AddSingleton(sp => new StreamRetryPolicy(Math.Max(1, sp.GetRequiredService<IOptions<StreamConsumerOptions>>().Value.MaxPoisonAttempts)));
        services.AddSingleton<IStreamDeadLetterSink, InMemoryStreamDeadLetterSink>();
        services.AddHostedService<KafkaStreamConsumerService<TPayload>>();
        return services;
    }

    /// <summary>
    /// As <see cref="AddStreamConsumer{TPayload, THandler}"/> but with the durable EF-backed processed-event store
    /// (the context's model must call <c>ConfigureStreamProcessedEvents()</c>). This is the default for real services.
    /// </summary>
    public static IServiceCollection AddStreamConsumer<TPayload, THandler, TDbContext>(
        this IServiceCollection services,
        IConfiguration configuration,
        string sectionName)
        where THandler : class, IStreamEventHandler<TPayload>
        where TDbContext : DbContext
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IStreamProcessedEventStore, EfStreamProcessedEventStore<TDbContext>>();
        return services.AddStreamConsumer<TPayload, THandler>(configuration, sectionName);
    }
}
