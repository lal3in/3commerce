using MassTransit;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;

namespace ThreeCommerce.Catalog.Infrastructure.Consumers;

/// <summary>
/// Runs one batch of <c>POST /admin/products/republish-facts</c> (ADR-0079) and sends itself the next batch, so each batch
/// commits its facts and the next command in ONE outbox transaction: a crash resumes at the last committed batch, and a
/// catalogue of any size never holds an HTTP request or a single transaction open.
/// </summary>
public sealed class RepublishProductFactsConsumer(
    ProductFactsRepublisher republisher, CatalogDbContext db, ILogger<RepublishProductFactsConsumer> logger)
    : IConsumer<RepublishProductFacts>
{
    public async Task Consume(ConsumeContext<RepublishProductFacts> context)
    {
        var next = await republisher.RepublishBatchAsync(context.Message, context.CancellationToken);
        if (next is not null)
        {
            await context.Publish(next, context.CancellationToken);
        }
        else
        {
            logger.LogInformation("Republished product sellability facts for tenant {TenantId}", context.Message.TenantId);
        }

        await db.SaveChangesAsync(context.CancellationToken);
    }
}
