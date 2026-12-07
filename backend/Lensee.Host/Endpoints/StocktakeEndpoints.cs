using Lensee.Host.Infrastructure;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.Inventory.Data;
using Lensee.Modules.Inventory.Services;
using Lensee.Modules.Operations.Data;
using Lensee.SharedKernel.Abstractions;
using Lensee.SharedKernel.Primitives;
using Lensee.SharedKernel.Security;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Host.Endpoints;

public static class StocktakeEndpoints
{
    private const string Draft = "Draft";
    private const string Confirmed = "Confirmed";

    public static RouteGroupBuilder MapStocktakeEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/v1/stocktakes").WithTags("Stocktake");

        group.MapGet("/", ListStocktakesAsync).RequireAuthorization("inventory.read");
        group.MapGet("/{id:guid}", GetStocktakeAsync).RequireAuthorization("inventory.read");
        group.MapPost("/", CreateStocktakeAsync).RequireAuthorization("inventory.write");
        group.MapPut("/{id:guid}/lines", UpsertStocktakeLinesAsync).RequireAuthorization("inventory.write");
        group.MapPost("/{id:guid}/confirm", ConfirmStocktakeAsync).RequireAuthorization("inventory.write");

        return group;
    }

    private static async Task<IResult> ListStocktakesAsync(
        int? page,
        int? pageSize,
        OperationsDbContext operationsDbContext,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (!TryResolveReadLocationScope(currentUser, out var locationId))
        {
            return Results.Forbid();
        }

        var request = new PageRequest(page ?? 1, pageSize ?? 25);
        var query = operationsDbContext.StocktakeSessions.Where(session => session.Purpose == "CycleCount");
        if (locationId.HasValue)
        {
            query = query.Where(session => session.LocationId == locationId.Value);
        }
        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(session => session.CreatedAt)
            .Skip(request.Skip)
            .Take(request.PageSize)
            .Select(session => new StocktakeListResponse(
                session.Id,
                session.LocationId,
                session.Status,
                session.ProductsCounted ?? 0,
                session.TotalDiscrepancyUnits ?? 0,
                session.CreatedAt,
                session.ConfirmedAt))
            .ToListAsync(cancellationToken);

        return Results.Ok(new PagedResult<StocktakeListResponse>(rows, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> GetStocktakeAsync(
        Guid id,
        OperationsDbContext operationsDbContext,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (!TryResolveReadLocationScope(currentUser, out var locationId))
        {
            return Results.Forbid();
        }

        var query = operationsDbContext.StocktakeSessions
            .Include(value => value.StocktakeAdjustmentLines)
            .Where(value => value.Id == id && value.Purpose == "CycleCount");
        if (locationId.HasValue)
        {
            query = query.Where(value => value.LocationId == locationId.Value);
        }

        var session = await query.FirstOrDefaultAsync(cancellationToken);
        return session is null ? Results.NotFound() : Results.Ok(ToDetailResponse(session));
    }

    private static async Task<IResult> CreateStocktakeAsync(
        CreateStocktakeRequest request,
        OperationsDbContext operationsDbContext,
        InventoryDbContext inventoryDbContext,
        ICurrentUser currentUser,
        IClock clock,
        CancellationToken cancellationToken)
    {
        if (request.LocationId == Guid.Empty)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.LocationId)] = ["Location is required."] });
        }

        var locationExists = await inventoryDbContext.Locations.AnyAsync(location => location.Id == request.LocationId && location.IsActive, cancellationToken);
        if (!locationExists)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.LocationId)] = ["Active location was not found."] });
        }

        var now = clock.EgyptNow;
        var session = new StocktakeSession
        {
            Id = Guid.NewGuid(),
            LocationId = request.LocationId,
            SessionDate = request.SessionDate ?? now,
            PerformedBy = currentUser.UserId ?? Guid.Empty,
            Notes = request.Notes,
            Status = Draft,
            ProductsCounted = 0,
            TotalDiscrepancyUnits = 0,
            CreatedAt = now
        };

        operationsDbContext.StocktakeSessions.Add(session);
        await operationsDbContext.SaveChangesAsync(cancellationToken);
        return Results.Created($"/api/v1/stocktakes/{session.Id}", ToDetailResponse(session));
    }

    private static async Task<IResult> UpsertStocktakeLinesAsync(
        Guid id,
        UpsertStocktakeLinesRequest request,
        OperationsDbContext operationsDbContext,
        CatalogDbContext catalogDbContext,
        InventoryDbContext inventoryDbContext,
        StocktakeBalanceLockService balanceLockService,
        CancellationToken cancellationToken)
    {
        var session = await operationsDbContext.StocktakeSessions
            .Include(value => value.StocktakeAdjustmentLines)
            .FirstOrDefaultAsync(value => value.Id == id && value.Purpose == "CycleCount", cancellationToken);
        if (session is null)
        {
            return Results.NotFound();
        }
        if (session.Status != Draft)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["Only draft stocktakes can be edited."] });
        }
        if (request.Lines.Count == 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Lines)] = ["At least one counted SKU is required."] });
        }

        var duplicateSku = request.Lines
            .GroupBy(line => new { line.SkuId, line.ExpiryDate })
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicateSku is not null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Lines)] = ["Each SKU + expiry can appear once per stocktake session."] });
        }

        if (request.Lines.Any(line => line.SkuId == Guid.Empty))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Lines)] = ["Every stocktake line requires a SKU."] });
        }
        if (request.Lines.Any(line => line.ExpiryDate is null))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Lines)] = ["Every stocktake line requires an expiry date."] });
        }
        if (request.Lines.Any(line => line.PhysicalCount < 0 || line.PhysicalPackCount < 0 || line.PhysicalPieceCount < 0))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(StocktakeCountLineRequest.PhysicalCount)] = ["Physical count cannot be negative."] });
        }

        var skuIds = request.Lines.Select(line => line.SkuId).Distinct().ToArray();
        var activeSkus = await catalogDbContext.Skus
            .Where(sku => skuIds.Contains(sku.Id))
            .Where(sku => sku.IsActive)
            .Where(sku => sku.DeletedAt == null)
            .Where(sku => sku.Product.IsActive)
            .Where(sku => sku.Product.DeletedAt == null)
            .Select(sku => new { sku.Id, PiecesPerPack = sku.Product.PiecesPerPack })
            .ToListAsync(cancellationToken);

        var activeSkuIds = activeSkus.Select(sku => sku.Id).ToList();
        var piecesPerPackBySku = activeSkus.ToDictionary(sku => sku.Id, sku => sku.PiecesPerPack);

        var missingSkuIds = skuIds.Except(activeSkuIds).ToArray();
        if (missingSkuIds.Length > 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Lines)] = ["Every stocktake line SKU must exist and be active."] });
        }

        var acceptedLines = new List<StocktakeAdjustmentLine>();
        try
        {
            await SharedDbTransaction.ExecuteAsync(inventoryDbContext, async () =>
            {
                await LockStocktakeSessionAsync(operationsDbContext, session.Id, cancellationToken);
                await operationsDbContext.Entry(session).ReloadAsync(cancellationToken);
                if (session.Status != Draft)
                {
                    throw new StocktakeConflictException("The stocktake was confirmed while it was being edited.");
                }

                var baselineVersions = await balanceLockService.LockAndEnsureVersionsAsync(session.LocationId, skuIds, cancellationToken);
                var batches = await inventoryDbContext.InventoryBatches
                    .Where(batch => batch.LocationId == session.LocationId && skuIds.Contains(batch.SkuId))
                    .ToListAsync(cancellationToken);

                await ReplaceStocktakeLinesAsync(operationsDbContext, session, cancellationToken);
                acceptedLines.Clear();
                foreach (var line in request.Lines)
                {
                    var systemQty = batches
                        .Where(batch => batch.SkuId == line.SkuId && batch.ExpiryDate == line.ExpiryDate)
                        .Sum(batch => batch.Quantity);
                    var systemPieces = await inventoryDbContext.OpenedPieceLots
                        .Where(piece => piece.LocationId == session.LocationId && piece.SkuId == line.SkuId && piece.BatchExpiryDate == line.ExpiryDate)
                        .SumAsync(piece => (int?)piece.LoosePieceQuantity, cancellationToken) ?? 0;
                    var physicalPacks = line.PhysicalPackCount ?? line.PhysicalCount;
                    var physicalPieces = line.PhysicalPieceCount ?? 0;
                    var piecesPerPack = piecesPerPackBySku[line.SkuId];
                    var deltaPacks = physicalPacks - systemQty;
                    var deltaPieces = physicalPieces - systemPieces;
                    acceptedLines.Add(new StocktakeAdjustmentLine
                    {
                        Id = Guid.NewGuid(),
                        SessionId = session.Id,
                        SkuId = line.SkuId,
                        LotNumber = null,
                        ExpiryDate = line.ExpiryDate,
                        SystemQtyBefore = systemQty,
                        BaselineStockRowVersion = baselineVersions[line.SkuId],
                        PhysicalCount = line.PhysicalCount,
                        SystemPackCount = systemQty,
                        SystemPieceCount = systemPieces,
                        PhysicalPackCount = physicalPacks,
                        PhysicalPieceCount = physicalPieces,
                        DeltaPackCount = deltaPacks,
                        DeltaPieceCount = deltaPieces,
                        PiecesPerPackSnapshot = piecesPerPack,
                        DeltaPhysicalPieces = piecesPerPack is > 0 ? checked(deltaPacks * piecesPerPack.Value + deltaPieces) : null,
                        // Deprecated compatibility alias. It is not a canonical mixed-unit total.
                        Delta = deltaPacks + deltaPieces,
                        LineNote = line.LineNote
                    });
                }

                foreach (var adjustment in acceptedLines)
                {
                    session.StocktakeAdjustmentLines.Add(adjustment);
                    operationsDbContext.StocktakeAdjustmentLines.Add(adjustment);
                }

                session.ProductsCounted = acceptedLines.Count;
                session.TotalDiscrepancyUnits = acceptedLines.Sum(line => Math.Abs(line.DeltaPhysicalPieces ?? line.Delta));
                await operationsDbContext.SaveChangesAsync(cancellationToken);
            }, cancellationToken, operationsDbContext);
        }
        catch (StocktakeConflictException conflict)
        {
            return Results.Conflict(new { code = "transition-conflict", detail = conflict.Message });
        }
        return Results.Ok(ToDetailResponse(session));
    }

    private static async Task ReplaceStocktakeLinesAsync(
        OperationsDbContext operationsDbContext,
        StocktakeSession session,
        CancellationToken cancellationToken)
    {
        var trackedLines = session.StocktakeAdjustmentLines.ToList();

        if (operationsDbContext.Database.IsRelational())
        {
            await operationsDbContext.StocktakeAdjustmentLines
                .Where(line => line.SessionId == session.Id)
                .ExecuteDeleteAsync(cancellationToken);

            foreach (var entry in operationsDbContext.ChangeTracker.Entries<StocktakeAdjustmentLine>()
                .Where(entry => entry.Entity.SessionId == session.Id)
                .ToList())
            {
                entry.State = EntityState.Detached;
            }
        }
        else
        {
            var existingLines = await operationsDbContext.StocktakeAdjustmentLines
                .Where(line => line.SessionId == session.Id)
                .ToListAsync(cancellationToken);
            operationsDbContext.StocktakeAdjustmentLines.RemoveRange(existingLines);
            await operationsDbContext.SaveChangesAsync(cancellationToken);

            foreach (var line in trackedLines.Concat(existingLines).DistinctBy(line => line.Id))
            {
                operationsDbContext.Entry(line).State = EntityState.Detached;
            }
        }

        session.StocktakeAdjustmentLines = new List<StocktakeAdjustmentLine>();
    }

    private static async Task<IResult> ConfirmStocktakeAsync(
        Guid id,
        OperationsDbContext operationsDbContext,
        InventoryDbContext inventoryDbContext,
        StockLedgerService ledgerService,
        StocktakeBalanceLockService balanceLockService,
        ICurrentUser currentUser,
        IClock clock,
        CancellationToken cancellationToken)
    {
        var session = await operationsDbContext.StocktakeSessions
            .Include(value => value.StocktakeAdjustmentLines)
            .FirstOrDefaultAsync(value => value.Id == id && value.Purpose == "CycleCount", cancellationToken);
        if (session is null)
        {
            return Results.NotFound();
        }
        if (session.Status != Draft)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["Only draft stocktakes can be confirmed."] });
        }
        if (session.StocktakeAdjustmentLines.Count == 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["lines"] = ["Add counted lines before confirming stocktake."] });
        }

        try
        {
            await ExecuteStocktakeTransactionAsync(
                inventoryDbContext,
                operationsDbContext,
                async () =>
                {
                    await LockStocktakeSessionAsync(operationsDbContext, id, cancellationToken);
                    operationsDbContext.Entry(session).State = EntityState.Detached;
                    session = await operationsDbContext.StocktakeSessions
                        .Include(value => value.StocktakeAdjustmentLines)
                        .SingleAsync(value => value.Id == id && value.Purpose == "CycleCount", cancellationToken);
                    if (session.Status != Draft)
                    {
                        throw new StocktakeConflictException("The stocktake was already confirmed.");
                    }

                    var skuIds = session.StocktakeAdjustmentLines.Select(line => line.SkuId).Distinct().ToArray();
                    var currentVersions = await balanceLockService.LockAndEnsureVersionsAsync(session.LocationId, skuIds, cancellationToken);
                    if (session.StocktakeAdjustmentLines.Any(line => line.BaselineStockRowVersion != currentVersions[line.SkuId]))
                    {
                        throw new StocktakeConflictException("Stock changed after this count was captured. Refresh and recount before confirming.");
                    }

                    var userId = currentUser.UserId ?? Guid.Empty;
                    foreach (var line in session.StocktakeAdjustmentLines.Where(line => line.DeltaPackCount != 0 || line.DeltaPieceCount != 0))
                    {
                        if (line.DeltaPackCount > 0)
                        {
                            await ledgerService.AdjustStocktakeBatchAsync(session.LocationId, line.SkuId, null, line.ExpiryDate, line.DeltaPackCount, userId, session.Id, cancellationToken);
                        }
                        else if (line.DeltaPackCount < 0)
                        {
                            var remaining = -line.DeltaPackCount;
                            var batches = await inventoryDbContext.InventoryBatches
                                .Where(batch => batch.LocationId == session.LocationId && batch.SkuId == line.SkuId && batch.ExpiryDate == line.ExpiryDate && batch.Quantity > 0)
                                .OrderBy(batch => batch.CreatedAt).ThenBy(batch => batch.Id).ToListAsync(cancellationToken);
                            foreach (var batch in batches)
                            {
                                var take = Math.Min(remaining, batch.Quantity);
                                if (take > 0)
                                    await ledgerService.AdjustStocktakeBatchAsync(session.LocationId, line.SkuId, batch.LotNumber, line.ExpiryDate, -take, userId, session.Id, cancellationToken);
                                remaining -= take;
                                if (remaining == 0) break;
                            }
                            if (remaining > 0) throw new InvalidOperationException("Expiry-date stock is insufficient for the stocktake adjustment.");
                        }
                        if (line.DeltaPieceCount > 0)
                        {
                            var batchLot = await inventoryDbContext.InventoryBatches
                                .Where(batch => batch.LocationId == session.LocationId && batch.SkuId == line.SkuId && batch.ExpiryDate == line.ExpiryDate)
                                .OrderBy(batch => batch.CreatedAt).ThenBy(batch => batch.Id)
                                .Select(batch => batch.LotNumber).FirstOrDefaultAsync(cancellationToken);
                            await ledgerService.AdjustStocktakePiecesAsync(session.LocationId, line.SkuId, batchLot, line.ExpiryDate, line.DeltaPieceCount, userId, session.Id, cancellationToken);
                        }
                        else if (line.DeltaPieceCount < 0)
                        {
                            var remaining = -line.DeltaPieceCount;
                            var pieceLots = await inventoryDbContext.OpenedPieceLots
                                .Where(piece => piece.LocationId == session.LocationId && piece.SkuId == line.SkuId && piece.BatchExpiryDate == line.ExpiryDate && piece.LoosePieceQuantity > 0)
                                .GroupBy(piece => piece.LotNumber)
                                .Select(group => new { LotNumber = group.Key, Quantity = group.Sum(piece => piece.LoosePieceQuantity) })
                                .OrderBy(group => group.LotNumber).ToListAsync(cancellationToken);
                            foreach (var pieceLot in pieceLots)
                            {
                                var take = Math.Min(remaining, pieceLot.Quantity);
                                if (take > 0)
                                    await ledgerService.AdjustStocktakePiecesAsync(session.LocationId, line.SkuId, pieceLot.LotNumber, line.ExpiryDate, -take, userId, session.Id, cancellationToken);
                                remaining -= take;
                                if (remaining == 0) break;
                            }
                            if (remaining > 0) throw new InvalidOperationException("Expiry-date loose-piece stock is insufficient for the stocktake adjustment.");
                        }
                    }

                    session.Status = Confirmed;
                    session.ConfirmedBy = userId;
                    session.ConfirmedAt = clock.EgyptNow;
                    session.ProductsCounted = session.StocktakeAdjustmentLines.Count;
                    session.TotalDiscrepancyUnits = session.StocktakeAdjustmentLines.Sum(line => Math.Abs(line.DeltaPhysicalPieces ?? line.Delta));
                    await operationsDbContext.SaveChangesAsync(cancellationToken);
                },
                cancellationToken);
        }
        catch (StocktakeConflictException conflict)
        {
            return Results.Conflict(new { code = "stale-stocktake-baseline", detail = conflict.Message });
        }
        catch (DbUpdateConcurrencyException)
        {
            return Results.Conflict(new { code = "stocktake-confirmation-concurrency-conflict", detail = "The stocktake or inventory changed during confirmation. Refresh and try again." });
        }
        catch (DbUpdateException)
        {
            return Results.Conflict(new { code = "stocktake-confirmation-save-conflict", detail = "The stocktake confirmation could not be saved." });
        }

        return Results.Ok(ToDetailResponse(session));
    }

    private static async Task ExecuteStocktakeTransactionAsync(
        InventoryDbContext inventoryDbContext,
        OperationsDbContext operationsDbContext,
        Func<Task> action,
        CancellationToken cancellationToken)
    {
        await SharedDbTransaction.ExecuteAsync(inventoryDbContext, action, cancellationToken, operationsDbContext);
    }

    private static async Task LockStocktakeSessionAsync(
        OperationsDbContext operationsDbContext,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        if (!operationsDbContext.Database.IsRelational())
        {
            return;
        }

        await operationsDbContext.Database.ExecuteSqlInterpolatedAsync(
            $"select 1 from operations.stocktake_sessions where id = {sessionId} for update",
            cancellationToken);
    }

    private static StocktakeDetailResponse ToDetailResponse(StocktakeSession session) =>
        new(
            session.Id,
            session.LocationId,
            session.SessionDate,
            session.Status,
            session.PerformedBy,
            session.ConfirmedBy,
            session.ProductsCounted ?? 0,
            session.TotalDiscrepancyUnits ?? 0,
            session.Notes,
            session.CreatedAt,
            session.ConfirmedAt,
            session.StocktakeAdjustmentLines
                .OrderBy(line => line.SkuId)
            .Select(line => new StocktakeLineResponse(line.Id, line.SkuId, line.LotNumber, line.ExpiryDate, line.SystemQtyBefore, line.PhysicalCount, line.Delta, line.BaselineStockRowVersion, line.LineNote, line.SystemPackCount, line.SystemPieceCount, line.PhysicalPackCount, line.PhysicalPieceCount, line.DeltaPackCount, line.DeltaPieceCount, line.PiecesPerPackSnapshot, line.DeltaPhysicalPieces))
                .ToList());

    private static string? NormalizeBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static bool TryResolveReadLocationScope(ICurrentUser currentUser, out Guid? locationId)
    {
        locationId = null;
        if (!string.Equals(LenseeRoles.Normalize(currentUser.Role), LenseeRoles.WarehouseClerk, StringComparison.Ordinal))
        {
            return true;
        }

        if (!currentUser.LocationId.HasValue)
        {
            return false;
        }

        locationId = currentUser.LocationId.Value;
        return true;
    }
}

public sealed record CreateStocktakeRequest(Guid LocationId, DateTime? SessionDate, string? Notes);

public sealed record UpsertStocktakeLinesRequest(IReadOnlyList<StocktakeCountLineRequest> Lines);

public sealed record StocktakeCountLineRequest(Guid SkuId, string? LotNumber, DateOnly? ExpiryDate, int PhysicalCount, string? LineNote, int? PhysicalPackCount = null, int? PhysicalPieceCount = null);

public sealed record StocktakeListResponse(Guid Id, Guid LocationId, string Status, int ProductsCounted, int TotalDiscrepancyUnits, DateTime CreatedAt, DateTime? ConfirmedAt)
{
    public string ReferenceNumber => DocumentRecordCodes.Create("STK", Id);
}

public sealed record StocktakeDetailResponse(Guid Id, Guid LocationId, DateTime SessionDate, string Status, Guid PerformedBy, Guid? ConfirmedBy, int ProductsCounted, int TotalDiscrepancyUnits, string? Notes, DateTime CreatedAt, DateTime? ConfirmedAt, IReadOnlyList<StocktakeLineResponse> Lines)
{
    public string ReferenceNumber => DocumentRecordCodes.Create("STK", Id);
}

public sealed record StocktakeLineResponse(Guid Id, Guid SkuId, string? LotNumber, DateOnly? ExpiryDate, int SystemQtyBefore, int PhysicalCount, int Delta, int BaselineStockRowVersion, string? LineNote, int SystemPackCount, int SystemPieceCount, int PhysicalPackCount, int PhysicalPieceCount, int DeltaPackCount, int DeltaPieceCount, int? PiecesPerPackSnapshot = null, int? DeltaPhysicalPieces = null);

internal sealed class StocktakeConflictException(string message) : Exception(message);
