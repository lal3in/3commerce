using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using MassTransit;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Support;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.Support.Domain;
using ThreeCommerce.Support.Infrastructure;
using ThreeCommerce.Support.Infrastructure.Sagas;

namespace ThreeCommerce.Support.Api.Endpoints;

public static class TicketEndpoints
{
    public static IEndpointRouteBuilder MapTickets(this IEndpointRouteBuilder app)
    {
        // Authenticated customers (incl. guests who set a password post-purchase). Guest
        // signed-link access is a documented v1 simplification. EVERY route here is owner-scoped
        // (ADR-0018 amendment 2026-11-27): only the user who placed the order — Support's order copy
        // records it (OrderSnapshot.UserId) — sees or acts on it; anyone else gets 404, never 403.
        var group = app.MapGroup("/tickets").WithTags("Support").RequireAuthorization(InternalClaimsAuth.CustomerPolicy);
        group.MapPost("/", OpenTicket);
        group.MapGet("/", ListTickets);
        group.MapGet("/by-order/{orderId:guid}", ListByOrder);
        // The customer's own refund/return requests for one order, with live lifecycle status.
        group.MapGet("/rmas/by-order/{orderId:guid}", ListRmasByOrder);
        group.MapGet("/{id:guid}", GetTicket);
        group.MapPost("/{id:guid}/messages", AddMessage);

        // Refundable lines for the caller's own order — drives the RMA UI. Was anonymous until 2026-11-27:
        // anyone holding an order id could read its gross, currency, titles and prices.
        app.MapGet("/orders/{orderId:guid}/lines", GetRefundableLines).WithTags("Support").RequireAuthorization(InternalClaimsAuth.CustomerPolicy);
        // Request a refund/return — customer selects lines; the amount is computed server-side (BL-8).
        app.MapPost("/rma", RequestRma).WithTags("Support").RequireAuthorization(InternalClaimsAuth.CustomerPolicy);
        return app;
    }

    private static async Task<Results<Created<TicketDto>, NotFound>> OpenTicket(
        OpenTicketRequest request, ClaimsPrincipal user, SupportDbContext db, IPublishEndpoint publisher, TimeProvider time, CancellationToken ct)
    {
        if (!await OrderOwnership.OwnsOrderAsync(db, request.OrderId, user, ct))
        {
            return TypedResults.NotFound();
        }

        var ticket = new Ticket
        {
            Id = Guid.CreateVersion7(),
            OrderId = request.OrderId,
            Email = request.Email,
            Reason = request.Reason,
            Status = TicketStatus.Open,
            CreatedAt = time.GetUtcNow(),
            Messages =
            [
                new TicketMessage { Id = Guid.CreateVersion7(), Author = MessageAuthor.Customer, Body = request.Message, CreatedAt = time.GetUtcNow() },
            ],
        };
        db.Tickets.Add(ticket);
        await publisher.Publish(new TicketOpened(ticket.Id, ticket.OrderId, ticket.Email, ticket.Reason.ToString()), ct);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/tickets/{ticket.Id}", ToDto(ticket));
    }

    // The caller's own tickets — those on orders they placed (every ticket names its order).
    // Keyset-paged (audit E12, ADR-0097): newest first, ?cursor=&limit= (default and max 100 — the old fixed cap), next
    // cursor in X-Next-Cursor; ownership is re-applied on every page.
    private static async Task<Ok<List<TicketDto>>> ListTickets(
        ClaimsPrincipal user, SupportDbContext db, HttpResponse response, string? cursor, int? limit, CancellationToken ct)
    {
        var owned = OrderOwnership.OwnedOrderIds(db, user);
        var page = await db.Tickets.AsNoTracking().Include(t => t.Messages)
            .Where(t => owned.Contains(t.OrderId))
            .PageAsync(t => t.CreatedAt, t => t.Id, descending: true, cursor, KeysetPaging.ClampLimit(limit, 100, 100), ct);
        KeysetPaging.WriteNextCursor(response, page.NextCursor);
        return TypedResults.Ok(page.Items.Select(t => ToDto(t)).ToList());
    }

    // Ticket history for one order (drives the customer's "your requests" thread list on the order
    // support page). Owner-only: someone else's order id reads 404.
    private static async Task<Results<Ok<List<TicketDto>>, NotFound>> ListByOrder(
        Guid orderId, ClaimsPrincipal user, SupportDbContext db, HttpResponse response, string? cursor, int? limit, CancellationToken ct)
    {
        if (!await OrderOwnership.OwnsOrderAsync(db, orderId, user, ct))
        {
            return TypedResults.NotFound();
        }

        // Paged like the list above (audit E12): default and max 100, the next cursor in X-Next-Cursor.
        var page = await db.Tickets.AsNoTracking().Include(t => t.Messages)
            .Where(t => t.OrderId == orderId)
            .PageAsync(t => t.CreatedAt, t => t.Id, descending: true, cursor, KeysetPaging.ClampLimit(limit, 100, 100), ct);
        KeysetPaging.WriteNextCursor(response, page.NextCursor);
        var tickets = page.Items.ToList();
        var attachments = await AttachmentsForTicketsAsync(db, tickets.Select(t => t.Id).ToList(), ct);
        return TypedResults.Ok(tickets.Select(t => ToDto(t, attachments)).ToList());
    }

    // Attachments for a set of tickets, grouped by ticket id (OwnerKind = "ticket").
    internal static async Task<ILookup<Guid, AttachmentDto>> AttachmentsForTicketsAsync(SupportDbContext db, List<Guid> ticketIds, CancellationToken ct)
    {
        if (ticketIds.Count == 0)
        {
            return Array.Empty<(Guid, AttachmentDto)>().ToLookup(x => x.Item1, x => x.Item2);
        }

        var rows = await db.Attachments.AsNoTracking()
            .Where(a => a.OwnerKind == "ticket" && ticketIds.Contains(a.OwnerId))
            .OrderBy(a => a.CreatedAt)
            .Select(a => new { a.OwnerId, Dto = new AttachmentDto(a.Id, a.FileName, a.ContentType, a.SizeBytes) })
            .ToListAsync(ct);
        return rows.ToLookup(r => r.OwnerId, r => r.Dto);
    }

    private static async Task<Results<Ok<TicketDto>, NotFound>> GetTicket(Guid id, ClaimsPrincipal user, SupportDbContext db, CancellationToken ct)
    {
        var ticket = await db.Tickets.AsNoTracking().Include(t => t.Messages).SingleOrDefaultAsync(t => t.Id == id, ct);
        return ticket is null || !await OrderOwnership.OwnsOrderAsync(db, ticket.OrderId, user, ct)
            ? TypedResults.NotFound()
            : TypedResults.Ok(ToDto(ticket));
    }

    private static async Task<Results<Ok<TicketDto>, NotFound>> AddMessage(
        Guid id, MessageRequest request, ClaimsPrincipal user, SupportDbContext db, TimeProvider time, CancellationToken ct)
    {
        var ticket = await db.Tickets.Include(t => t.Messages).SingleOrDefaultAsync(t => t.Id == id, ct);
        if (ticket is null || !await OrderOwnership.OwnsOrderAsync(db, ticket.OrderId, user, ct))
        {
            return TypedResults.NotFound();
        }

        var message = new TicketMessage { Id = Guid.CreateVersion7(), TicketId = ticket.Id, Author = MessageAuthor.Customer, Body = request.Body, CreatedAt = time.GetUtcNow() };
        ticket.Messages.Add(message);
        db.TicketMessages.Add(message);
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(ToDto(ticket));
    }

    private static async Task<Results<Accepted<RmaCreatedDto>, NotFound, BadRequest<string>>> RequestRma(
        RmaRequest request, ClaimsPrincipal user, SupportDbContext db, IPublishEndpoint publisher, TimeProvider time, CancellationToken ct)
    {
        // Owner-only: a request on someone else's order — or an ownerless (guest / not-yet-backfilled) one — is a 404.
        var caller = OrderOwnership.CallerId(user);
        var snapshot = caller is null ? null : await db.OrderSnapshots.Include(o => o.Lines)
            .SingleOrDefaultAsync(o => o.OrderId == request.OrderId && o.UserId == caller, ct);
        if (snapshot is null)
        {
            return TypedResults.NotFound();
        }

        // Units (and their discount + tax) already spoken for by earlier (non-denied) requests — so a second request
        // can only claim what's still refundable, the units closing a line take its remainder, and the recorded lines
        // stay honest.
        var claims = await ClaimsAsync(db, request.OrderId, ct);

        var rmaId = Guid.CreateVersion7();
        var recordLines = new List<RmaRequestLine>();

        // Server-derived amount (BL-8): empty selection => whatever is left of the whole order; else
        // the chosen lines, each capped at the still-refundable quantity. The client never sends an amount.
        // The per-line value is the DISCOUNTED one (rma_disc) — list price minus the line's allocated
        // share of the order discount — because that is what the shopper was actually charged; on a tax-EXCLUSIVE
        // store it also gives back the sales tax that was added on top (ADR-0077).
        long amount = 0;
        if (request.Lines is null || request.Lines.Count == 0)
        {
            foreach (var line in snapshot.Lines)
            {
                var refund = snapshot.Refund(line, int.MaxValue, claims.GetValueOrDefault(line.ProductId));
                if (refund.Quantity <= 0) continue;
                amount += refund.ValueMinor;
                recordLines.Add(NewRmaLine(rmaId, snapshot, line, refund));
            }
        }
        else
        {
            foreach (var sel in request.Lines)
            {
                var line = snapshot.Lines.FirstOrDefault(l => l.ProductId == sel.ProductId);
                if (line is null)
                {
                    return TypedResults.BadRequest("Unknown line in selection.");
                }

                var refund = snapshot.Refund(line, sel.Quantity, claims.GetValueOrDefault(line.ProductId));
                if (refund.Quantity <= 0) continue;
                amount += refund.ValueMinor;
                recordLines.Add(NewRmaLine(rmaId, snapshot, line, refund));
            }
        }

        amount = await CapAtRefundableGrossAsync(db, snapshot, amount, ct);
        if (amount <= 0)
        {
            return TypedResults.BadRequest("Nothing left to refund on this order.");
        }

        db.RmaRequests.Add(new RmaRequestRecord
        {
            Id = rmaId,
            OrderId = request.OrderId,
            Email = snapshot.Email,
            Reason = request.Reason,
            AmountMinor = amount,
            Currency = snapshot.Currency,
            CreatedAt = time.GetUtcNow(),
            Lines = recordLines,
        });
        await publisher.Publish(new RmaRequested(rmaId, request.OrderId, snapshot.Email, amount, request.Reason), ct);
        await db.SaveChangesAsync(ct);
        return TypedResults.Accepted((string?)null, new RmaCreatedDto(rmaId));
    }

    /// <summary>The recorded line of an RMA request: the units returned and the discount and tax they carry (ADR-0077), so
    /// <see cref="RmaRequestLine.RefundableMinor"/> reproduces <paramref name="refund"/>'s value.</summary>
    internal static RmaRequestLine NewRmaLine(Guid rmaId, OrderSnapshot snapshot, OrderSnapshotLine line, LineRefund refund) => new()
    {
        Id = Guid.CreateVersion7(),
        RmaId = rmaId,
        OrderLineId = line.OrderLineId,
        ProductId = line.ProductId,
        Title = line.Title,
        Quantity = refund.Quantity,
        UnitPriceMinor = line.UnitPriceMinor,
        DiscountMinor = Math.Min(refund.DiscountMinor, line.UnitPriceMinor * refund.Quantity),
        TaxMinor = refund.TaxMinor,
        TaxInclusive = snapshot.TaxInclusive,
    };

    /// <summary>
    /// The order-level ceiling on a refund (rma_disc). Line values can only ever be an estimate of what
    /// the shopper paid — the snapshot knows nothing of shipping, tax or an earlier partial refund — so
    /// the request is finally capped at what is left of <see cref="OrderSnapshot.GrossMinor"/> after
    /// every earlier non-denied request. Without this a discounted order's full return asked Payments
    /// for more than the captured payment, which it declined; that used to be a SILENT decline, so the
    /// RMA sat in RefundPending forever. Capping keeps the request payable, and Payments now reports a
    /// decline as <c>RefundFailed</c> either way.
    /// </summary>
    internal static async Task<long> CapAtRefundableGrossAsync(
        SupportDbContext db, OrderSnapshot snapshot, long amount, CancellationToken ct)
    {
        if (amount <= 0)
        {
            return 0;
        }

        var deniedIds = (await db.Rmas.AsNoTracking()
            .Where(s => s.OrderId == snapshot.OrderId && s.CurrentState == "Denied")
            .Select(s => s.CorrelationId).ToListAsync(ct)).ToHashSet();
        var claimed = (await db.RmaRequests.AsNoTracking()
            .Where(r => r.OrderId == snapshot.OrderId)
            .Select(r => new { r.Id, r.AmountMinor }).ToListAsync(ct))
            .Where(r => !deniedIds.Contains(r.Id))
            .Sum(r => r.AmountMinor);

        var remaining = Math.Max(0, snapshot.GrossMinor - claimed);
        return Math.Min(amount, remaining);
    }

    // What requests that haven't been denied already claimed per product on an order — units, and the discount and tax
    // they carried — used to decrement the refundable lines shown to the customer, to cap a new request server-side, and
    // to let the units that close a line take its remaining discount and tax (ADR-0077).
    internal static async Task<Dictionary<Guid, LineClaim>> ClaimsAsync(SupportDbContext db, Guid orderId, CancellationToken ct)
    {
        var records = await db.RmaRequests.AsNoTracking().Include(r => r.Lines)
            .Where(r => r.OrderId == orderId).ToListAsync(ct);
        if (records.Count == 0)
        {
            return [];
        }

        var deniedIds = (await db.Rmas.AsNoTracking()
            .Where(s => s.OrderId == orderId && s.CurrentState == "Denied")
            .Select(s => s.CorrelationId).ToListAsync(ct)).ToHashSet();

        return records.Where(r => !deniedIds.Contains(r.Id))
            .SelectMany(r => r.Lines)
            .GroupBy(l => l.ProductId)
            .ToDictionary(g => g.Key, g => new LineClaim(
                g.Sum(l => l.Quantity), g.Sum(l => l.DiscountMinor), g.Sum(l => l.TaxMinor ?? 0)));
    }

    private static async Task<Results<Ok<RefundableOrderDto>, NotFound>> GetRefundableLines(
        Guid orderId, ClaimsPrincipal user, SupportDbContext db, CancellationToken ct)
    {
        var caller = OrderOwnership.CallerId(user);
        var snap = caller is null ? null : await db.OrderSnapshots.AsNoTracking().Include(o => o.Lines)
            .SingleOrDefaultAsync(o => o.OrderId == orderId && o.UserId == caller, ct);
        if (snap is null)
        {
            return TypedResults.NotFound();
        }

        // Show what's STILL refundable: purchased quantity minus units already requested (excl. denied).
        var claims = await ClaimsAsync(db, orderId, ct);
        return TypedResults.Ok(new RefundableOrderDto(
            snap.OrderId, snap.GrossMinor, snap.Currency,
            snap.Lines
                .Select(l =>
                {
                    // Shown == refunded (rma_disc): the money the shopper gets back for those units is
                    // the DISCOUNTED value (plus the added tax on a tax-exclusive store, ADR-0077), so send it
                    // alongside the list price rather than letting the UI multiply a shelf price the order never charged.
                    var refund = snap.Refund(l, int.MaxValue, claims.GetValueOrDefault(l.ProductId));
                    return new RefundableLineDto(l.ProductId, l.Title, l.UnitPriceMinor, refund.Quantity, refund.ValueMinor);
                })
                .ToList()));
    }

    // The customer's refund/return requests for one order, each enriched with its live saga state
    // (defaults to "Requested" until the RMA saga has materialized its read-model row).
    private static async Task<Results<Ok<List<CustomerRmaDto>>, NotFound>> ListRmasByOrder(
        Guid orderId, ClaimsPrincipal user, SupportDbContext db, HttpResponse response, string? cursor, int? limit, CancellationToken ct)
    {
        if (!await OrderOwnership.OwnsOrderAsync(db, orderId, user, ct))
        {
            return TypedResults.NotFound();
        }

        var page = await db.RmaRequests.AsNoTracking().Include(r => r.Lines)
            .Where(r => r.OrderId == orderId)
            .PageAsync(r => r.CreatedAt, r => r.Id, descending: true, cursor, KeysetPaging.ClampLimit(limit, 100, 100), ct);
        KeysetPaging.WriteNextCursor(response, page.NextCursor);
        var records = page.Items.ToList();
        var states = await db.Rmas.AsNoTracking().Where(s => s.OrderId == orderId)
            .ToDictionaryAsync(s => s.CorrelationId, s => s.CurrentState, ct);
        return TypedResults.Ok(records.Select(r => new CustomerRmaDto(
            r.Id, r.AmountMinor, r.Currency, r.Reason,
            states.GetValueOrDefault(r.Id, "Requested"), r.CreatedAt,
            r.Lines.Select(l => new CustomerRmaLineDto(
                l.ProductId, l.Title, l.Quantity, l.UnitPriceMinor, l.RefundableMinor())).ToList())).ToList());
    }

    private static TicketDto ToDto(Ticket t, ILookup<Guid, AttachmentDto>? attachments = null) => new(
        t.Id, t.OrderId, t.Email, t.Reason.ToString(), t.Status.ToString(), t.CreatedAt,
        t.Messages.OrderBy(m => m.CreatedAt).Select(m => new MessageDto(m.Author.ToString(), m.Body, m.CreatedAt)).ToList(),
        attachments?[t.Id].ToList() ?? []);
}

public record OpenTicketRequest([property: Required] Guid OrderId, [property: Required, EmailAddress] string Email, [property: Required] TicketReason Reason, [property: Required] string Message);
public record MessageRequest([property: Required] string Body);
public record RmaLineSelection([property: Required] Guid ProductId, [property: Range(1, 999)] int Quantity);
public record RmaRequest([property: Required] Guid OrderId, [property: Required] string Reason, List<RmaLineSelection>? Lines);
// RefundableAmountMinor / RefundAmountMinor are APPENDED with defaults (positional records): the
// discounted value of the units, i.e. the money that actually comes back (rma_disc).
public record RefundableLineDto(Guid ProductId, string Title, long UnitPriceMinor, int Quantity, long RefundableAmountMinor = 0);
public record RefundableOrderDto(Guid OrderId, long GrossMinor, string Currency, List<RefundableLineDto> Lines);
public record CustomerRmaLineDto(Guid ProductId, string Title, int Quantity, long UnitPriceMinor, long RefundAmountMinor = 0);
public record CustomerRmaDto(Guid Id, long AmountMinor, string Currency, string Reason, string State, DateTimeOffset CreatedAt, List<CustomerRmaLineDto> Lines);
public record MessageDto(string Author, string Body, DateTimeOffset CreatedAt);
public record TicketDto(Guid Id, Guid OrderId, string Email, string Reason, string Status, DateTimeOffset CreatedAt, List<MessageDto> Messages, List<AttachmentDto> Attachments);
public record RmaCreatedDto(Guid RmaId);
