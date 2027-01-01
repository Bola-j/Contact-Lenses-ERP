using Lensee.Modules.Identity.Data;
using Lensee.Modules.Operations.Data;
using Lensee.Host.Infrastructure;
using Lensee.SharedKernel.Abstractions;
using Lensee.SharedKernel.Primitives;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Host.Endpoints;

public static class AuditEndpoints
{
    public static RouteGroupBuilder MapAuditEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/v1/audit")
            .WithTags("Audit")
            .RequireAuthorization("audit.read");

        group.MapGet("/", ListAsync).WithName("ListAuditHistory");
        group.MapGet("/{id:guid}", GetAsync).WithName("GetAuditEvent");
        group.MapGet("/{id:guid}/navigation-reference", GetNavigationReferenceAsync).WithName("GetAuditNavigationReference");
        return group;
    }

    private static async Task<IResult> ListAsync(
        int? page,
        int? pageSize,
        DateTime? from,
        DateTime? to,
        Guid? actorId,
        string? entityType,
        string? action,
        string? search,
        IdentityDbContext dbContext,
        BusinessReferenceResolver referenceResolver,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        var request = new AuditHistoryQuery(page ?? 1, pageSize ?? 50, from, to, actorId, entityType, action, search);
        var safePage = Math.Clamp(request.Page, 1, 10_000);
        var safePageSize = Math.Clamp(request.PageSize, 1, 100);
        var query = ApplyFilters(dbContext, request);
        var total = await query.CountAsync(cancellationToken);
        var auditEvents = await query
            .OrderByDescending(value => value.CreatedAt)
            .ThenByDescending(value => value.Id)
            .Skip((safePage - 1) * safePageSize)
            .Take(safePageSize)
            .ToListAsync(cancellationToken);
        var resolved = await referenceResolver.ResolveBatchAsync(
            auditEvents.Select(value => (value.EntityType, value.EntityId)),
            cancellationToken);
        var rows = new List<AuditEventResponse>(auditEvents.Count);
        foreach (var value in auditEvents)
        {
            var hit = resolved.GetValueOrDefault((value.EntityType, value.EntityId));
            rows.Add(await ToResponseAsync(value, hit, referenceResolver, currentUser, cancellationToken));
        }

        return Results.Ok(new PagedResult<AuditEventResponse>(rows, safePage, safePageSize, total));
    }

    private static async Task<IResult> GetAsync(Guid id, IdentityDbContext dbContext, BusinessReferenceResolver referenceResolver, ICurrentUser currentUser, CancellationToken cancellationToken)
    {
        var entry = await dbContext.AuditLogs.AsNoTracking().SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (entry is null) return Results.NotFound();

        var hit = await referenceResolver.ResolveAsync(entry.EntityType, entry.EntityId, cancellationToken);
        return Results.Ok(await ToResponseAsync(entry, hit, referenceResolver, currentUser, cancellationToken));
    }

    private static async Task<IResult> GetNavigationReferenceAsync(
        Guid id,
        IdentityDbContext dbContext,
        NavigationReferenceService navigationReferences,
        BusinessReferenceResolver referenceResolver,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        var entry = await dbContext.AuditLogs.AsNoTracking().SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (entry is null || entry.EntityId == Guid.Empty || currentUser.UserId is null)
        {
            return Results.NotFound();
        }

        var presentation = AuditEventPresentation.From(entry);
        var resolved = await referenceResolver.ResolveAsync(presentation.EffectiveEntityType, entry.EntityId, cancellationToken);
        if (resolved is null ||
            !navigationReferences.TryGetDestinationForEntity(presentation.EffectiveEntityType, out var destination) ||
            !currentUser.Principal.HasClaim("permission", destination.Permission))
        {
            return Results.NotFound();
        }

        return Results.Ok(new AuditNavigationReferenceResponse(destination.Route, navigationReferences.Issue(currentUser.UserId.Value, destination, entry.EntityId)));
    }

    private static IQueryable<AuditLog> ApplyFilters(IdentityDbContext dbContext, AuditHistoryQuery request)
    {
        var query = dbContext.AuditLogs.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(request.Search))
        {
            var escapedTerm = request.Search.Trim()
                .Replace("\\", "\\\\", StringComparison.Ordinal)
                .Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal);
            var pattern = $"%{escapedTerm}%";
            query = dbContext.AuditLogs.FromSqlInterpolated($"""
                SELECT *
                FROM identity.audit_logs
                WHERE entity_type ILIKE {pattern}
                   OR action ILIKE {pattern}
                   OR COALESCE(actor_name, '') ILIKE {pattern}
                   OR COALESCE(changed_fields::text, '') ILIKE {pattern}
                """).AsNoTracking();
        }

        if (request.From is { } from) query = query.Where(value => value.CreatedAt >= from);
        if (request.To is { } to) query = query.Where(value => value.CreatedAt <= to);
        if (request.ActorId is { } actorId) query = query.Where(value => value.UserId == actorId);
        if (!string.IsNullOrWhiteSpace(request.EntityType)) query = query.Where(value => value.EntityType == request.EntityType.Trim());
        if (!string.IsNullOrWhiteSpace(request.Action)) query = query.Where(value => value.Action == request.Action.Trim());

        return query;
    }

    private static async Task<AuditEventResponse> ToResponseAsync(
        AuditLog value,
        ResolvedBusinessReference? resolved,
        BusinessReferenceResolver referenceResolver,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        var presentation = AuditEventPresentation.From(value, resolved?.Code);
        var summary = await referenceResolver.RewriteSyntheticTokensAsync(presentation.Summary, cancellationToken) ?? presentation.Summary;
        var recordName = await referenceResolver.RewriteSyntheticTokensAsync(presentation.RecordName, cancellationToken) ?? presentation.RecordName;
        var changes = new List<AuditChange>(presentation.Changes.Count);
        foreach (var change in presentation.Changes)
        {
            changes.Add(change with
            {
                Before = await referenceResolver.RewriteSyntheticTokensAsync(change.Before, cancellationToken),
                After = await referenceResolver.RewriteSyntheticTokensAsync(change.After, cancellationToken)
            });
        }

        return new(
            value.Id,
            presentation.EffectiveEntityType,
            value.EntityId,
            value.Action,
            value.ActorName ?? "Historical actor unavailable",
            value.ActorType ?? (value.UserId.HasValue ? "User" : "System"),
            value.UserId,
            value.CreatedAt,
            value.IpAddress,
            value.StockDeltaApplied,
            value.ChangedFields,
            SectionFor(presentation.EffectiveEntityType, presentation.RecordName),
            summary,
            recordName,
            changes,
            value.EntityId != Guid.Empty && resolved is not null &&
                NavigationReferenceService.TryGetDestinationByType(presentation.EffectiveEntityType, out var destination) &&
                currentUser.Principal.HasClaim("permission", destination.Permission));
    }

    private static string SectionFor(string entityType, string recordName) => entityType switch
    {
        "SystemSetting" when recordName == "Automatic replenishment schedule" => "inventory",
        "SystemSetting" when recordName == "COD charge settings" => "operations",
        "SystemSetting" when recordName == "Merchant classification settings" => "payments",
        "SystemSetting" when recordName == "Merchant expiry recall settings" => "notifications",
        "SystemSetting" => "dashboard",
        "Replenishment" => "inventory",
        "AlertRun" => "notifications",
        "User" => "admin",
        "Category" or "Brand" or "Product" or "Sku" or "ProductSku" => "catalog",
        "Merchant" or "Representative" => "crm",
        "StockBalance" or "InventoryBatch" or "InventoryReceipt" or "Inventory" => "inventory",
        "Operation" or "OperationCorrection" or "OperationCorrectionProposal" => "operations",
        "Payment" or "PaymentLog" or "PaymentSubLog" or "PaymentCollection" or "CashRecord" or "FinancialAdjustment" => "payments",
        "FinanceAccount" or "FinanceExpense" or "CLevelWithdrawal" or "CLevelWithdrawalRepayment" or "FinanceTransfer" or "FinanceOpeningBalance" or "FinanceLedgerEntry" => "finance",
        "SupplyShipment" => "supply",
        "Stocktake" => "stocktakes",
        "Notification" or "MerchantExpiryRecall" => "notifications",
        "ShopifyWebhookEvent" or "Shopify" => "integrations",
        "Export" or "ExportLog" or "Reports" => "reports",
        _ => "dashboard"
    };
}

public sealed record AuditHistoryQuery(
    int Page = 1,
    int PageSize = 50,
    DateTime? From = null,
    DateTime? To = null,
    Guid? ActorId = null,
    string? EntityType = null,
    string? Action = null,
    string? Search = null);

public sealed record AuditEventResponse(
    Guid Id,
    string EntityType,
    Guid EntityId,
    string Action,
    string ActorName,
    string ActorType,
    Guid? ActorId,
    DateTime HappenedAt,
    string? IpAddress,
    int? StockDeltaApplied,
    string? ChangedFields,
    string Section,
    string Summary,
    string RecordName,
    IReadOnlyList<AuditChange> Changes,
    bool CanOpenRecord = false);

public sealed record AuditNavigationReferenceResponse(string Route, string NavigationReference);
