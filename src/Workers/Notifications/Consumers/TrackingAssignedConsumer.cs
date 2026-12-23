using MassTransit;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.Workers.Notifications.Email;

namespace ThreeCommerce.Workers.Notifications.Consumers;

public sealed class TrackingAssignedConsumer(
    IEmailSender sender, EmailTemplates templates, IOrderEmailLookup lookup, DeliveryLog deliveries, ILogger<TrackingAssignedConsumer> logger)
    : IConsumer<TrackingAssigned>
{
    public async Task Consume(ConsumeContext<TrackingAssigned> context)
    {
        var m = context.Message;
        var to = await lookup.EmailForOrderAsync(m.OrderId, context.CancellationToken);
        if (string.IsNullOrWhiteSpace(to))
        {
            // Never a placeholder address (audit E9/F9): no known recipient = a visible failed delivery, not a misdirected email.
            logger.LogWarning("Tracking email for order {OrderId} not sent: no recipient email is known for it", m.OrderId);
            await deliveries.RecordFailureAsync("(unknown)", "Your order has shipped", $"tracking-assigned:{m.OrderId:D}",
                "No recipient email known for the order (OrderConfirmed was never seen or has been purged)");
            return;
        }

        await sender.SendAsync(templates.TrackingAssigned(to, m.OrderId, m.Carrier, m.TrackingNumber), context.CancellationToken);
    }
}
