using System.Security.Cryptography;
using System.Text.Json;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.CRM.Data;
using Lensee.Modules.Inventory.Data;
using Lensee.Modules.Notifications.Data;
using Lensee.Modules.Operations.Data;
using Lensee.Host.Endpoints;
using Lensee.SharedKernel.Abstractions;
using Lensee.SharedKernel.Security;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Host.Infrastructure;

public sealed class MerchantExpiryRecallService
{
    public const string AlertType = "MerchantExpiryRecall";
    public const string Active = "Active";
    public const string Completed = "Completed";
    public const string NoStock = "NoStock";

    private static readonly string[] TargetRoles = [LenseeRoles.Admin, LenseeRoles.ERPAdmin, LenseeRoles.CLevel];
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly SemaphoreSlim[] GroupCommandLocks = Enumerable.Range(0, 128).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    private readonly OperationsDbContext _operations;
    private readonly NotificationsDbContext _notifications;
    private readonly CrmDbContext _crm;
    private readonly CatalogDbContext _catalog;
    private readonly InventoryDbContext _inventory;
    private readonly MerchantBatchHistoryService _history;
    private readonly IClock _clock;
    private readonly IAuditLogWriter _auditLogWriter;

    public MerchantExpiryRecallService(
        OperationsDbContext operations,
        NotificationsDbContext notifications,
        CrmDbContext crm,
        CatalogDbContext catalog,
        InventoryDbContext inventory,
        MerchantBatchHistoryService history,
        IClock clock,
        IAuditLogWriter auditLogWriter)
    {
        _operations = operations;
        _notifications = notifications;
        _crm = crm;
        _catalog = catalog;
        _inventory = inventory;
        _history = history;
        _clock = clock;
        _auditLogWriter = auditLogWriter;
    }

    public async Task<MerchantExpiryRecallConfig> GetConfigAsync(CancellationToken cancellationToken = default)
    {
        var config = await _notifications.AlertConfigs
            .FirstOrDefaultAsync(value => value.AlertType == AlertType, cancellationToken);
        if (config is null)
        {
            config = new AlertConfig
            {
                Id = Guid.NewGuid(),
                AlertType = AlertType,
                ThresholdValue = 24,
                ThresholdUnit = "Months",
                IsActive = true
            };
            _notifications.AlertConfigs.Add(config);
            await _notifications.SaveChangesAsync(cancellationToken);
        }

        return new MerchantExpiryRecallConfig(config.ThresholdValue ?? 24, config.ThresholdUnit ?? "Months", config.IsActive);
    }

    public async Task<MerchantExpiryRecallConfig> UpdateConfigAsync(int thresholdValue, string? thresholdUnit, bool isActive, CancellationToken cancellationToken = default)
    {
        if (thresholdValue is < 1 or > 120 || !string.Equals(thresholdUnit?.Trim(), "Months", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Merchant expiry recall threshold must be between 1 and 120 months.");
        }

        var config = await _notifications.AlertConfigs
            .FirstOrDefaultAsync(value => value.AlertType == AlertType, cancellationToken);
        if (config is null)
        {
            config = new AlertConfig { Id = Guid.NewGuid(), AlertType = AlertType };
            _notifications.AlertConfigs.Add(config);
        }

        config.ThresholdValue = thresholdValue;
        config.ThresholdUnit = "Months";
        config.IsActive = isActive;
        await _notifications.SaveChangesAsync(cancellationToken);
        return new MerchantExpiryRecallConfig(thresholdValue, "Months", isActive);
    }

    public async Task<MerchantExpiryRecallScanResult> ScanAsync(CancellationToken cancellationToken = default)
    {
        var config = await GetConfigAsync(cancellationToken);
        if (!config.IsActive)
        {
            return new MerchantExpiryRecallScanResult(0, 0, 0);
        }

        await using var transaction = _operations.Database.IsRelational()
            ? await _operations.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var now = _clock.EgyptNow;
        var today = DateOnly.FromDateTime(now);
        var threshold = today.AddMonths(config.ThresholdValue);
        var recalls = await _operations.MerchantExpiryRecalls.ToListAsync(cancellationToken);
        var history = await _history.LoadAsync(cancellationToken: cancellationToken);
        var initialSkuIds = history.Select(value => value.Key.SkuId).Concat(recalls.Select(value => value.SkuId)).Distinct().ToArray();
        var initialProductBySku = await _catalog.Skus.AsNoTracking().Where(value => initialSkuIds.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, value => value.ProductId, cancellationToken);
        var recallGroups = recalls.Where(value => initialProductBySku.ContainsKey(value.SkuId))
            .Select(value => new RecallGroupKey(value.MerchantId, initialProductBySku[value.SkuId], value.ExpiryDate))
            .Concat(history.Where(row => row.Key.ExpiryDate.HasValue && row.Key.ExpiryDate.Value <= threshold && initialProductBySku.ContainsKey(row.Key.SkuId))
                .Select(row => new RecallGroupKey(row.Key.MerchantId, initialProductBySku[row.Key.SkuId], row.Key.ExpiryDate!.Value)))
            .Distinct().OrderBy(value => value.MerchantId).ThenBy(value => value.ProductId).ThenBy(value => value.ExpiryDate).ToArray();
        var lockedRecallGroups = recallGroups.ToHashSet();
        using var groupLocks = await AcquireGroupCommandLocksAsync(recallGroups, cancellationToken);
        foreach (var group in recallGroups)
        {
            await LockRecallGroupAsync(group.MerchantId, group.ProductId, group.ExpiryDate, cancellationToken);
        }
        recalls = await _operations.MerchantExpiryRecalls.ToListAsync(cancellationToken);
        foreach (var recall in recalls) await _operations.Entry(recall).ReloadAsync(cancellationToken);
        history = await _history.LoadAsync(cancellationToken: cancellationToken);
        var historyByKey = history.ToDictionary(row => RecallKey(row.Key));
        var groupedSkuIds = history.Select(value => value.Key.SkuId).Concat(recalls.Select(value => value.SkuId)).Distinct().ToArray();
        var productBySku = await _catalog.Skus.AsNoTracking().Where(value => groupedSkuIds.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, value => value.ProductId, cancellationToken);
        var balanceByGroup = history.Where(value => value.Key.ExpiryDate.HasValue && productBySku.ContainsKey(value.Key.SkuId))
            .GroupBy(value => new RecallGroupKey(value.Key.MerchantId, productBySku[value.Key.SkuId], value.Key.ExpiryDate!.Value))
            .ToDictionary(group => group.Key, group => new RecallGroupBalance(
                group.Sum(value => value.SoldPhysicalPieces),
                group.Sum(value => value.ReturnedPhysicalPieces),
                group.Any(value => value.HasLegacyUnitUnknown && value.RecordedBalanceQuantity > 0)));
        var recallByKey = recalls.ToDictionary(RecallKey);
        var created = 0;
        var reopened = new HashSet<Guid>();
        var reopenedHistory = new Dictionary<Guid, RecallReopenHistory>();
        var existingRecallIds = recalls.Select(value => value.Id).ToHashSet();

        foreach (var row in history.Where(row => row.Key.ExpiryDate.HasValue && row.Key.ExpiryDate.Value <= threshold &&
                     productBySku.ContainsKey(row.Key.SkuId) && lockedRecallGroups.Contains(new RecallGroupKey(row.Key.MerchantId, productBySku[row.Key.SkuId], row.Key.ExpiryDate!.Value))))
        {
            var key = RecallKey(row.Key);
            if (!recallByKey.TryGetValue(key, out var recall))
            {
                if (RecallSoldBasis(row) <= 0 || !GroupHasOutstandingBalance(row, productBySku, balanceByGroup))
                {
                    continue;
                }

                recall = new MerchantExpiryRecall
                {
                    Id = Guid.NewGuid(),
                    MerchantId = row.Key.MerchantId,
                    SkuId = row.Key.SkuId,
                    LotNumber = row.Key.LotNumber ?? string.Empty,
                    ExpiryDate = row.Key.ExpiryDate!.Value,
                    Status = Active,
                    SoldQuantity = RecallSoldBasis(row),
                    ReturnedQuantity = RecallReturnedBasis(row),
                    CreatedAt = now,
                    UpdatedAt = now
                };
                _operations.MerchantExpiryRecalls.Add(recall);
                recalls.Add(recall);
                recallByKey[key] = recall;
                created++;
                reopened.Add(recall.Id);
                continue;
            }

            var groupOutstanding = GroupHasOutstandingBalance(row, productBySku, balanceByGroup);
            if (recall.Status == Active)
            {
                recall.SoldQuantity = RecallSoldBasis(row);
                recall.ReturnedQuantity = RecallReturnedBasis(row);
                recall.UpdatedAt = now;
                if (!groupOutstanding) Complete(recall, now);
                continue;
            }

            if (!groupOutstanding) continue;
            var hasNewSaleAfterResolution = RecallSoldBasis(row) > recall.ResolvedSoldQuantity.GetValueOrDefault();
            if ((recall.Status == Completed || recall.Status == NoStock) && hasNewSaleAfterResolution && groupOutstanding)
            {
                recall.SoldQuantity = RecallSoldBasis(row);
                recall.ReturnedQuantity = RecallReturnedBasis(row);
                reopenedHistory[recall.Id] = Reopen(recall);
                recall.UpdatedAt = now;
                reopened.Add(recall.Id);
            }
        }

        foreach (var recall in recalls)
        {
            if (!productBySku.TryGetValue(recall.SkuId, out var recallProductId) ||
                !lockedRecallGroups.Contains(new RecallGroupKey(recall.MerchantId, recallProductId, recall.ExpiryDate)))
            {
                continue;
            }
            if (!historyByKey.TryGetValue(RecallKey(recall), out var row))
            {
                if (recall.Status == Active)
                {
                    Complete(recall, now);
                }
                continue;
            }

            if (recall.Status == Active)
            {
                recall.SoldQuantity = RecallSoldBasis(row);
                recall.ReturnedQuantity = RecallReturnedBasis(row);
                recall.UpdatedAt = now;
                if (!GroupHasOutstandingBalance(row, productBySku, balanceByGroup)) Complete(recall, now);
            }
        }

        await _operations.SaveChangesAsync(cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        foreach (var (recallId, historyEntry) in reopenedHistory.Where(pair => existingRecallIds.Contains(pair.Key)))
        {
            await _auditLogWriter.WriteSystemAsync("Merchant expiry recall scan", "MerchantExpiryRecall", recallId,
                "Reopened", historyEntry, cancellationToken: cancellationToken);
        }
        var activeRecalls = recalls.Where(recall => recall.Status == Active).ToList();
        var lockedRecalls = recalls.Where(recall => productBySku.TryGetValue(recall.SkuId, out var productId) &&
            lockedRecallGroups.Contains(new RecallGroupKey(recall.MerchantId, productId, recall.ExpiryDate))).ToList();
        var notificationChanges = await SynchronizeNotificationsAsync(lockedRecalls, reopened, cancellationToken);
        return new MerchantExpiryRecallScanResult(activeRecalls.Count, created, notificationChanges);
    }

    public async Task<IReadOnlyList<MerchantExpiryRecallView>> ListAsync(string? status, Guid? merchantId, CancellationToken cancellationToken = default)
    {
        var query = _operations.MerchantExpiryRecalls.AsNoTracking().AsQueryable();
        if (merchantId.HasValue) query = query.Where(recall => recall.MerchantId == merchantId.Value);
        var recalls = await query.OrderBy(recall => recall.CreatedAt).ThenBy(recall => recall.Id).ToListAsync(cancellationToken);
        var merchantIds = recalls.Select(recall => recall.MerchantId).Distinct().ToArray();
        var recalledSkuIds = recalls.Select(recall => recall.SkuId).Distinct().ToArray();
        var merchants = await _crm.Merchants.AsNoTracking()
            .Where(merchant => merchantIds.Contains(merchant.Id))
            .ToDictionaryAsync(merchant => merchant.Id, merchant => merchant.BusinessName, cancellationToken);
        var recalledSkus = await _catalog.Skus.AsNoTracking().Include(sku => sku.Product)
            .Where(sku => recalledSkuIds.Contains(sku.Id))
            .ToDictionaryAsync(sku => sku.Id, sku => new { sku.SkuCode, sku.ProductId, ProductName = sku.Product.Name }, cancellationToken);
        var productIds = recalledSkus.Values.Select(value => value.ProductId).Distinct().ToArray();
        var skus = await _catalog.Skus.AsNoTracking().Include(sku => sku.Product)
            .Where(sku => productIds.Contains(sku.ProductId))
            .ToDictionaryAsync(sku => sku.Id, sku => new { sku.SkuCode, sku.ProductId, ProductName = sku.Product.Name }, cancellationToken);
        var history = await _history.LoadAsync(merchantId, cancellationToken: cancellationToken);
        var today = DateOnly.FromDateTime(_clock.EgyptNow);
        var result = new List<MerchantExpiryRecallView>();
        foreach (var group in recalls.Where(recall => skus.ContainsKey(recall.SkuId))
                     .GroupBy(recall => new RecallGroupKey(recall.MerchantId, skus[recall.SkuId].ProductId, recall.ExpiryDate)))
        {
            var members = group.ToList();
            // Keep the action id stable while ensuring a closed legacy child cannot
            // hide an active member from the group's return/no-stock commands.
            var anchor = members.Where(value => value.Status == Active)
                .OrderBy(value => value.CreatedAt).ThenBy(value => value.Id).FirstOrDefault()
                ?? members.OrderBy(value => value.CreatedAt).ThenBy(value => value.Id).First();
            var groupStatus = members.Any(value => value.Status == Active) ? Active
                : members.Any(value => value.Status == NoStock) ? NoStock : Completed;
            if (!string.IsNullOrWhiteSpace(status) && !string.Equals(groupStatus, status.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            var matching = history.Where(row => row.Key.MerchantId == group.Key.MerchantId && row.Key.ExpiryDate == group.Key.ExpiryDate &&
                skus.TryGetValue(row.Key.SkuId, out var sku) && sku.ProductId == group.Key.ProductId).ToList();
            var balances = matching.GroupBy(row => row.Key.SkuId).Select(skuRows =>
            {
                var sku = skus[skuRows.Key];
                return new MerchantExpiryRecallSkuBalance(skuRows.Key, sku.SkuCode,
                    skuRows.Sum(value => value.SoldPhysicalPieces), skuRows.Sum(value => value.ReturnedPhysicalPieces),
                    Math.Max(0, skuRows.Sum(value => value.SoldPhysicalPieces) - skuRows.Sum(value => value.ReturnedPhysicalPieces)), skuRows.Any(value => value.HasLegacyUnitUnknown));
            }).OrderBy(value => value.SkuCode).ToArray();
            merchants.TryGetValue(anchor.MerchantId, out var merchantName);
            var productName = skus[anchor.SkuId].ProductName;
            result.Add(new MerchantExpiryRecallView(anchor.Id, anchor.MerchantId, merchantName ?? "Unknown merchant",
                group.Key.ProductId, productName, anchor.ExpiryDate, anchor.ExpiryDate.DayNumber - today.DayNumber, groupStatus,
                balances.Sum(value => value.SoldPhysicalPieces), balances.Sum(value => value.ReturnedPhysicalPieces),
                Math.Max(0, balances.Sum(value => value.SoldPhysicalPieces) - balances.Sum(value => value.ReturnedPhysicalPieces)), balances, members.Min(value => value.CreatedAt),
                members.Max(value => value.UpdatedAt), members.Max(value => value.ResolvedAt),
                members.Select(value => value.ResolvedBy).FirstOrDefault(value => value.HasValue),
            JoinRecallNotes(members.Select(value => value.ResolutionNote)),
                // Compatibility properties for older API consumers. New clients should use skuBalances.
                anchor.SkuId, skus[anchor.SkuId].SkuCode, EmptyToNull(anchor.LotNumber),
                members.Sum(value => value.SoldQuantity), members.Sum(value => value.ReturnedQuantity),
                members.FirstOrDefault(value => value.Status == Active && value.NoStockApprovalRequestedBy.HasValue && !value.NoStockApprovalApprovedAt.HasValue) is { } pendingApproval
                    ? new MerchantRecallNoStockApproval("Pending", pendingApproval.NoStockApprovalNote, pendingApproval.NoStockApprovalRequestedBy, pendingApproval.NoStockApprovalRequestedAt)
                    : members.FirstOrDefault(value => value.NoStockApprovalRequestedBy.HasValue && value.NoStockApprovalApprovedAt.HasValue) is { } approvedApproval
                        ? new MerchantRecallNoStockApproval("Approved", approvedApproval.NoStockApprovalNote, approvedApproval.NoStockApprovalRequestedBy, approvedApproval.NoStockApprovalRequestedAt, approvedApproval.NoStockApprovalApprovedBy, approvedApproval.NoStockApprovalApprovedAt)
                        : null));
        }
        return result.OrderBy(value => value.Status == Active ? 0 : 1).ThenBy(value => value.ExpiryDate).ThenBy(value => value.MerchantName).ToList();
    }

    public async Task<MerchantRecallCommandResult<MerchantRecallReturnDraft>> CreateReturnDraftAsync(
        Guid recallId, CreateMerchantRecallReturnDraftRequest request, Guid actorId,
        Guid? actorLocationId = null, bool actorIsWarehouseClerk = false,
        CancellationToken cancellationToken = default)
    {
        var recall = await _operations.MerchantExpiryRecalls.FirstOrDefaultAsync(value => value.Id == recallId, cancellationToken);
        if (recall is null)
        {
            return MerchantRecallCommandResult<MerchantRecallReturnDraft>.Missing();
        }
        if (recall.Status != Active)
        {
            return MerchantRecallCommandResult<MerchantRecallReturnDraft>.Invalid("status", "Only an active merchant expiry recall can start a return.");
        }
        if (actorIsWarehouseClerk && (actorLocationId is null || actorLocationId.Value != request.ReceivingLocationId))
        {
            return MerchantRecallCommandResult<MerchantRecallReturnDraft>.Invalid("receivingLocationId", "Warehouse clerks can receive this return only at their assigned warehouse.");
        }
        var lines = request.Lines ?? [];
        var replacements = request.ReplacementLines ?? [];
        var mode = string.IsNullOrWhiteSpace(request.Mode) ? "Return" : request.Mode.Trim();
        if (mode is not ("Return" or "Change") || lines.Count == 0 || lines.Any(value => value.Quantity <= 0 || value.SkuId == Guid.Empty) || lines.GroupBy(value => (value.SkuId, Mode: string.IsNullOrWhiteSpace(value.EntryMode) ? "Pieces" : value.EntryMode.Trim())).Any(value => value.Count() > 1) ||
            (mode == "Return" && replacements.Count > 0) || (mode == "Change" && replacements.Any(value => value.Quantity <= 0 || value.SkuId == Guid.Empty)))
            return MerchantRecallCommandResult<MerchantRecallReturnDraft>.Invalid("lines", "Provide positive physical-piece lines.");
        if (mode == "Change" && replacements.Count > 0 && lines.Sum(value => value.Quantity) != replacements.Sum(value => value.Quantity))
            return MerchantRecallCommandResult<MerchantRecallReturnDraft>.Invalid("replacementLines", "A zero-value recall change must exchange equal physical pieces.");

        var location = await _inventory.Locations.AsNoTracking()
            .FirstOrDefaultAsync(value => value.Id == request.ReceivingLocationId && value.IsActive, cancellationToken);
        if (location is null)
        {
            return MerchantRecallCommandResult<MerchantRecallReturnDraft>.Invalid("receivingLocationId", "Receiving warehouse must exist and be active.");
        }

        var history = await _history.LoadAsync(recall.MerchantId, cancellationToken: cancellationToken);
        var groupProductId = await _catalog.Skus.AsNoTracking().Where(value => value.Id == recall.SkuId).Select(value => (Guid?)value.ProductId).FirstOrDefaultAsync(cancellationToken);
        if (groupProductId is null) return MerchantRecallCommandResult<MerchantRecallReturnDraft>.Missing();
        var row = history.FirstOrDefault(value => RecallKey(value.Key) == RecallKey(recall));
        if (row is null)
        {
            return MerchantRecallCommandResult<MerchantRecallReturnDraft>.Invalid("recall", "Recorded merchant batch history is no longer available for this recall.");
        }

        var merchant = await _crm.Merchants.AsNoTracking().FirstOrDefaultAsync(value => value.Id == recall.MerchantId && !value.IsDeleted, cancellationToken);
        var skuIds = lines.Select(value => value.SkuId).Concat(replacements.Select(value => value.SkuId)).Append(recall.SkuId).Distinct().ToArray();
        var skus = await _catalog.Skus.AsNoTracking().Include(value => value.Product).Where(value => skuIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, cancellationToken);
        if (merchant is null || skuIds.Any(id => !skus.ContainsKey(id)) ||
            skus[recall.SkuId].ProductId != groupProductId.Value ||
            lines.Any(value => skus[value.SkuId].ProductId != groupProductId.Value))
        {
            return MerchantRecallCommandResult<MerchantRecallReturnDraft>.Invalid("lines", "Returned SKUs must belong to the recalled product; replacement SKUs must exist.");
        }
        // Recall returns are new financially effective operations.  They must
        // use the same durable source identity as an operator-created return;
        // batch-history totals alone are not a safe source for stock or track
        // routing.
        var sourceLines = await _operations.OperationLines.AsNoTracking()
            .Include(value => value.Operation)
                .ThenInclude(value => value.OperationVersions)
            .Include(value => value.PieceAllocations)
            .Where(value =>
                value.Operation.ClientId == recall.MerchantId &&
                !value.Operation.IsDeleted &&
                (value.Operation.OperationType == "WholesaleSale" || value.Operation.OperationType == "RetailSale") &&
                (value.Operation.Status == "Confirmed" || value.Operation.Status == "Completed" || value.Operation.Status == "Received") &&
                skuIds.Contains(value.SkuId))
            .OrderBy(value => value.Operation.CreatedAt)
            .ThenBy(value => value.Id)
            .ToListAsync(cancellationToken);
        var packLineIds = sourceLines.Where(value => value.EntryMode == "Packs").Select(value => value.Id).ToArray();
        var packReturns = await (from allocation in _operations.OperationLineSourceAllocations.AsNoTracking()
                                 join target in _operations.OperationLines.AsNoTracking() on allocation.TargetOperationLineId equals target.Id
                                 join targetOperation in _operations.OperationLogs.AsNoTracking() on target.OperationId equals targetOperation.Id
                                 where packLineIds.Contains(allocation.SourceOperationLineId) && !targetOperation.IsDeleted &&
                                       (targetOperation.Status == "Confirmed" || targetOperation.Status == "Completed" || targetOperation.Status == "Received")
                                 select new { allocation.SourceOperationLineId, allocation.SourceBatchId, allocation.Quantity, target.EntryMode, target.PiecesPerPackSnapshot })
            .ToListAsync(cancellationToken);
        var alreadyReturnedByBatch = packReturns.GroupBy(value => (value.SourceOperationLineId, value.SourceBatchId))
            .ToDictionary(group => group.Key, group => group.Sum(value => value.EntryMode == "Packs" && value.PiecesPerPackSnapshot is > 0
                ? value.Quantity * value.PiecesPerPackSnapshot.Value
                : value.Quantity));
        var returnedPieceLots = await (from allocation in _operations.OperationLineSourceAllocations.AsNoTracking()
                                       join target in _operations.OperationLines.AsNoTracking() on allocation.TargetOperationLineId equals target.Id
                                       join targetOperation in _operations.OperationLogs.AsNoTracking() on target.OperationId equals targetOperation.Id
                                       where allocation.SourceOpenedPieceLotId.HasValue && !targetOperation.IsDeleted &&
                                             (targetOperation.Status == "Confirmed" || targetOperation.Status == "Completed" || targetOperation.Status == "Received")
                                       group new
                                       {
                                           allocation.SourceOperationLineId,
                                           PieceLotId = allocation.SourceOpenedPieceLotId!.Value,
                                           Quantity = allocation.EntryMode == "Packs" && target.PiecesPerPackSnapshot.HasValue && target.PiecesPerPackSnapshot.Value > 0
                                               ? allocation.Quantity * target.PiecesPerPackSnapshot.Value : allocation.Quantity
                                       }
                                           by new { allocation.SourceOperationLineId, PieceLotId = allocation.SourceOpenedPieceLotId!.Value } into grouped
                                       select new { grouped.Key.SourceOperationLineId, grouped.Key.PieceLotId, Quantity = grouped.Sum(value => value.Quantity) })
            .ToDictionaryAsync(value => (value.SourceOperationLineId, value.PieceLotId), value => value.Quantity, cancellationToken);
        var sourceBatches = await _inventory.InventoryBatches.AsNoTracking()
            .Where(value => skuIds.Contains(value.SkuId))
            .ToListAsync(cancellationToken);
        var sourceCandidates = new List<RecallSourceCandidate>();
        var packGroups = sourceLines.Where(value => value.EntryMode == "Packs").GroupBy(value => (value.OperationId, value.SkuId));
        foreach (var packGroup in packGroups)
        {
            var groupLines = packGroup.OrderBy(value => value.Operation.CreatedAt).ThenBy(value => value.Id).ToList();
            if (groupLines.Count == 0 || groupLines.Any(value => value.PiecesPerPackSnapshot is not > 0)) continue;
            var firstLine = groupLines[0];
            var savedAllocations = OperationsEndpoints.ReadTransferAllocations(firstLine.Operation)
                .Where(value => value.SkuId == firstLine.SkuId)
                .SelectMany(value => value.Allocations).ToList();
            var recordedBatches = savedAllocations
                .Select(allocation => sourceBatches.FirstOrDefault(batch => batch.Id == allocation.BatchId && batch.SkuId == firstLine.SkuId &&
                    batch.LocationId == firstLine.Operation.SourceLocationId))
                .Where(batch => batch is not null)
                .GroupBy(batch => batch!.Id)
                .Select(group =>
                {
                    var batch = group.First()!;
                    return new RecallPackBatchCapacity(batch.Id, MerchantBatchHistoryService.NormalizeLot(batch.LotNumber) ?? string.Empty,
                        batch.ExpiryDate, savedAllocations.Where(value => value.BatchId == batch.Id).Sum(value => value.Quantity));
                })
                .ToList();
            if (savedAllocations.Count == 0)
            {
                foreach (var sourceLine in groupLines)
                {
                    var lineLot = MerchantBatchHistoryService.NormalizeLot(sourceLine.LotNumber);
                    var fallbackBatches = sourceBatches.Where(value => value.SkuId == sourceLine.SkuId &&
                        value.LocationId == sourceLine.Operation.SourceLocationId &&
                        (!sourceLine.ExpiryDate.HasValue || value.ExpiryDate == sourceLine.ExpiryDate) &&
                        (lineLot is null || (MerchantBatchHistoryService.NormalizeLot(value.LotNumber) ?? string.Empty) == lineLot)).ToList();
                    if (fallbackBatches.Count != 1)
                    {
                        // Once a legacy sale has been returned, its first durable
                        // source allocation is stronger lineage evidence than a
                        // now-ambiguous SKU/lot lookup (a receiving warehouse may
                        // have created another batch with the same labels).
                        var knownBatchIds = packReturns.Where(value => value.SourceOperationLineId == sourceLine.Id && value.SourceBatchId.HasValue)
                            .Select(value => value.SourceBatchId!.Value).Distinct().ToArray();
                        fallbackBatches = knownBatchIds.Length == 1
                            ? fallbackBatches.Where(value => value.Id == knownBatchIds[0]).ToList()
                            : [];
                    }
                    // A legacy source line is attributed only when it resolves to one batch.
                    if (fallbackBatches.Count != 1) continue;
                    var fallback = fallbackBatches[0];
                    // A legacy label or prior-return hint resolves this exact
                    // line only. Do not let its capacity migrate to an earlier
                    // wildcard sibling during the global batch distribution.
                    recordedBatches.Add(new RecallPackBatchCapacity(fallback.Id,
                        MerchantBatchHistoryService.NormalizeLot(fallback.LotNumber) ?? string.Empty,
                        fallback.ExpiryDate, sourceLine.Quantity, sourceLine.Id));
                }
            }

            var remainingPacksByLine = groupLines.ToDictionary(value => value.Id, value => value.Quantity);
            var orderedLines = groupLines.OrderByDescending(value =>
                    (value.ExpiryDate.HasValue ? 2 : 0) + (MerchantBatchHistoryService.NormalizeLot(value.LotNumber) is not null ? 1 : 0))
                .ThenBy(value => value.Operation.CreatedAt).ThenBy(value => value.Id).ToList();
            foreach (var batch in recordedBatches.OrderBy(value => value.ExpiryDate is null).ThenBy(value => value.ExpiryDate)
                         .ThenBy(value => value.LotNumber, StringComparer.Ordinal).ThenBy(value => value.BatchId))
            {
                var remainingPacks = batch.RemainingPacks;
                foreach (var sourceLine in orderedLines.Where(value =>
                             (!batch.SourceLineId.HasValue || batch.SourceLineId == value.Id) &&
                             (!value.ExpiryDate.HasValue || value.ExpiryDate == batch.ExpiryDate) &&
                             (MerchantBatchHistoryService.NormalizeLot(value.LotNumber) is not { } lot || lot == batch.LotNumber)))
                {
                    var lineRemainder = remainingPacksByLine.GetValueOrDefault(sourceLine.Id);
                    var assignedPacks = Math.Min(remainingPacks, lineRemainder);
                    if (assignedPacks <= 0) continue;
                    remainingPacksByLine[sourceLine.Id] = lineRemainder - assignedPacks;
                    remainingPacks -= assignedPacks;
                    var candidate = sourceBatches.First(value => value.Id == batch.BatchId);
                    if (sourceLine.ExpiryDate.HasValue && sourceLine.ExpiryDate != candidate.ExpiryDate ||
                        recall.ExpiryDate != candidate.ExpiryDate ||
                        MerchantBatchHistoryService.NormalizeLot(sourceLine.LotNumber) is { } explicitLot && explicitLot != batch.LotNumber)
                    {
                        if (remainingPacks == 0) break;
                        continue;
                    }
                    var returned = alreadyReturnedByBatch.GetValueOrDefault((sourceLine.Id, (Guid?)batch.BatchId));
                    var availablePieces = Math.Max(0, assignedPacks * sourceLine.PiecesPerPackSnapshot!.Value - returned);
                    if (availablePieces > 0) sourceCandidates.Add(new RecallSourceCandidate(sourceLine, batch.BatchId, null, batch.LotNumber, batch.ExpiryDate, availablePieces));
                    if (remainingPacks == 0) break;
                }
            }
        }

        foreach (var sourceLine in sourceLines.Where(value => value.EntryMode == "Pieces"))
        {
            foreach (var piece in sourceLine.PieceAllocations.Where(value => value.ExpiryDate == recall.ExpiryDate))
            {
                var availablePieces = Math.Max(0, piece.IssuedPieceQuantity - returnedPieceLots.GetValueOrDefault((sourceLine.Id, piece.OpenedPieceLotId)));
                if (availablePieces > 0) sourceCandidates.Add(new RecallSourceCandidate(sourceLine, piece.SourceBatchId, piece.OpenedPieceLotId, piece.LotNumber, piece.ExpiryDate, availablePieces));
            }
        }

        var sourceByLine = new List<(MerchantRecallLineRequest Line, string EntryMode, List<(RecallSourceCandidate Candidate, int Quantity)> Selected, int UnallocatedPieces)>();
        foreach (var requested in lines)
        {
            var entryMode = string.Equals(requested.EntryMode, "Packs", StringComparison.OrdinalIgnoreCase) ? "Packs" : "Pieces";
            var packSize = Math.Max(1, skus[requested.SkuId].Product.PiecesPerPack ?? 1);
            var remaining = entryMode == "Packs" ? checked(requested.Quantity * packSize) : requested.Quantity;
            var selected = new List<(RecallSourceCandidate Candidate, int Quantity)>();
            foreach (var candidate in sourceCandidates.Where(value => value.Source.SkuId == requested.SkuId).OrderBy(value => value.Source.Operation.CreatedAt).ThenBy(value => value.Source.Id).ThenBy(value => value.OpenedPieceLotId))
            {
                var take = Math.Min(remaining, candidate.AvailablePieces);
                if (take <= 0) continue;
                selected.Add((candidate, take));
                candidate.AvailablePieces -= take;
                remaining -= take;
                if (remaining == 0) break;
            }
            sourceByLine.Add((requested, entryMode, selected, remaining));
        }

        var now = _clock.EgyptNow;
        var operation = new OperationLog
        {
            Id = Guid.NewGuid(),
            OperationNumber = $"OP-{now:yyyyMMddHHmmss}-{RandomNumberGenerator.GetInt32(100, 1000)}",
            OperationType = mode,
            Status = "Draft",
            SourceLocationId = request.ReceivingLocationId,
            ClientId = merchant.Id,
            ClientName = merchant.BusinessName,
            // ClientId carries the merchant account. A recall draft moves no money.
            PaymentMethod = null,
            MerchantExpiryRecallId = recall.Id,
            Notes = string.IsNullOrWhiteSpace(request.Notes) ? "Merchant expiry recall" : request.Notes.Trim(),
            CreatedBy = actorId,
            CreatedAt = now
        };
        var returnTargets = new Dictionary<OperationLine, (RecallSourceCandidate Candidate, int Quantity)>();
        foreach (var entry in sourceByLine)
        {
            var requested = entry.Line;
            var entryMode = entry.EntryMode;
            var sku = skus[requested.SkuId];
            if (entryMode == "Packs")
            {
                var firstSource = entry.Selected.Count > 0 ? entry.Selected[0].Candidate : null;
                var packLine = new OperationLine
                {
                    Id = Guid.NewGuid(),
                    OperationId = operation.Id,
                    SkuId = sku.Id,
                    ProductNameSnapshot = sku.Product.Name,
                    SkuCodeSnapshot = sku.SkuCode,
                    MerchantNameSnapshot = merchant.BusinessName,
                    Section = mode == "Change" ? "ChangeOut" : "Standard",
                    Quantity = requested.Quantity,
                    EntryMode = "Packs",
                    PiecesPerPackSnapshot = sku.Product.PiecesPerPack,
                    UnitPrice = 0,
                    LineTotal = 0,
                    LotNumber = EmptyToNull(firstSource?.LotNumber),
                    ExpiryDate = firstSource?.ExpiryDate ?? recall.ExpiryDate,
                    LineNotes = request.Notes
                };
                OperationLineOrdering.Capture(packLine, sku);
                operation.OperationLines.Add(packLine);
                if (firstSource is not null)
                {
                    returnTargets[packLine] = (firstSource, entry.Selected.Sum(value => value.Quantity));
                }
                continue;
            }
            foreach (var selected in entry.Selected)
            {
                var source = selected.Candidate;
                var target = new OperationLine { Id = Guid.NewGuid(), OperationId = operation.Id, SkuId = sku.Id, ProductNameSnapshot = sku.Product.Name, SkuCodeSnapshot = sku.SkuCode, MerchantNameSnapshot = merchant.BusinessName, Section = mode == "Change" ? "ChangeOut" : "Standard", Quantity = selected.Quantity, EntryMode = "Pieces", PiecesPerPackSnapshot = sku.Product.PiecesPerPack, UnitPrice = 0, LineTotal = 0, LotNumber = EmptyToNull(source.LotNumber), ExpiryDate = source.ExpiryDate, LineNotes = request.Notes };
                OperationLineOrdering.Capture(target, sku);
                operation.OperationLines.Add(target); returnTargets[target] = (source, selected.Quantity);
            }
            if (entry.UnallocatedPieces > 0)
            {
                // Retain the operator's physical count and recalled expiry even
                // when older source records cannot fully resolve a sale batch.
                // Product-wide recorded balance remains the safeguard; the
                // confirm flow handles any product-level discrepancy.
                var unallocatedLine = new OperationLine
                {
                    Id = Guid.NewGuid(),
                    OperationId = operation.Id,
                    SkuId = sku.Id,
                    ProductNameSnapshot = sku.Product.Name,
                    SkuCodeSnapshot = sku.SkuCode,
                    MerchantNameSnapshot = merchant.BusinessName,
                    Section = mode == "Change" ? "ChangeOut" : "Standard",
                    Quantity = entry.UnallocatedPieces,
                    EntryMode = "Pieces",
                    PiecesPerPackSnapshot = sku.Product.PiecesPerPack,
                    UnitPrice = 0,
                    LineTotal = 0,
                    LotNumber = null,
                    ExpiryDate = recall.ExpiryDate,
                    LineNotes = string.IsNullOrWhiteSpace(request.Notes)
                        ? "Some source sale allocations were unavailable; verify the physical expiry batch before confirmation."
                        : request.Notes.Trim()
                };
                OperationLineOrdering.Capture(unallocatedLine, sku);
                operation.OperationLines.Add(unallocatedLine);
            }
        }
        foreach (var replacement in replacements)
        {
            var sku = skus[replacement.SkuId];
            var replacementLine = new OperationLine { Id = Guid.NewGuid(), OperationId = operation.Id, SkuId = sku.Id, ProductNameSnapshot = sku.Product.Name, SkuCodeSnapshot = sku.SkuCode, MerchantNameSnapshot = merchant.BusinessName, Section = "ChangeIn", Quantity = replacement.Quantity, EntryMode = "Pieces", PiecesPerPackSnapshot = sku.Product.PiecesPerPack, UnitPrice = 0, LineTotal = 0, LineNotes = request.Notes };
            OperationLineOrdering.Capture(replacementLine, sku);
            operation.OperationLines.Add(replacementLine);
        }

        // As in the ordinary editor, no exception split is requested for a recall draft.
        foreach (var line in operation.OperationLines)
        {
            line.NormalQuantity = line.Quantity;
        }

        await SharedDbTransaction.ExecuteAsync(_operations, async () =>
        {
            _operations.OperationLogs.Add(operation);
            foreach (var pair in returnTargets)
            {
                _operations.OperationLineSourceAllocations.Add(new OperationLineSourceAllocation { Id = Guid.NewGuid(), TargetOperationLineId = pair.Key.Id, SourceOperationId = pair.Value.Candidate.Source.OperationId, SourceOperationLineId = pair.Value.Candidate.Source.Id, SkuId = pair.Key.SkuId, SourceBatchId = pair.Value.Candidate.BatchId, SourceOpenedPieceLotId = pair.Value.Candidate.OpenedPieceLotId, EntryMode = "Pieces", LotNumber = pair.Key.LotNumber, ExpiryDate = pair.Key.ExpiryDate, Quantity = pair.Value.Quantity, CreatedAt = now });
            }
            await _operations.SaveChangesAsync(cancellationToken);

            var version = new OperationVersion
            {
                Id = Guid.NewGuid(),
                OperationId = operation.Id,
                VersionNumber = 1,
                SnapshotData = JsonSerializer.Serialize(new
                {
                    operation.OperationType,
                    operation.Status,
                    operation.SourceLocationId,
                    operation.DestinationLocationId,
                    operation.ClientId,
                    operation.ClientName,
                    operation.RepresentativeId,
                    operation.PaymentMethod,
                    operation.Notes,
                    Lines = operation.OperationLines.Select(line => new
                    {
                        line.SkuId,
                        SkuCode = line.SkuCodeSnapshot,
                        ProductName = line.ProductNameSnapshot,
                        line.Section,
                        line.Quantity,
                        line.NormalQuantity,
                        line.ExceptionQuantity,
                        line.EntryMode,
                        line.BonusQuantity,
                        line.UnitPrice,
                        line.LineTotal,
                        line.LotNumber,
                        line.ExpiryDate,
                        Notes = line.LineNotes
                    }).ToArray(),
                    TransferAllocations = Array.Empty<object>()
                }, JsonOptions),
                Reason = "Merchant expiry recall return draft",
                EditedBy = actorId,
                EditedAt = now
            };
            _operations.OperationVersions.Add(version);
            await _operations.SaveChangesAsync(cancellationToken);
            operation.CurrentVersionId = version.Id;
            await _operations.SaveChangesAsync(cancellationToken);
        }, cancellationToken);

        return MerchantRecallCommandResult<MerchantRecallReturnDraft>.Success(
            new MerchantRecallReturnDraft(operation.Id, operation.OperationNumber, operation.Status));
    }

    public async Task<MerchantRecallCommandResult<MerchantExpiryRecallView>> RecordNoStockAsync(
        Guid recallId,
        string? note,
        Guid actorId,
        bool requiresApproval = false,
        CancellationToken cancellationToken = default)
    {
        await using var transaction = _operations.Database.IsRelational()
            ? await _operations.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var recall = await _operations.MerchantExpiryRecalls.FirstOrDefaultAsync(value => value.Id == recallId, cancellationToken);
        if (recall is null)
        {
            return MerchantRecallCommandResult<MerchantExpiryRecallView>.Missing();
        }
        using var processLock = await AcquireGroupCommandLockAsync(recall, cancellationToken);
        if (recall.Status != Active)
        {
            return MerchantRecallCommandResult<MerchantExpiryRecallView>.Invalid("status", "Only an active merchant expiry recall can be resolved as no stock.");
        }
        await LockRecallGroupAsync(recall, cancellationToken);
        await _operations.Entry(recall).ReloadAsync(cancellationToken);
        if (recall.Status != Active)
            return MerchantRecallCommandResult<MerchantExpiryRecallView>.Invalid("status", "Only an active merchant expiry recall can be resolved as no stock.");
        if (string.IsNullOrWhiteSpace(note))
        {
            return MerchantRecallCommandResult<MerchantExpiryRecallView>.Invalid("note", "A note is required when the merchant has no stock.");
        }
        if (note.Trim().Length > 1000)
        {
            return MerchantRecallCommandResult<MerchantExpiryRecallView>.Invalid("note", "The no-stock note must be 1000 characters or fewer.");
        }

        var sku = await _catalog.Skus.AsNoTracking().FirstOrDefaultAsync(value => value.Id == recall.SkuId, cancellationToken);
        if (requiresApproval)
        {
            if (sku is null) return MerchantRecallCommandResult<MerchantExpiryRecallView>.Missing();
            if (recall.Status != Active) return MerchantRecallCommandResult<MerchantExpiryRecallView>.Invalid("status", "Only an active recall can request no-stock approval.");
            if (await HasPendingNoStockApprovalInGroupAsync(recall, cancellationToken))
            {
                var existing = (await ListAsync(null, recall.MerchantId, cancellationToken)).FirstOrDefault(value =>
                    value.MerchantId == recall.MerchantId && value.ProductId == sku.ProductId && value.ExpiryDate == recall.ExpiryDate);
                if (transaction is not null) await transaction.CommitAsync(cancellationToken);
                return existing is null ? MerchantRecallCommandResult<MerchantExpiryRecallView>.Missing() : MerchantRecallCommandResult<MerchantExpiryRecallView>.Success(existing);
            }
            recall.NoStockApprovalNote = note.Trim();
            recall.NoStockApprovalRequestedBy = actorId;
            recall.NoStockApprovalRequestedAt = _clock.EgyptNow;
            recall.NoStockApprovalApprovedBy = null;
            recall.NoStockApprovalApprovedAt = null;
            recall.UpdatedAt = _clock.EgyptNow;
            await _operations.SaveChangesAsync(cancellationToken);
            await _auditLogWriter.WriteForUserAsync(actorId, string.Empty, "MerchantExpiryRecall", recall.Id,
                "NoStockApprovalRequested", new { note = recall.NoStockApprovalNote, requestedAt = recall.NoStockApprovalRequestedAt },
                cancellationToken: cancellationToken);
            var pending = (await ListAsync(null, recall.MerchantId, cancellationToken)).FirstOrDefault(value =>
                value.MerchantId == recall.MerchantId && value.ProductId == sku.ProductId && value.ExpiryDate == recall.ExpiryDate);
            if (pending is null) return MerchantRecallCommandResult<MerchantExpiryRecallView>.Missing();
            if (transaction is not null) await transaction.CommitAsync(cancellationToken);
            return MerchantRecallCommandResult<MerchantExpiryRecallView>.Success(pending);
        }
        if (await HasPendingNoStockApprovalInGroupAsync(recall, cancellationToken))
            return MerchantRecallCommandResult<MerchantExpiryRecallView>.Invalid("approval", "A no-stock request is awaiting Admin or ERPAdmin approval.");

        var result = await ResolveNoStockGroupAsync(recall, note.Trim(), actorId, null, null, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return result;
    }

    public async Task<MerchantRecallCommandResult<MerchantExpiryRecallView>> ApproveNoStockAsync(Guid recallId, Guid approverId, CancellationToken cancellationToken = default)
    {
        await using var transaction = _operations.Database.IsRelational()
            ? await _operations.Database.BeginTransactionAsync(cancellationToken)
            : null;
        var recall = await _operations.MerchantExpiryRecalls.FirstOrDefaultAsync(value => value.Id == recallId, cancellationToken);
        if (recall is null) return MerchantRecallCommandResult<MerchantExpiryRecallView>.Missing();
        using var processLock = await AcquireGroupCommandLockAsync(recall, cancellationToken);
        await LockRecallGroupAsync(recall, cancellationToken);
        await _operations.Entry(recall).ReloadAsync(cancellationToken);
        if (recall.Status == Active && (!recall.NoStockApprovalRequestedBy.HasValue || recall.NoStockApprovalApprovedAt.HasValue))
        {
            var productId = await _catalog.Skus.AsNoTracking().Where(value => value.Id == recall.SkuId).Select(value => (Guid?)value.ProductId).FirstOrDefaultAsync(cancellationToken);
            if (productId.HasValue)
            {
                var siblings = await _operations.MerchantExpiryRecalls.Where(value => value.MerchantId == recall.MerchantId && value.ExpiryDate == recall.ExpiryDate)
                    .ToListAsync(cancellationToken);
                var siblingSkuIds = siblings.Select(value => value.SkuId).Distinct().ToArray();
                var productSkuIds = await _catalog.Skus.AsNoTracking().Where(value => siblingSkuIds.Contains(value.Id) && value.ProductId == productId.Value)
                    .Select(value => value.Id).ToListAsync(cancellationToken);
                recall = siblings.FirstOrDefault(value => productSkuIds.Contains(value.SkuId) && value.Status == Active &&
                    value.NoStockApprovalRequestedBy.HasValue && !value.NoStockApprovalApprovedAt.HasValue) ?? recall;
            }
        }
        if (recall.Status != Active || !recall.NoStockApprovalRequestedBy.HasValue || recall.NoStockApprovalApprovedAt.HasValue)
            return MerchantRecallCommandResult<MerchantExpiryRecallView>.Invalid("approval", "There is no pending no-stock request for this recall.");
        var result = await ResolveNoStockGroupAsync(recall, recall.NoStockApprovalNote!, approverId, approverId, _clock.EgyptNow, cancellationToken);
        if (transaction is not null) await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private async Task LockRecallGroupAsync(MerchantExpiryRecall recall, CancellationToken cancellationToken)
    {
        if (!_operations.Database.IsRelational()) return;
        var productId = await _catalog.Skus.AsNoTracking().Where(value => value.Id == recall.SkuId)
            .Select(value => (Guid?)value.ProductId).FirstOrDefaultAsync(cancellationToken);
        if (!productId.HasValue) return;
        await LockRecallGroupAsync(recall.MerchantId, productId.Value, recall.ExpiryDate, cancellationToken);
    }

    private Task LockRecallGroupAsync(Guid merchantId, Guid productId, DateOnly expiryDate, CancellationToken cancellationToken)
    {
        if (!_operations.Database.IsRelational()) return Task.CompletedTask;
        var key = $"merchant-expiry-recall:{merchantId:N}:{productId:N}:{expiryDate:yyyy-MM-dd}";
        return _operations.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({key}, 0))", cancellationToken);
    }

    private async Task<IDisposable> AcquireGroupCommandLockAsync(MerchantExpiryRecall recall, CancellationToken cancellationToken)
    {
        var productId = await _catalog.Skus.AsNoTracking().Where(value => value.Id == recall.SkuId)
            .Select(value => (Guid?)value.ProductId).FirstOrDefaultAsync(cancellationToken);
        if (!productId.HasValue) return EmptyLockLease.Instance;
        return await AcquireGroupCommandLockAsync(new RecallGroupKey(recall.MerchantId, productId.Value, recall.ExpiryDate), cancellationToken);
    }

    private async Task<IDisposable> AcquireGroupCommandLockAsync(RecallGroupKey group, CancellationToken cancellationToken)
    {
        var gate = GetGroupCommandGate(group);
        await gate.WaitAsync(cancellationToken);
        return new SemaphoreLockLease(gate);
    }

    private async Task<IDisposable> AcquireGroupCommandLocksAsync(IEnumerable<RecallGroupKey> groups, CancellationToken cancellationToken)
    {
        var leases = new List<IDisposable>();
        try
        {
            var gates = groups.Select(GetGroupCommandGate).Distinct()
                .OrderBy(gate => Array.IndexOf(GroupCommandLocks, gate));
            foreach (var gate in gates)
            {
                await gate.WaitAsync(cancellationToken);
                leases.Add(new SemaphoreLockLease(gate));
            }
            return new CompositeLockLease(leases);
        }
        catch
        {
            for (var index = leases.Count - 1; index >= 0; index--) leases[index].Dispose();
            throw;
        }
    }

    private static SemaphoreSlim GetGroupCommandGate(RecallGroupKey group)
    {
        var key = $"{group.MerchantId:N}:{group.ProductId:N}:{group.ExpiryDate:yyyy-MM-dd}";
        return GroupCommandLocks[(StringComparer.Ordinal.GetHashCode(key) & int.MaxValue) % GroupCommandLocks.Length];
    }

    private sealed class EmptyLockLease : IDisposable
    {
        public static EmptyLockLease Instance { get; } = new();
        public void Dispose() { }
    }

    private sealed class SemaphoreLockLease(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private sealed class CompositeLockLease(IReadOnlyList<IDisposable> leases) : IDisposable
    {
        public void Dispose()
        {
            for (var index = leases.Count - 1; index >= 0; index--) leases[index].Dispose();
        }
    }

    private async Task<MerchantRecallCommandResult<MerchantExpiryRecallView>> ResolveNoStockGroupAsync(
        MerchantExpiryRecall recall, string note, Guid actorId, Guid? approverId, DateTime? approvedAt, CancellationToken cancellationToken)
    {
        var sku = await _catalog.Skus.AsNoTracking().FirstOrDefaultAsync(value => value.Id == recall.SkuId, cancellationToken);
        var recalls = await _operations.MerchantExpiryRecalls.Where(value => value.MerchantId == recall.MerchantId && value.ExpiryDate == recall.ExpiryDate).ToListAsync(cancellationToken);
        var products = await _catalog.Skus.AsNoTracking().Where(value => recalls.Select(row => row.SkuId).Contains(value.Id)).ToDictionaryAsync(value => value.Id, value => value.ProductId, cancellationToken);
        var history = await _history.LoadAsync(recall.MerchantId, cancellationToken: cancellationToken);
        if (sku is null) return MerchantRecallCommandResult<MerchantExpiryRecallView>.Missing();
        var groupMembers = recalls.Where(value => products.TryGetValue(value.SkuId, out var productId) && productId == sku.ProductId).ToList();
        var now = _clock.EgyptNow;
        foreach (var member in groupMembers.Where(value => value.Status == Active))
        {
            member.Status = NoStock;
            var sourceRow = history.FirstOrDefault(value => RecallKey(value.Key) == RecallKey(member));
            if (sourceRow is not null)
            {
                member.SoldQuantity = RecallSoldBasis(sourceRow);
                member.ReturnedQuantity = RecallReturnedBasis(sourceRow);
            }
            member.ResolvedSoldQuantity = member.SoldQuantity;
            member.ResolvedAt = now;
            member.ResolvedBy = actorId;
            // Keep the entered observation verbatim in NoStockApprovalNote and
            // retain the actors/timestamps beside it in the recall history.
            var historyNote = note;
            var combinedNote = string.IsNullOrWhiteSpace(member.ResolutionNote) ? historyNote : $"{member.ResolutionNote}\n{historyNote}";
            member.ResolutionNote = combinedNote.Length > 1000 ? combinedNote[..1000] : combinedNote;
            member.UpdatedAt = now;
            if (member.Id != recall.Id) ClearPendingNoStockApproval(member);
        }
        recall.NoStockApprovalApprovedBy = approverId;
        recall.NoStockApprovalApprovedAt = approvedAt;
        await _operations.SaveChangesAsync(cancellationToken);
        foreach (var member in groupMembers.Where(value => value.Status == NoStock))
        {
            await _auditLogWriter.WriteForUserAsync(actorId, string.Empty, "MerchantExpiryRecall", member.Id,
                approvedAt.HasValue ? "NoStockApprovedAndClosed" : "NoStockClosed",
                new
                {
                    note,
                    requestedBy = member.NoStockApprovalRequestedBy,
                    requestedAt = member.NoStockApprovalRequestedAt,
                    approvedBy = approverId,
                    approvedAt
                }, cancellationToken: cancellationToken);
        }
        foreach (var member in groupMembers) await MarkNotificationsReadAsync(member.Id, cancellationToken);
        var view = (await ListAsync(null, recall.MerchantId, cancellationToken)).First(value =>
            value.MerchantId == recall.MerchantId && value.ProductId == sku.ProductId && value.ExpiryDate == recall.ExpiryDate);
        return MerchantRecallCommandResult<MerchantExpiryRecallView>.Success(view);
    }

    private async Task<bool> HasPendingNoStockApprovalInGroupAsync(MerchantExpiryRecall recall, CancellationToken cancellationToken)
    {
        var productId = await _catalog.Skus.AsNoTracking().Where(value => value.Id == recall.SkuId)
            .Select(value => (Guid?)value.ProductId).FirstOrDefaultAsync(cancellationToken);
        if (!productId.HasValue) return false;
        var siblings = await _operations.MerchantExpiryRecalls
            .Where(value => value.MerchantId == recall.MerchantId && value.ExpiryDate == recall.ExpiryDate)
            .ToListAsync(cancellationToken);
        var siblingSkuIds = siblings.Select(value => value.SkuId).Distinct().ToArray();
        var groupSkuIds = await _catalog.Skus.AsNoTracking()
            .Where(value => siblingSkuIds.Contains(value.Id) && value.ProductId == productId.Value)
            .Select(value => value.Id).ToListAsync(cancellationToken);
        return siblings.Any(value => groupSkuIds.Contains(value.SkuId) && value.Status == Active &&
            value.NoStockApprovalRequestedBy.HasValue && !value.NoStockApprovalApprovedAt.HasValue);
    }

    public async Task ApplyConfirmedReturnAsync(OperationLog operation, CancellationToken cancellationToken = default)
    {
        if (!operation.MerchantExpiryRecallId.HasValue || operation.ClientId is not { } merchantId)
        {
            return;
        }

        var now = _clock.EgyptNow;
        var returnedLines = operation.OperationLines.Where(value => operation.OperationType == "Return" || value.Section == "ChangeOut").ToList();
        var returnedSkuIds = returnedLines.Select(value => value.SkuId).Distinct().ToArray();
        var returnedProductBySku = await _catalog.Skus.AsNoTracking().Where(value => returnedSkuIds.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, value => value.ProductId, cancellationToken);
        var affectedProductIds = returnedProductBySku.Values.Distinct().ToArray();
        var productSkuIds = await _catalog.Skus.AsNoTracking().Where(value => affectedProductIds.Contains(value.ProductId))
            .Select(value => value.Id).ToArrayAsync(cancellationToken);
        var productBySku = await _catalog.Skus.AsNoTracking().Where(value => productSkuIds.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, value => value.ProductId, cancellationToken);

        var affectedGroups = returnedLines.Where(value => value.ExpiryDate.HasValue && productBySku.ContainsKey(value.SkuId))
                     .Select(value => new RecallGroupKey(merchantId, productBySku[value.SkuId], value.ExpiryDate!.Value)).Distinct()
                     .OrderBy(value => value.MerchantId).ThenBy(value => value.ProductId).ThenBy(value => value.ExpiryDate).ToArray();
        using var groupLocks = await AcquireGroupCommandLocksAsync(affectedGroups, cancellationToken);
        foreach (var group in affectedGroups)
        {
            await LockRecallGroupAsync(group.MerchantId, group.ProductId, group.ExpiryDate, cancellationToken);
        }
        var history = await _history.LoadAsync(operation.ClientId, operation.Id, cancellationToken);
        var returnLineIds = returnedLines.Select(line => line.Id).ToArray();
        var sourceLinks = await (from allocation in _operations.OperationLineSourceAllocations.AsNoTracking()
                                 join source in _operations.OperationLines.AsNoTracking() on allocation.SourceOperationLineId equals source.Id
                                 join sale in _operations.OperationLogs.AsNoTracking() on source.OperationId equals sale.Id
                                 where returnLineIds.Contains(allocation.TargetOperationLineId) &&
                                     allocation.SourceOperationId == sale.Id && sale.ClientId == merchantId && !sale.IsDeleted &&
                                     (sale.OperationType == "WholesaleSale" || sale.OperationType == "RetailSale") && sale.Status == "Completed"
                                 select new
                                 {
                                     allocation.TargetOperationLineId,
                                     allocation.Quantity,
                                     allocation.EntryMode,
                                     source.SkuId,
                                     source.LotNumber,
                                     source.ExpiryDate
                                 }).ToListAsync(cancellationToken);
        RecallIdentity ResolveKey(OperationLine line)
        {
            var key = RecallKey(line, merchantId);
            var links = sourceLinks.Where(link => link.TargetOperationLineId == line.Id && link.SkuId == line.SkuId &&
                (!link.ExpiryDate.HasValue || link.ExpiryDate == line.ExpiryDate)).ToList();
            var pieces = line.EntryMode == "Pieces" ? line.Quantity :
                line.PiecesPerPackSnapshot is > 0 ? line.Quantity * line.PiecesPerPackSnapshot.Value : 0;
            var linkedPieces = links.Sum(link => link.EntryMode == "Pieces" ? link.Quantity :
                line.PiecesPerPackSnapshot is > 0 ? link.Quantity * line.PiecesPerPackSnapshot.Value : 0);
            var keys = links.Select(link => new RecallIdentity(merchantId, line.SkuId,
                MerchantBatchHistoryService.NormalizeLot(link.LotNumber) ?? string.Empty, line.ExpiryDate ?? DateOnly.MinValue)).Distinct().ToArray();
            if (pieces > 0 && linkedPieces == pieces && keys.Length == 1 &&
                history.Any(row => RecallKey(row.Key) == keys[0] && (row.SoldQuantity > 0 || row.SoldPhysicalPieces > 0)))
                return keys[0];
            return key;
        }
        var returnedPiecesByRecall = returnedLines.GroupBy(ResolveKey).ToDictionary(group => group.Key, group => group.Sum(line =>
            line.EntryMode == "Pieces" ? line.Quantity : line.PiecesPerPackSnapshot is > 0 ? line.Quantity * line.PiecesPerPackSnapshot.Value : 0));
        foreach (var lineGroup in returnedLines.GroupBy(ResolveKey))
        {
            var recallKey = lineGroup.Key;
            var recall = await _operations.MerchantExpiryRecalls.FirstOrDefaultAsync(value => value.MerchantId == recallKey.MerchantId && value.SkuId == recallKey.SkuId && value.LotNumber == recallKey.LotNumber && value.ExpiryDate == recallKey.ExpiryDate, cancellationToken);
            if (recall is null) continue;
            var sourceHistory = history.FirstOrDefault(value => RecallKey(value.Key) == recallKey);
            if (sourceHistory?.HasLegacyUnitUnknown == true) continue;
            recall.SoldQuantity = sourceHistory is null ? recall.SoldQuantity : RecallSoldBasis(sourceHistory);
            recall.ReturnedQuantity = (sourceHistory is null ? recall.ReturnedQuantity : RecallReturnedBasis(sourceHistory)) + returnedPiecesByRecall.GetValueOrDefault(recallKey);
            recall.UpdatedAt = now;
        }

        foreach (var group in returnedLines.Where(value => value.ExpiryDate.HasValue && productBySku.ContainsKey(value.SkuId))
                     .GroupBy(value => new RecallGroupKey(merchantId, productBySku[value.SkuId], value.ExpiryDate!.Value)))
        {
            var groupSkuIds = productBySku.Where(pair => pair.Value == group.Key.ProductId).Select(pair => pair.Key).ToArray();
            var groupHistory = history.Where(value => value.Key.MerchantId == group.Key.MerchantId &&
                value.Key.ExpiryDate == group.Key.ExpiryDate && groupSkuIds.Contains(value.Key.SkuId)).ToList();
            var hasUnknownOutstanding = groupHistory.Any(value => value.HasLegacyUnitUnknown && value.RecordedBalanceQuantity > 0);
            if (hasUnknownOutstanding) continue;

            var soldPieces = groupHistory.Sum(value => value.SoldPhysicalPieces);
            var returnedPieces = groupHistory.Sum(value => value.ReturnedPhysicalPieces) + group.Sum(value =>
                value.EntryMode == "Pieces" ? value.Quantity : value.PiecesPerPackSnapshot is > 0 ? value.Quantity * value.PiecesPerPackSnapshot.Value : 0);
            if (soldPieces <= 0 || returnedPieces < soldPieces) continue;

            var groupRecalls = await _operations.MerchantExpiryRecalls.Where(value => value.MerchantId == group.Key.MerchantId &&
                value.ExpiryDate == group.Key.ExpiryDate && groupSkuIds.Contains(value.SkuId)).ToListAsync(cancellationToken);
            foreach (var recall in groupRecalls.Where(value => value.Status == Active))
            {
                var sourceRow = groupHistory.FirstOrDefault(value => RecallKey(value.Key) == RecallKey(recall));
                if (sourceRow is null) continue;
                recall.SoldQuantity = RecallSoldBasis(sourceRow);
                recall.ReturnedQuantity = RecallReturnedBasis(sourceRow) + returnedPiecesByRecall.GetValueOrDefault(RecallKey(recall));
                Complete(recall, now);
                recall.ResolvedBy = operation.ConfirmedBy;
            }
        }
    }

    public async Task SynchronizeResolvedNotificationAsync(Guid recallId, CancellationToken cancellationToken = default)
    {
        var status = await _operations.MerchantExpiryRecalls.AsNoTracking()
            .Where(recall => recall.Id == recallId)
            .Select(recall => recall.Status)
            .FirstOrDefaultAsync(cancellationToken);
        if (!string.Equals(status, Active, StringComparison.Ordinal))
        {
            await MarkNotificationsReadAsync(recallId, cancellationToken);
        }
    }

    private async Task<int> SynchronizeNotificationsAsync(IReadOnlyCollection<MerchantExpiryRecall> recalls, IReadOnlySet<Guid> reopened, CancellationToken cancellationToken)
    {
        var recallIds = recalls.Select(recall => recall.Id).ToArray();
        var existing = await _notifications.NotificationLogs
            .Where(notification => notification.AlertType == AlertType && notification.ReferenceId.HasValue && recallIds.Contains(notification.ReferenceId.Value))
            .ToListAsync(cancellationToken);
        var active = recalls.Where(recall => recall.Status == Active).ToList();
        var merchantIds = recalls.Select(recall => recall.MerchantId).Distinct().ToArray();
        var skuIds = recalls.Select(recall => recall.SkuId).Distinct().ToArray();
        var merchants = await _crm.Merchants.AsNoTracking().Where(value => merchantIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, value => value.BusinessName, cancellationToken);
        var skus = await _catalog.Skus.AsNoTracking().Include(value => value.Product).Where(value => skuIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, value => new { value.SkuCode, value.ProductId, ProductName = value.Product.Name }, cancellationToken);
        var now = _clock.EgyptNow;
        var changes = 0;

        foreach (var recall in recalls.Where(recall => recall.Status != Active))
        {
            foreach (var notification in existing.Where(value => value.ReferenceId == recall.Id && !value.IsRead))
            {
                notification.IsRead = true;
                changes++;
            }
        }

        var groupAnchors = active.Where(value => skus.ContainsKey(value.SkuId))
            .GroupBy(value => new RecallGroupKey(value.MerchantId, skus[value.SkuId].ProductId, value.ExpiryDate))
            .Select(group => group.OrderBy(value => value.CreatedAt).ThenBy(value => value.Id).First()).ToList();
        var anchorIds = groupAnchors.Select(value => value.Id).ToHashSet();
        foreach (var duplicate in active.Where(value => !anchorIds.Contains(value.Id)))
        {
            foreach (var notification in existing.Where(value => value.ReferenceId == duplicate.Id && !value.IsRead))
            {
                notification.IsRead = true;
                changes++;
            }
        }

        foreach (var recall in groupAnchors)
        {
            merchants.TryGetValue(recall.MerchantId, out var merchantName);
            skus.TryGetValue(recall.SkuId, out var sku);
            var label = sku?.ProductName ?? "Unknown product";
            var state = recall.ExpiryDate < DateOnly.FromDateTime(now) ? "expired" : "approaching expiry";
            var skuLabels = active.Where(value => value.MerchantId == recall.MerchantId && value.ExpiryDate == recall.ExpiryDate && skus.TryGetValue(value.SkuId, out var childSku) && childSku.ProductId == sku?.ProductId)
                .Select(value => skus[value.SkuId].SkuCode).Distinct().OrderBy(value => value).ToArray();
            var message = $"Merchant expiry recall: {merchantName ?? "Unknown merchant"} has {label} ({string.Join(", ", skuLabels)}), expiring {recall.ExpiryDate:dd/MM/yyyy}. The product is {state}. Confirm physical quantities by SKU before starting a return or change.";
            var title = $"{merchantName ?? "Unknown merchant"} / {label} / {recall.ExpiryDate:dd/MM/yyyy}";
            var context = JsonSerializer.Serialize(new { recall.MerchantId, ProductId = sku?.ProductId, SkuIds = active.Where(value => value.MerchantId == recall.MerchantId && value.ExpiryDate == recall.ExpiryDate && skus.TryGetValue(value.SkuId, out var childSku) && childSku.ProductId == sku?.ProductId).Select(value => value.SkuId).Distinct(), recall.ExpiryDate }, JsonOptions);

            foreach (var role in TargetRoles)
            {
                var notification = existing.FirstOrDefault(value => value.ReferenceId == recall.Id && value.TargetRole == role);
                if (notification is null)
                {
                    var id = Guid.NewGuid();
                    notification = new NotificationLog
                    {
                        Id = id,
                        AlertType = AlertType,
                        Message = message,
                        ReferenceId = recall.Id,
                        ReferenceType = AlertType,
                        ReferenceCode = recall.Reference,
                        ReferenceTitle = title,
                        ReferenceContextJson = context,
                        TargetRole = role,
                        Channel = "InApp",
                        CreatedAt = now
                    };
                    _notifications.NotificationLogs.Add(notification);
                    existing.Add(notification);
                    changes++;
                }
                else
                {
                    notification.Message = message;
                    notification.ReferenceTitle = title;
                    notification.ReferenceContextJson = context;
                    if (reopened.Contains(recall.Id))
                    {
                        notification.IsRead = false;
                        notification.CreatedAt = now;
                    }
                    changes++;
                }
            }
        }

        if (changes > 0)
        {
            await _notifications.SaveChangesAsync(cancellationToken);
        }
        return changes;
    }

    private async Task MarkNotificationsReadAsync(Guid recallId, CancellationToken cancellationToken)
    {
        var notifications = await _notifications.NotificationLogs
            .Where(value => value.AlertType == AlertType && value.ReferenceId == recallId && !value.IsRead)
            .ToListAsync(cancellationToken);
        foreach (var notification in notifications)
        {
            notification.IsRead = true;
        }
        if (notifications.Count > 0)
        {
            // Join the caller's transaction so closing the recall and its alerts is atomic.
            await SharedDbTransaction.ExecuteAsync(_operations,
                () => _notifications.SaveChangesAsync(cancellationToken),
                cancellationToken, _notifications);
        }
    }

    private static void Complete(MerchantExpiryRecall recall, DateTime now)
    {
        recall.Status = Completed;
        recall.ResolvedAt = now;
        const string completionNote = "All recorded sales are accounted for by confirmed returns.";
        if (string.IsNullOrWhiteSpace(recall.ResolutionNote)) recall.ResolutionNote = completionNote;
        else if (!recall.ResolutionNote.Contains(completionNote, StringComparison.Ordinal))
        {
            var combinedNote = $"{recall.ResolutionNote}\n{completionNote}";
            recall.ResolutionNote = combinedNote.Length > 1000 ? combinedNote[^1000..] : combinedNote;
        }
        recall.ResolvedSoldQuantity = recall.SoldQuantity;
        ClearPendingNoStockApproval(recall);
    }

    private static RecallReopenHistory Reopen(MerchantExpiryRecall recall)
    {
        var history = new RecallReopenHistory(
            recall.Status,
            recall.ResolutionNote,
            recall.NoStockApprovalNote,
            recall.NoStockApprovalRequestedBy,
            recall.NoStockApprovalRequestedAt,
            recall.NoStockApprovalApprovedBy,
            recall.NoStockApprovalApprovedAt,
            recall.ResolvedBy,
            recall.ResolvedAt);
        var preservedNote = recall.ResolutionNote;
        if (!string.IsNullOrWhiteSpace(recall.NoStockApprovalNote))
        {
            var approvalHistory = $"No-stock request: {recall.NoStockApprovalNote}";
            if (preservedNote?.Contains(recall.NoStockApprovalNote, StringComparison.Ordinal) != true)
                preservedNote = string.IsNullOrWhiteSpace(preservedNote) ? approvalHistory : $"{preservedNote}\n{approvalHistory}";
        }
        recall.Status = Active;
        recall.ResolvedAt = null;
        recall.ResolvedBy = null;
        recall.ResolutionNote = preservedNote is { Length: > 1000 } ? preservedNote[^1000..] : preservedNote;
        recall.ResolvedSoldQuantity = null;
        ClearNoStockApprovalMetadata(recall);
        return history;
    }

    private static string? JoinRecallNotes(IEnumerable<string?> values)
    {
        var notes = values.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value!.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        return notes.Length == 0 ? null : string.Join("\n", notes);
    }

    private static void ClearPendingNoStockApproval(MerchantExpiryRecall recall)
    {
        if (!recall.NoStockApprovalRequestedBy.HasValue || recall.NoStockApprovalApprovedAt.HasValue) return;
        recall.NoStockApprovalNote = null;
        recall.NoStockApprovalRequestedBy = null;
        recall.NoStockApprovalRequestedAt = null;
        recall.NoStockApprovalApprovedBy = null;
        recall.NoStockApprovalApprovedAt = null;
    }

    private static void ClearNoStockApprovalMetadata(MerchantExpiryRecall recall)
    {
        recall.NoStockApprovalNote = null;
        recall.NoStockApprovalRequestedBy = null;
        recall.NoStockApprovalRequestedAt = null;
        recall.NoStockApprovalApprovedBy = null;
        recall.NoStockApprovalApprovedAt = null;
    }

    private static RecallIdentity RecallKey(MerchantBatchHistoryKey key) =>
        new(key.MerchantId, key.SkuId, key.LotNumber ?? string.Empty, key.ExpiryDate ?? DateOnly.MinValue);

    private static RecallIdentity RecallKey(OperationLine line, Guid merchantId) =>
        new(merchantId, line.SkuId, MerchantBatchHistoryService.NormalizeLot(line.LotNumber) ?? string.Empty, line.ExpiryDate ?? DateOnly.MinValue);

    private static RecallIdentity RecallKey(MerchantExpiryRecall recall) =>
        new(recall.MerchantId, recall.SkuId, recall.LotNumber, recall.ExpiryDate);

    private sealed record RecallReopenHistory(
        string PreviousStatus,
        string? ResolutionNote,
        string? NoStockApprovalNote,
        Guid? NoStockApprovalRequestedBy,
        DateTime? NoStockApprovalRequestedAt,
        Guid? NoStockApprovalApprovedBy,
        DateTime? NoStockApprovalApprovedAt,
        Guid? ResolvedBy,
        DateTime? ResolvedAt);

    private static string? EmptyToNull(string? value) => string.IsNullOrEmpty(value) ? null : value;

    private static bool GroupHasOutstandingBalance(
        MerchantBatchHistoryRow row,
        IReadOnlyDictionary<Guid, Guid> productBySku,
        IReadOnlyDictionary<RecallGroupKey, RecallGroupBalance> balanceByGroup)
    {
        if (!row.Key.ExpiryDate.HasValue || !productBySku.TryGetValue(row.Key.SkuId, out var productId))
            return HasOutstandingRecallBalance(row);
        var key = new RecallGroupKey(row.Key.MerchantId, productId, row.Key.ExpiryDate.Value);
        return balanceByGroup.TryGetValue(key, out var balance) &&
            (balance.SoldPhysicalPieces > balance.ReturnedPhysicalPieces || balance.HasUnknownOutstanding);
    }

    private static bool HasOutstandingRecallBalance(MerchantBatchHistoryRow row) =>
        row.RecordedBalancePhysicalPieces > 0 || row.HasLegacyUnitUnknown && row.RecordedBalanceQuantity > 0;

    private static int RecallSoldBasis(MerchantBatchHistoryRow row) =>
        row.HasLegacyUnitUnknown ? row.SoldQuantity : row.SoldPhysicalPieces;

    private static int RecallReturnedBasis(MerchantBatchHistoryRow row) =>
        row.HasLegacyUnitUnknown ? row.ReturnedQuantity : row.ReturnedPhysicalPieces;

    private sealed record RecallIdentity(Guid MerchantId, Guid SkuId, string LotNumber, DateOnly ExpiryDate);
    private sealed record RecallGroupKey(Guid MerchantId, Guid ProductId, DateOnly ExpiryDate);
    private sealed record RecallGroupBalance(int SoldPhysicalPieces, int ReturnedPhysicalPieces, bool HasUnknownOutstanding);
    private sealed class RecallPackBatchCapacity(Guid batchId, string lotNumber, DateOnly? expiryDate, int remainingPacks, Guid? sourceLineId = null)
    {
        public Guid BatchId { get; } = batchId;
        public string LotNumber { get; } = lotNumber;
        public DateOnly? ExpiryDate { get; } = expiryDate;
        public int RemainingPacks { get; set; } = remainingPacks;
        public Guid? SourceLineId { get; } = sourceLineId;
    }

    private sealed class RecallSourceCandidate(OperationLine source, Guid? batchId, Guid? openedPieceLotId, string? lotNumber, DateOnly? expiryDate, int availablePieces)
    {
        public OperationLine Source { get; } = source;
        public Guid? BatchId { get; } = batchId;
        public Guid? OpenedPieceLotId { get; } = openedPieceLotId;
        public string? LotNumber { get; } = lotNumber;
        public DateOnly? ExpiryDate { get; } = expiryDate;
        public int AvailablePieces { get; set; } = availablePieces;
    }
}

public sealed record MerchantExpiryRecallConfig(int ThresholdValue, string ThresholdUnit, bool IsActive);
public sealed record MerchantExpiryRecallScanResult(int ActiveRecalls, int CreatedRecalls, int NotificationChanges);
public sealed record MerchantRecallReturnDraft(Guid OperationId, string OperationNumber, string Status);
public sealed record MerchantExpiryRecallSkuBalance(Guid SkuId, string SkuCode, int SoldPhysicalPieces, int ReturnedPhysicalPieces, int RemainingPhysicalPieces, bool HasLegacyUnitUnknown);
public sealed record MerchantRecallNoStockApproval(string Status, string? Note, Guid? RequestedBy, DateTime? RequestedAt, Guid? ApprovedBy = null, DateTime? ApprovedAt = null);

public sealed record MerchantExpiryRecallView(
    Guid Id,
    Guid MerchantId,
    string MerchantName,
    Guid ProductId,
    string? ProductName,
    DateOnly ExpiryDate,
    int DaysToExpiry,
    string Status,
    int SoldPhysicalPieces,
    int ReturnedPhysicalPieces,
    int RemainingPhysicalPieces,
    IReadOnlyList<MerchantExpiryRecallSkuBalance> SkuBalances,
    DateTime CreatedAt,
    DateTime UpdatedAt,
    DateTime? ResolvedAt,
    Guid? ResolvedBy,
    string? ResolutionNote,
    Guid SkuId,
    string? SkuCode,
    string? LotNumber,
    int SoldQuantity,
    int ReturnedQuantity,
    MerchantRecallNoStockApproval? NoStockApproval);

public sealed record MerchantRecallCommandResult<T>(T? Value, bool NotFound, IReadOnlyDictionary<string, string[]> Errors)
{
    public static MerchantRecallCommandResult<T> Success(T value) => new(value, false, new Dictionary<string, string[]>());
    public static MerchantRecallCommandResult<T> Missing() => new(default, true, new Dictionary<string, string[]>());
    public static MerchantRecallCommandResult<T> Invalid(string field, string message) => new(default, false, new Dictionary<string, string[]> { [field] = [message] });
}
