using System.Text.Json;
using Lensee.Modules.Operations.Data;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Host.Infrastructure;

public sealed class MerchantBatchHistoryService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly OperationsDbContext _operations;

    public MerchantBatchHistoryService(OperationsDbContext operations)
    {
        _operations = operations;
    }

    public async Task<IReadOnlyList<MerchantBatchHistoryRow>> LoadAsync(
        Guid? merchantId = null,
        Guid? excludeOperationId = null,
        CancellationToken cancellationToken = default,
        bool eligibilityOnly = false)
    {
        var query = _operations.OperationLogs
            .AsNoTracking()
            .Include(operation => operation.OperationLines)
                .ThenInclude(line => line.PieceAllocations)
            .Include(operation => operation.OperationLines)
                .ThenInclude(line => line.SourceAllocations)
            .Include(operation => operation.OperationVersions)
            .Where(operation =>
                operation.ClientId.HasValue &&
                operation.Id != excludeOperationId &&
                !operation.IsDeleted &&
                ((operation.Status == "Completed" &&
                    (operation.OperationType == "WholesaleSale" || operation.OperationType == "RetailSale")) ||
                 (operation.Status == "Confirmed" &&
                    (operation.OperationType == "Return" || operation.OperationType == "Change"))));

        if (merchantId.HasValue)
        {
            query = query.Where(operation => operation.ClientId == merchantId.Value);
        }

        var operations = await query.ToListAsync(cancellationToken);
        var sold = new Dictionary<MerchantBatchHistoryKey, QuantityState>();
        var returned = new Dictionary<MerchantBatchHistoryKey, ValueState>();
        var returns = new List<(Guid MerchantId, OperationLine Line)>();

        foreach (var operation in operations)
        {
            var operationMerchantId = operation.ClientId!.Value;
            if (operation.OperationType is "WholesaleSale" or "RetailSale")
            {
                var allocations = ReadAllocations(operation);
                if (allocations.Count > 0)
                {
                    foreach (var allocation in allocations)
                    {
                        foreach (var batch in allocation.Allocations)
                        {
                            AddSold(
                                sold,
                                new MerchantBatchHistoryKey(operationMerchantId, allocation.SkuId, NormalizeLot(batch.LotNumber), batch.ExpiryDate),
                                batch.Quantity,
                                ToPhysicalPieces(batch.Quantity, operation.OperationLines.Where(line => line.SkuId == allocation.SkuId && line.EntryMode == "Packs").Select(line => line.PiecesPerPackSnapshot).FirstOrDefault()),
                                operation.OperationLines.Where(line => line.SkuId == allocation.SkuId && line.EntryMode == "Packs").Sum(line => line.LineTotal) * batch.Quantity / Math.Max(1, operation.OperationLines.Where(line => line.SkuId == allocation.SkuId && line.EntryMode == "Packs").Sum(line => line.Quantity)),
                                operation.ConfirmedAt ?? operation.CreatedAt,
                                operation.OperationLines.Where(line => line.SkuId == allocation.SkuId && line.EntryMode == "Packs").Select(line => line.PiecesPerPackSnapshot).FirstOrDefault() is not > 0);
                        }
                    }
                }
                else
                {
                    foreach (var line in operation.OperationLines.Where(line => line.EntryMode == "Packs"))
                    {
                        AddSold(
                            sold,
                            new MerchantBatchHistoryKey(operationMerchantId, line.SkuId, NormalizeLot(line.LotNumber), line.ExpiryDate),
                            line.Quantity,
                            ToPhysicalPieces(line.Quantity, line.PiecesPerPackSnapshot),
                            line.LineTotal,
                            operation.ConfirmedAt ?? operation.CreatedAt,
                            line.PiecesPerPackSnapshot is not > 0);
                    }
                }

                foreach (var line in operation.OperationLines.Where(line => line.EntryMode == "Pieces"))
                {
                    if (line.PieceAllocations.Count == 0 || line.PieceAllocations.Sum(value => value.IssuedPieceQuantity) != line.Quantity)
                    {
                        AddSold(sold, new MerchantBatchHistoryKey(operationMerchantId, line.SkuId, NormalizeLot(line.LotNumber), line.ExpiryDate), 0, 0, 0m, operation.ConfirmedAt ?? operation.CreatedAt, true);
                        continue;
                    }

                    foreach (var allocation in line.PieceAllocations)
                    {
                        AddSold(
                            sold,
                            new MerchantBatchHistoryKey(operationMerchantId, line.SkuId, NormalizeLot(allocation.LotNumber), allocation.ExpiryDate),
                            0,
                            allocation.IssuedPieceQuantity,
                            line.LineTotal * allocation.IssuedPieceQuantity / Math.Max(1, line.Quantity),
                            operation.ConfirmedAt ?? operation.CreatedAt,
                            false);
                    }
                }
            }
            else if (operation.OperationType == "Return")
            {
                foreach (var line in operation.OperationLines)
                {
                    returns.Add((operationMerchantId, line));
                }
            }
            else if (operation.OperationType == "Change" && !eligibilityOnly)
            {
                foreach (var line in operation.OperationLines.Where(line => line.Section == "ChangeOut"))
                {
                    returns.Add((operationMerchantId, line));
                }
            }
        }

        var saleLines = operations.Where(o => o.OperationType is "WholesaleSale" or "RetailSale")
            .SelectMany(o => o.OperationLines.Select(line => (o.ClientId, OperationId: o.Id, Line: line)))
            .ToDictionary(value => value.Line.Id);
        foreach (var (returnMerchantId, line) in returns)
        {
            var key = new MerchantBatchHistoryKey(returnMerchantId, line.SkuId, NormalizeLot(line.LotNumber), line.ExpiryDate);
            var sourceKeys = line.SourceAllocations.Select(allocation =>
            {
                if (!saleLines.TryGetValue(allocation.SourceOperationLineId, out var source) ||
                    source.OperationId != allocation.SourceOperationId || source.ClientId != returnMerchantId ||
                    source.Line.SkuId != line.SkuId ||
                    (source.Line.ExpiryDate.HasValue && source.Line.ExpiryDate != line.ExpiryDate)) return null;
                return new MerchantBatchHistoryKey(returnMerchantId, line.SkuId, NormalizeLot(source.Line.LotNumber), line.ExpiryDate);
            }).Distinct().ToArray();
            var allocatedPieces = line.SourceAllocations.Sum(a => a.EntryMode == "Pieces" ? a.Quantity :
                line.PiecesPerPackSnapshot is > 0 ? a.Quantity * line.PiecesPerPackSnapshot.Value : 0);
            var linePieces = ToPhysicalPieces(line.Quantity, line.EntryMode == "Pieces" ? 1 : line.PiecesPerPackSnapshot);
            if (linePieces > 0 && allocatedPieces == linePieces &&
                sourceKeys.Length == 1 && sourceKeys[0] is { } sourceKey && sold.ContainsKey(sourceKey))
                key = sourceKey;
            AddReturned(returned, key, line.EntryMode == "Packs" ? line.Quantity : 0,
                ToPhysicalPieces(line.Quantity, line.EntryMode == "Pieces" ? 1 : line.PiecesPerPackSnapshot),
                line.NormalValue + line.ExceptionValue, line.EntryMode != "Pieces" && line.PiecesPerPackSnapshot is not > 0);
        }

        return sold.Keys.Concat(returned.Keys)
            .Distinct()
            .Select(key =>
            {
                sold.TryGetValue(key, out var sale);
                returned.TryGetValue(key, out var returnedState);
                return new MerchantBatchHistoryRow(
                    key,
                    sale?.Quantity ?? 0,
                    sale?.Value ?? 0m,
                    returnedState?.Quantity ?? 0,
                    returnedState?.Value ?? 0m,
                    sale?.LatestSaleAt,
                    sale?.PhysicalQuantity ?? 0,
                    returnedState?.PhysicalQuantity ?? 0,
                    (sale?.HasLegacyUnitUnknown ?? false) || (returnedState?.HasLegacyUnitUnknown ?? false));
            })
            .OrderBy(row => row.Key.MerchantId)
            .ThenBy(row => row.Key.SkuId)
            .ThenBy(row => row.Key.ExpiryDate)
            .ThenBy(row => row.Key.LotNumber)
            .ToList();
    }

    public async Task<IReadOnlyList<MerchantHistoryProductRow>> LoadMerchantHistoryAsync(
        Guid? merchantId = null,
        CancellationToken cancellationToken = default)
    {
        var query = _operations.OperationLogs
            .AsNoTracking()
            .Include(operation => operation.OperationLines)
                .ThenInclude(line => line.PieceAllocations)
            .Include(operation => operation.OperationLines)
                .ThenInclude(line => line.SourceAllocations)
            .Include(operation => operation.OperationVersions)
            .Where(operation => operation.ClientId.HasValue && !operation.IsDeleted &&
                ((operation.Status == "Completed" && (operation.OperationType == "WholesaleSale" || operation.OperationType == "RetailSale")) ||
                 (operation.Status == "Confirmed" && (operation.OperationType == "Return" || operation.OperationType == "Change"))));
        if (merchantId.HasValue)
        {
            query = query.Where(operation => operation.ClientId == merchantId.Value);
        }

        var operations = await query.OrderBy(operation => operation.ConfirmedAt ?? operation.CreatedAt)
            .ThenBy(operation => operation.OperationNumber)
            .ToListAsync(cancellationToken);
        var operationNumbers = operations.ToDictionary(operation => operation.Id, operation => operation.OperationNumber);
        var balances = new Dictionary<(Guid MerchantId, Guid SkuId, DateOnly? ExpiryDate), (int Sold, int Returned, bool Unknown)>();
        var sources = new Dictionary<(Guid MerchantId, Guid SkuId, DateOnly? ExpiryDate), List<MerchantHistorySource>>();

        void Add(Guid merchant, Guid sku, DateOnly? expiry, bool sale, int pieces, bool unknown, MerchantHistorySource source)
        {
            var key = (merchant, sku, expiry);
            balances.TryGetValue(key, out var current);
            balances[key] = (current.Sold + (sale ? pieces : 0), current.Returned + (sale ? 0 : pieces), current.Unknown || unknown);
            if (!sources.TryGetValue(key, out var list)) sources[key] = list = [];
            list.Add(source with { HasLegacyUnitUnknown = unknown });
        }

        foreach (var operation in operations)
        {
            var merchant = operation.ClientId!.Value;
            var sale = operation.OperationType is "WholesaleSale" or "RetailSale";
            var timestamp = operation.ConfirmedAt ?? operation.CreatedAt;
            if (sale)
            {
                var transfer = ReadAllocations(operation);
                foreach (var allocation in transfer)
                {
                    var line = operation.OperationLines.FirstOrDefault(value => value.SkuId == allocation.SkuId && value.EntryMode == "Packs");
                    var packSize = line?.PiecesPerPackSnapshot;
                    foreach (var batch in allocation.Allocations)
                    {
                        var unknown = packSize is not > 0;
                        var pieces = unknown ? 0 : batch.Quantity * packSize!.Value;
                        Add(merchant, allocation.SkuId, batch.ExpiryDate, true, pieces, unknown,
                            new MerchantHistorySource(operation.Id, operation.OperationNumber, operation.OperationType, timestamp, pieces, batch.LotNumber, null, [],
                                [new MerchantHistoryAllocation(null, null, batch.LotNumber, batch.ExpiryDate, pieces)]));
                    }
                }

                foreach (var line in operation.OperationLines)
                {
                    if (line.EntryMode == "Packs" && transfer.Any(value => value.SkuId == line.SkuId)) continue;
                    if (line.EntryMode == "Pieces")
                    {
                        if (line.PieceAllocations.Count == 0 || line.PieceAllocations.Sum(value => value.IssuedPieceQuantity) != line.Quantity)
                        {
                            Add(merchant, line.SkuId, line.ExpiryDate, true, 0, true,
                                new MerchantHistorySource(operation.Id, operation.OperationNumber, operation.OperationType, timestamp, 0, line.LotNumber, null, [], []));
                            continue;
                        }
                        foreach (var piece in line.PieceAllocations)
                        {
                            Add(merchant, line.SkuId, piece.ExpiryDate, true, piece.IssuedPieceQuantity, false,
                                new MerchantHistorySource(operation.Id, operation.OperationNumber, operation.OperationType, timestamp, piece.IssuedPieceQuantity, piece.LotNumber, null, [],
                                    [new MerchantHistoryAllocation(null, null, piece.LotNumber, piece.ExpiryDate, piece.IssuedPieceQuantity)]));
                        }
                    }
                    else
                    {
                        var unknown = line.PiecesPerPackSnapshot is not > 0;
                        var pieces = unknown ? 0 : line.Quantity * line.PiecesPerPackSnapshot!.Value;
                        Add(merchant, line.SkuId, line.ExpiryDate, true, pieces, unknown,
                            new MerchantHistorySource(operation.Id, operation.OperationNumber, operation.OperationType, timestamp, pieces, line.LotNumber, null, [],
                                [new MerchantHistoryAllocation(null, null, line.LotNumber, line.ExpiryDate, pieces)]));
                    }
                }
                continue;
            }

            foreach (var line in operation.OperationLines.Where(value => operation.OperationType == "Return" || value.Section == "ChangeOut"))
            {
                var unknown = line.EntryMode != "Pieces" && line.PiecesPerPackSnapshot is not > 0;
                var pieces = line.EntryMode == "Pieces" ? line.Quantity : unknown ? 0 : line.Quantity * line.PiecesPerPackSnapshot!.Value;
                var allocations = line.SourceAllocations
                    .Select(value => new MerchantHistoryAllocation(value.SourceOperationId, operationNumbers.GetValueOrDefault(value.SourceOperationId), value.LotNumber, value.ExpiryDate, value.EntryMode == "Pieces" ? value.Quantity :
                        line.PiecesPerPackSnapshot is > 0 ? value.Quantity * line.PiecesPerPackSnapshot.Value : 0))
                    .ToList();
                var sourceOperationIds = line.SourceAllocations.Select(value => value.SourceOperationId).Distinct().Take(2).ToArray();
                Add(merchant, line.SkuId, line.ExpiryDate, false, pieces, unknown,
                    new MerchantHistorySource(operation.Id, operation.OperationNumber, operation.OperationType, timestamp, pieces, line.LotNumber,
                        sourceOperationIds.Length == 1 ? sourceOperationIds[0] : null,
                        sourceOperationIds,
                        allocations));
            }
        }

        return balances.OrderBy(value => value.Key.MerchantId).ThenBy(value => value.Key.SkuId).ThenBy(value => value.Key.ExpiryDate)
            .Select(value => new MerchantHistoryProductRow(value.Key.MerchantId, value.Key.SkuId, value.Key.ExpiryDate,
                value.Value.Sold, value.Value.Returned, Math.Max(value.Value.Sold - value.Value.Returned, 0), value.Value.Unknown,
                sources[value.Key].OrderBy(source => source.OccurredAt).ThenBy(source => source.OperationNumber).ToArray()))
            .ToArray();
    }

    private static IReadOnlyList<TransferAllocationSnapshot> ReadAllocations(OperationLog operation)
    {
        foreach (var version in operation.OperationVersions.OrderByDescending(version => version.VersionNumber))
        {
            try
            {
                var snapshot = JsonSerializer.Deserialize<OperationSnapshot>(version.SnapshotData, JsonOptions);
                if (snapshot?.TransferAllocations is { Count: > 0 })
                {
                    return snapshot.TransferAllocations;
                }
            }
            catch (JsonException)
            {
                // Historical snapshots may use an older shape. Fall back to operation lines.
            }
        }

        return [];
    }

    private static int ToPhysicalPieces(int quantity, int? piecesPerPackSnapshot) =>
        piecesPerPackSnapshot is > 0 ? quantity * piecesPerPackSnapshot.Value : 0;

    private static void AddSold(Dictionary<MerchantBatchHistoryKey, QuantityState> values, MerchantBatchHistoryKey key, int quantity, int physicalQuantity, decimal value, DateTime saleAt, bool hasLegacyUnitUnknown)
    {
        if (!values.TryGetValue(key, out var state))
        {
            values[key] = new QuantityState(quantity, physicalQuantity, value, saleAt, hasLegacyUnitUnknown);
            return;
        }

        state.Quantity += quantity;
        state.PhysicalQuantity += physicalQuantity;
        state.Value += value;
        state.HasLegacyUnitUnknown |= hasLegacyUnitUnknown;
        if (saleAt > state.LatestSaleAt)
        {
            state.LatestSaleAt = saleAt;
        }
    }

    private static void AddReturned(Dictionary<MerchantBatchHistoryKey, ValueState> values, MerchantBatchHistoryKey key, int quantity, int physicalQuantity, decimal value, bool hasLegacyUnitUnknown)
    {
        if (!values.TryGetValue(key, out var current))
        {
            values[key] = new ValueState(quantity, physicalQuantity, value, hasLegacyUnitUnknown);
            return;
        }
        current.Quantity += quantity;
        current.PhysicalQuantity += physicalQuantity;
        current.Value += value;
        current.HasLegacyUnitUnknown |= hasLegacyUnitUnknown;
    }

    public static string? NormalizeLot(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();

    private sealed class QuantityState
    {
        public QuantityState(int quantity, int physicalQuantity, decimal value, DateTime latestSaleAt, bool hasLegacyUnitUnknown)
        {
            Quantity = quantity;
            PhysicalQuantity = physicalQuantity;
            Value = value;
            LatestSaleAt = latestSaleAt;
            HasLegacyUnitUnknown = hasLegacyUnitUnknown;
        }

        public int Quantity { get; set; }
        public int PhysicalQuantity { get; set; }
        public decimal Value { get; set; }
        public DateTime LatestSaleAt { get; set; }
        public bool HasLegacyUnitUnknown { get; set; }
    }

    private sealed class ValueState
    {
        public ValueState(int quantity, int physicalQuantity, decimal value, bool hasLegacyUnitUnknown) { Quantity = quantity; PhysicalQuantity = physicalQuantity; Value = value; HasLegacyUnitUnknown = hasLegacyUnitUnknown; }
        public int Quantity { get; set; }
        public int PhysicalQuantity { get; set; }
        public decimal Value { get; set; }
        public bool HasLegacyUnitUnknown { get; set; }
    }

    private sealed record OperationSnapshot(IReadOnlyList<TransferAllocationSnapshot>? TransferAllocations);
    private sealed record TransferAllocationSnapshot(Guid SkuId, IReadOnlyList<BatchAllocationSnapshot> Allocations);
    private sealed record BatchAllocationSnapshot(int Quantity, string? LotNumber, DateOnly? ExpiryDate);
}

public sealed record MerchantBatchHistoryKey(Guid MerchantId, Guid SkuId, string? LotNumber, DateOnly? ExpiryDate);

public sealed record MerchantBatchHistoryRow(
    MerchantBatchHistoryKey Key,
    int SoldQuantity,
    decimal SoldValue,
    int ReturnedQuantity,
    decimal ReturnedValue,
    DateTime? LatestSaleAt,
    int SoldPhysicalPieces,
    int ReturnedPhysicalPieces,
    bool HasLegacyUnitUnknown)
{
    public int RecordedBalanceQuantity => Math.Max(SoldQuantity - ReturnedQuantity, 0);
    public int RecordedBalancePhysicalPieces => Math.Max(SoldPhysicalPieces - ReturnedPhysicalPieces, 0);
    public decimal RecordedBalanceValue => Math.Max(SoldValue - ReturnedValue, 0m);
}

public sealed record MerchantHistoryProductRow(
    Guid MerchantId,
    Guid SkuId,
    DateOnly? ExpiryDate,
    int SoldPhysicalPieces,
    int ReturnedPhysicalPieces,
    int RemainingPhysicalPieces,
    bool HasLegacyUnitUnknown,
    IReadOnlyList<MerchantHistorySource> Sources);

public sealed record MerchantHistorySource(
    Guid OperationId,
    string OperationNumber,
    string OperationType,
    DateTime OccurredAt,
    int PhysicalPieces,
    string? LotNumber,
    Guid? SourceOperationId,
    IReadOnlyList<Guid> SourceOperationIds,
    IReadOnlyList<MerchantHistoryAllocation> Allocations,
    bool HasLegacyUnitUnknown = false);

public sealed record MerchantHistoryAllocation(Guid? SourceOperationId, string? SourceOperationNumber, string? LotNumber, DateOnly? ExpiryDate, int PhysicalPieces);
