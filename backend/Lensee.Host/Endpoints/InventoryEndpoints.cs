using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lensee.Host.Infrastructure;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.Identity.Data;
using Lensee.Modules.Inventory.Data;
using Lensee.Modules.Inventory.Services;
using Lensee.Modules.Operations.Data;
using Lensee.SharedKernel.Abstractions;
using Lensee.SharedKernel.Primitives;
using Lensee.SharedKernel.Security;
using Lensee.SharedKernel.Text;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Lensee.Host.Endpoints;

public static class InventoryEndpoints
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static RouteGroupBuilder MapInventoryEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/v1/inventory").WithTags("Inventory");

        group.MapGet("/locations", ListLocationsAsync).RequireAuthorization("inventory.read");
        group.MapPost("/locations", CreateLocationAsync).RequireAuthorization("primary-admin");
        group.MapGet("/stock-balances", ListStockBalancesAsync).RequireAuthorization("inventory.read");
        group.MapGet("/filter-products", ListFilterProductsAsync).RequireAuthorization("inventory.read");
        group.MapGet("/stock-colors", ListStockColorsAsync).RequireAuthorization("inventory.read");
        group.MapGet("/product-totals", ListProductTotalsAsync).RequireAuthorization("inventory.read");
        group.MapGet("/stock-balances/{locationId:guid}/{skuId:guid}", GetStockBalanceAsync).RequireAuthorization("inventory.read");
        group.MapGet("/stock-balances/{id:guid}", GetStockBalanceByIdAsync).RequireAuthorization("inventory.read");
        group.MapGet("/stock-options", ListStockOptionsAsync).RequireAuthorization("inventory.read");
        group.MapGet("/available-sku-ids", ListAvailableSkuIdsAsync).RequireAuthorization("inventory.read");
        group.MapPut("/stock-balances/{locationId:guid}/{skuId:guid}/target", SetTargetQuantityAsync).RequireAuthorization("inventory.write");
        group.MapGet("/batches", ListBatchesAsync).RequireAuthorization("inventory.read");
        group.MapGet("/batch-expiry-groups", ListBatchExpiryGroupsAsync).RequireAuthorization("inventory.read");
        group.MapGet("/piece-lots", ListPieceLotsAsync).RequireAuthorization("inventory.read");
        group.MapGet("/batches/{id:guid}", GetBatchByIdAsync).RequireAuthorization("inventory.read");
        group.MapPost("/batches/{id:guid}/quarantine/release", ReleaseQuarantinedBatchAsync).RequireAuthorization("inventory.write");
        group.MapPost("/batches/{id:guid}/quarantine/write-off", WriteOffQuarantinedBatchAsync).RequireAuthorization("inventory.write");
        group.MapGet("/transfer-blocked-batches", ListTransferBlockedBatchesAsync).RequireAuthorization("inventory.read");
        group.MapGet("/transactions", ListTransactionsAsync).RequireAuthorization("inventory.read");
        group.MapPost("/receipts", CreateReceiptAsync).RequireAuthorization("inventory.write");

        return group;
    }

    private static async Task<IResult> ListLocationsAsync(
        InventoryDbContext dbContext,
        ICurrentUser currentUser,
        IOptions<ShopifyOptions> shopifyOptions,
        CancellationToken cancellationToken)
    {
        var query = dbContext.Locations.AsQueryable();
        if (IsWarehouseClerk(currentUser))
        {
            if (currentUser.LocationId is not { } clerkLocationId)
            {
                return Results.Forbid();
            }

            if (shopifyOptions.Value.Enabled && shopifyOptions.Value.OnlineLocationId == clerkLocationId)
            {
                var configuredLocationType = await dbContext.Locations.AsNoTracking()
                    .Where(location => location.Id == clerkLocationId)
                    .Select(location => location.LocationType)
                    .SingleOrDefaultAsync(cancellationToken);
                if (configuredLocationType == "SubWarehouse")
                {
                    // A designated physical Online subwarehouse is both the
                    // Shopify intake work queue and the only Shopify stock source.
                    query = query.Where(location => location.Id == clerkLocationId && location.IsActive);
                }
                else
                {
                    // Legacy logical Online locations choose an active physical
                    // SubWarehouse when allocating a Shopify draft.
                    query = query.Where(location => location.IsActive && location.LocationType == "SubWarehouse");
                }
            }
            else
            {
                query = query.Where(location => location.Id == clerkLocationId);
            }
        }

        var locations = await query
            .OrderBy(location => location.Name)
            .Select(location => new LocationResponse(location.Id, location.Name, location.LocationType, location.IsActive))
            .ToListAsync(cancellationToken);

        return Results.Ok(locations);
    }

    private static async Task<IResult> CreateLocationAsync(
        CreateLocationRequest request,
        InventoryDbContext inventoryDbContext,
        IdentityDbContext identityDbContext,
        ICurrentUser currentUser,
        IAuditLogWriter auditLogWriter,
        CancellationToken cancellationToken)
    {
        var actorIsPrimaryAdmin = currentUser.UserId is { } actorId
            && await identityDbContext.Users.AsNoTracking().AnyAsync(
                user => user.Id == actorId
                    && user.IsActive
                    && user.IsPrimaryAdmin
                    && user.Role == LenseeRoles.Admin,
                cancellationToken);
        if (!actorIsPrimaryAdmin)
        {
            return Results.Problem(
                title: "Primary Administrator authority is required.",
                detail: "Only the active primary Administrator can create warehouse locations.",
                statusCode: StatusCodes.Status403Forbidden);
        }

        var name = InputText.NormalizeSingleLine(request.Name);
        var locationType = NormalizeLocationType(request.LocationType);
        var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
        if (name.Length == 0)
        {
            errors[nameof(request.Name)] = ["Warehouse name is required."];
        }
        if (locationType is not ("MainWarehouse" or "SubWarehouse"))
        {
            errors[nameof(request.LocationType)] = ["Location type must be MainWarehouse or SubWarehouse."];
        }
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }
        var validLocationType = locationType!;

        if (await inventoryDbContext.Locations.AnyAsync(location => location.Name.ToUpper() == name.ToUpper(), cancellationToken))
        {
            return Results.Conflict(new ProblemDetails
            {
                Title = "Warehouse name already exists.",
                Detail = "Choose a different warehouse name.",
                Status = StatusCodes.Status409Conflict
            });
        }

        if (validLocationType == "MainWarehouse"
            && await inventoryDbContext.Locations.AnyAsync(location => location.IsActive && location.LocationType == "MainWarehouse", cancellationToken))
        {
            return Results.Conflict(new ProblemDetails
            {
                Title = "Main warehouse already exists.",
                Detail = "Only one active MainWarehouse location is allowed.",
                Status = StatusCodes.Status409Conflict
            });
        }

        var location = new Location
        {
            Id = Guid.NewGuid(),
            Name = name,
            LocationType = validLocationType,
            IsActive = true
        };
        inventoryDbContext.Locations.Add(location);
        await inventoryDbContext.SaveChangesAsync(cancellationToken);
        await auditLogWriter.WriteAsync(
            "Location",
            location.Id,
            "Create",
            new { location.Name, location.LocationType, location.IsActive },
            cancellationToken: cancellationToken);

        return Results.Created("/api/v1/inventory/locations", new LocationResponse(location.Id, location.Name, location.LocationType, location.IsActive));
    }

    private static async Task<IResult> ListFilterProductsAsync(
        CatalogDbContext catalogDbContext, CancellationToken cancellationToken)
    {
        var products = await catalogDbContext.Products.AsNoTracking()
            .Where(product => product.DeletedAt == null)
            .OrderBy(product => product.Name).ThenBy(product => product.Id)
            .Select(product => new { product.Id, product.Name })
            .ToListAsync(cancellationToken);
        return Results.Ok(products);
    }

    private static Task<Guid[]> LoadProductSkuIdsAsync(
        CatalogDbContext catalogDbContext, Guid productId, CancellationToken cancellationToken) =>
        catalogDbContext.Skus.AsNoTracking()
            .Where(sku => sku.ProductId == productId)
            .Select(sku => sku.Id)
            .ToArrayAsync(cancellationToken);

    private static async Task<IResult> ListStockBalancesAsync(
        Guid? locationId,
        Guid? productId,
        Guid? skuId,
        string? colorName,
        bool? includeZeroStock,
        int? page,
        int? pageSize,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (!TryResolveLocationScope(currentUser, locationId, out var scopedLocationId, out var forbidden))
        {
            return forbidden;
        }

        var request = new PageRequest(page ?? 1, pageSize ?? 25);
        var query = inventoryDbContext.StockBalances
            .AsNoTracking()
            .Include(balance => balance.Location)
            .AsQueryable();
        if (scopedLocationId.HasValue)
        {
            query = query.Where(balance => balance.LocationId == scopedLocationId.Value);
        }
        if (skuId.HasValue)
        {
            query = query.Where(balance => balance.SkuId == skuId.Value);
        }
        var productSkuIds = productId is { } balanceProductId
            ? await LoadProductSkuIdsAsync(catalogDbContext, balanceProductId, cancellationToken)
            : null;
        if (productSkuIds is not null) query = query.Where(balance => productSkuIds.Contains(balance.SkuId));

        var transparentColour = string.Equals(colorName, "__transparent__", StringComparison.Ordinal);
        if (!string.IsNullOrWhiteSpace(colorName))
        {
            // Do not capture CatalogDbContext inside an InventoryDbContext query: neither
            // the in-memory provider nor PostgreSQL can translate that cross-context join.
            var matchingSkuIds = await (transparentColour
                    ? catalogDbContext.Skus.AsNoTracking().Where(sku => sku.ColorName == null || sku.ColorName == "")
                    : catalogDbContext.Skus.AsNoTracking().Where(sku => sku.ColorName == colorName))
                .Select(sku => sku.Id)
                .ToListAsync(cancellationToken);
            query = query.Where(balance => matchingSkuIds.Contains(balance.SkuId));
        }

        if (includeZeroStock != true)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var pieceQuery = inventoryDbContext.OpenedPieceLots.AsNoTracking()
                .Where(lot => lot.LoosePieceQuantity > 0 && (lot.PieceExpiryDate == null || lot.PieceExpiryDate >= today));
            if (scopedLocationId.HasValue) pieceQuery = pieceQuery.Where(lot => lot.LocationId == scopedLocationId.Value);
            if (productSkuIds is not null) pieceQuery = pieceQuery.Where(lot => productSkuIds.Contains(lot.SkuId));
            if (skuId.HasValue) pieceQuery = pieceQuery.Where(lot => lot.SkuId == skuId.Value);
            if (!string.IsNullOrWhiteSpace(colorName))
            {
                var matchingIds = await (transparentColour
                    ? catalogDbContext.Skus.AsNoTracking().Where(sku => sku.ColorName == null || sku.ColorName == "")
                    : catalogDbContext.Skus.AsNoTracking().Where(sku => sku.ColorName == colorName))
                    .Select(sku => sku.Id).ToListAsync(cancellationToken);
                pieceQuery = pieceQuery.Where(lot => matchingIds.Contains(lot.SkuId));
            }
            var keys = query.Select(balance => new { balance.LocationId, balance.SkuId, LocationName = balance.Location.Name })
                .Concat(pieceQuery.Select(lot => new { lot.LocationId, lot.SkuId, LocationName = lot.Location.Name })).Distinct();
            var orderedKeys = await keys.OrderBy(key => key.LocationName).ThenBy(key => key.LocationId)
                .ThenBy(key => key.SkuId).ToListAsync(cancellationToken);
            var allSkuLookup = await LoadSkuLookupAsync(catalogDbContext, orderedKeys.Select(key => key.SkuId), cancellationToken);
            var pageKeys = orderedKeys
                .OrderBy(key => key.LocationName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(key => allSkuLookup.GetValueOrDefault(key.SkuId)?.ProductName ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(key => allSkuLookup.GetValueOrDefault(key.SkuId)?.ColorName ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(key => SignedPower(allSkuLookup.GetValueOrDefault(key.SkuId)?.PowerSign, allSkuLookup.GetValueOrDefault(key.SkuId)?.PowerValue).HasValue ? 0 : 1)
                .ThenBy(key => SignedPower(allSkuLookup.GetValueOrDefault(key.SkuId)?.PowerSign, allSkuLookup.GetValueOrDefault(key.SkuId)?.PowerValue))
                .ThenBy(key => allSkuLookup.GetValueOrDefault(key.SkuId)?.SkuCode ?? "", StringComparer.OrdinalIgnoreCase)
                .Skip(request.Skip).Take(request.PageSize).ToList();
            var total = orderedKeys.Count;
            var stockLocationIds = pageKeys.Select(key => key.LocationId).Distinct().ToArray();
            var stockSkuIds = pageKeys.Select(key => key.SkuId).Distinct().ToArray();
            var stockBalances = await inventoryDbContext.StockBalances.AsNoTracking().Include(balance => balance.Location)
                .Where(balance => stockLocationIds.Contains(balance.LocationId) && stockSkuIds.Contains(balance.SkuId))
                .ToListAsync(cancellationToken);
            var stockByKey = stockBalances.ToDictionary(balance => (balance.LocationId, balance.SkuId));
            var locationsById = await inventoryDbContext.Locations.AsNoTracking()
                .Where(location => stockLocationIds.Contains(location.Id)).ToDictionaryAsync(location => location.Id, cancellationToken);
            var pageSkuLookup = await LoadSkuLookupAsync(catalogDbContext, stockSkuIds, cancellationToken);
            var pieceCounts = await LoadLoosePieceCountsAsync(inventoryDbContext, pageKeys.Select(key => (key.LocationId, key.SkuId)), cancellationToken);
            var pageResponse = pageKeys.Select(key =>
            {
                var pieces = pieceCounts.GetValueOrDefault((key.LocationId, key.SkuId));
                return stockByKey.TryGetValue((key.LocationId, key.SkuId), out var balance)
                    ? ToResponse(balance, pageSkuLookup, pieces.Available, pieces.Held)
                    : ToZeroStockResponse(locationsById[key.LocationId], pageSkuLookup[key.SkuId], pieces.Available, pieces.Held);
            }).ToList();

            return Results.Ok(new PagedResult<StockBalanceResponse>(pageResponse, request.Page, request.PageSize, total));
        }

        var locationsQuery = inventoryDbContext.Locations.AsNoTracking().Where(location => location.IsActive);
        if (scopedLocationId.HasValue)
        {
            locationsQuery = locationsQuery.Where(location => location.Id == scopedLocationId.Value);
        }
        var locations = await locationsQuery.OrderBy(location => location.Name).ThenBy(location => location.Id).ToListAsync(cancellationToken);
        var skuQuery = catalogDbContext.Skus.AsNoTracking()
            .Where(sku => sku.IsActive && sku.DeletedAt == null && sku.Product.IsActive && sku.Product.DeletedAt == null);
        if (skuId.HasValue)
        {
            skuQuery = skuQuery.Where(sku => sku.Id == skuId.Value);
        }
        if (productId.HasValue) skuQuery = skuQuery.Where(sku => sku.ProductId == productId.Value);
        if (!string.IsNullOrWhiteSpace(colorName))
        {
            skuQuery = transparentColour
                ? skuQuery.Where(sku => sku.ColorName == null || sku.ColorName == "")
                : skuQuery.Where(sku => sku.ColorName == colorName);
        }
        skuQuery = skuQuery.OrderBy(sku => sku.Product.Name)
            .ThenBy(sku => sku.ColorName ?? "")
            .ThenBy(sku => sku.PowerValue == null || (sku.PowerValue != 0 && sku.PowerSign != "-" && sku.PowerSign != "+") ? 1 : 0)
            .ThenBy(sku => sku.PowerSign == "-" ? -sku.PowerValue : sku.PowerValue)
            .ThenBy(sku => sku.SkuCode);
        var skuCount = await skuQuery.CountAsync(cancellationToken);
        var totalCount = checked(locations.Count * skuCount);
        var pageCombinations = new List<(Location Location, SkuLookup Sku)>(request.PageSize);
        var pageStart = request.Skip;
        var pageEnd = Math.Min(totalCount, pageStart + request.PageSize);
        for (var locationIndex = 0; locationIndex < locations.Count && pageStart < pageEnd; locationIndex++)
        {
            var locationStart = locationIndex * skuCount;
            var from = Math.Max(pageStart, locationStart);
            var to = Math.Min(pageEnd, locationStart + skuCount);
            if (from >= to) continue;
            var segment = await skuQuery
                .Skip(from - locationStart).Take(to - from)
                .Select(sku => new SkuLookup(sku.Id, sku.ProductId, sku.SkuCode, sku.Product.Name, sku.Product.CategoryId, sku.Product.Category.Name, sku.Product.PiecesPerPack, sku.Product.SellMode, sku.Product.OpenedExpiryDuration, sku.Product.SealedExpiryDuration, sku.Product.OpenedExpiryRate, true, sku.ColorName, sku.PowerSign, sku.PowerValue))
                .ToListAsync(cancellationToken);
            pageCombinations.AddRange(segment.Select(sku => (locations[locationIndex], sku)));
        }

        var pageLocationIds = pageCombinations.Select(value => value.Location.Id).Distinct().ToArray();
        var pageSkuIds = pageCombinations.Select(value => value.Sku.Id).Distinct().ToArray();
        var pageBalances = await inventoryDbContext.StockBalances.AsNoTracking().Include(balance => balance.Location)
            .Where(balance => pageLocationIds.Contains(balance.LocationId) && pageSkuIds.Contains(balance.SkuId))
            .ToListAsync(cancellationToken);
        var balancesByKey = pageBalances.ToDictionary(balance => (balance.LocationId, balance.SkuId));
        var loosePieces = await LoadLoosePieceCountsAsync(inventoryDbContext, pageCombinations.Select(value => (value.Location.Id, value.Sku.Id)), cancellationToken);
        var skuLookup = pageCombinations.Select(value => value.Sku).DistinctBy(value => value.Id).ToDictionary(value => value.Id);
            var pageItems = pageCombinations.Select(value =>
        {
            var pieces = loosePieces.GetValueOrDefault((value.Location.Id, value.Sku.Id));
            return balancesByKey.TryGetValue((value.Location.Id, value.Sku.Id), out var balance)
                ? ToResponse(balance, skuLookup, pieces.Available, pieces.Held)
                : ToZeroStockResponse(value.Location, value.Sku, pieces.Available, pieces.Held);
            }).OrderBy(value => value.LocationName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(value => skuLookup[value.SkuId].ProductName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(value => skuLookup[value.SkuId].ColorName ?? "", StringComparer.OrdinalIgnoreCase)
                .ThenBy(value => SignedPower(skuLookup[value.SkuId].PowerSign, skuLookup[value.SkuId].PowerValue).HasValue ? 0 : 1)
                .ThenBy(value => SignedPower(skuLookup[value.SkuId].PowerSign, skuLookup[value.SkuId].PowerValue))
                .ThenBy(value => value.SkuCode, StringComparer.OrdinalIgnoreCase).ToList();

        return Results.Ok(new PagedResult<StockBalanceResponse>(pageItems, request.Page, request.PageSize, totalCount));
    }

    private static async Task<IResult> ListStockColorsAsync(
        Guid? locationId,
        Guid? productId,
        Guid? skuId,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (!TryResolveLocationScope(currentUser, locationId, out var scopedLocationId, out var forbidden))
        {
            return forbidden;
        }

        var skus = catalogDbContext.Skus.AsNoTracking()
            .Where(sku => sku.IsActive && sku.DeletedAt == null && sku.Product.IsActive && sku.Product.DeletedAt == null);
        if (skuId.HasValue) skus = skus.Where(sku => sku.Id == skuId.Value);
        if (productId.HasValue) skus = skus.Where(sku => sku.ProductId == productId.Value);
        var colors = await skus.Select(sku => sku.ColorName).Distinct().ToListAsync(cancellationToken);
        var hasTransparent = colors.Any(string.IsNullOrWhiteSpace);
        var namedColors = colors.Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!).OrderBy(value => value).ToList();
        return Results.Ok(new StockColorOptionsResponse(namedColors, hasTransparent));
    }

    private static async Task<IResult> GetStockBalanceAsync(
        Guid locationId,
        Guid skuId,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (!CanAccessLocation(currentUser, locationId))
        {
            return Results.Forbid();
        }

        var balance = await inventoryDbContext.StockBalances
            .Include(value => value.Location)
            .FirstOrDefaultAsync(value => value.LocationId == locationId && value.SkuId == skuId, cancellationToken);
        if (balance is null)
        {
            return Results.NotFound();
        }

        var skuLookup = await LoadSkuLookupAsync(catalogDbContext, [skuId], cancellationToken);
        var loosePieces = await LoadLoosePiecesAsync(inventoryDbContext, [(locationId, skuId)], cancellationToken);
        return Results.Ok(ToResponse(balance, skuLookup, loosePieces.GetValueOrDefault((locationId, skuId))));
    }

    private static async Task<IResult> GetStockBalanceByIdAsync(
        Guid id,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        var balance = await inventoryDbContext.StockBalances.Include(value => value.Location)
            .FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (balance is null) return Results.NotFound();
        if (!CanAccessLocation(currentUser, balance.LocationId)) return Results.Forbid();

        var skuLookup = await LoadSkuLookupAsync(catalogDbContext, [balance.SkuId], cancellationToken);
        var loosePieces = await LoadLoosePiecesAsync(inventoryDbContext, [(balance.LocationId, balance.SkuId)], cancellationToken);
        return Results.Ok(ToResponse(balance, skuLookup, loosePieces.GetValueOrDefault((balance.LocationId, balance.SkuId))));
    }

    private static async Task<IResult> GetBatchByIdAsync(
        Guid id,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        var batch = await inventoryDbContext.InventoryBatches.Include(value => value.Location)
            .FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (batch is null) return Results.NotFound();
        if (!CanAccessLocation(currentUser, batch.LocationId)) return Results.Forbid();

        var skuLookup = await LoadSkuLookupAsync(catalogDbContext, [batch.SkuId], cancellationToken);
        return Results.Ok(ToResponse(batch, skuLookup));
    }

    private static async Task<IResult> ListProductTotalsAsync(
        Guid? locationId,
        Guid? productId,
        Guid? categoryId,
        bool? includeProducts,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (!TryResolveLocationScope(currentUser, locationId, out var scopedLocationId, out var forbidden))
        {
            return forbidden;
        }

        var query = inventoryDbContext.StockBalances
            .AsNoTracking()
            .AsQueryable();
        if (scopedLocationId.HasValue)
        {
            query = query.Where(balance => balance.LocationId == scopedLocationId.Value);
        }

        var productSkuIds = productId is { } selectedProductId
            ? await LoadProductSkuIdsAsync(catalogDbContext, selectedProductId, cancellationToken)
            : null;
        if (productSkuIds is not null) query = query.Where(balance => productSkuIds.Contains(balance.SkuId));

        var balances = await query
            .GroupBy(balance => balance.SkuId)
            .Select(group => new { SkuId = group.Key, AvailableQty = group.Sum(balance => balance.AvailableQty) })
            .ToListAsync(cancellationToken);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var looseQuery = inventoryDbContext.OpenedPieceLots.AsNoTracking()
            .Where(lot => lot.LoosePieceQuantity > 0 && (lot.PieceExpiryDate == null || lot.PieceExpiryDate >= today));
        if (scopedLocationId.HasValue)
        {
            looseQuery = looseQuery.Where(lot => lot.LocationId == scopedLocationId.Value);
        }
        if (productSkuIds is not null) looseQuery = looseQuery.Where(lot => productSkuIds.Contains(lot.SkuId));
        var looseRows = await looseQuery.ToListAsync(cancellationToken);
        var looseHolds = await LoadActiveLoosePieceHoldsAsync(inventoryDbContext, looseRows.Select(x => x.Id).ToArray(), cancellationToken);
        var loosePieces = looseRows.GroupBy(lot => lot.SkuId)
            .ToDictionary(group => group.Key, group => group.Sum(lot => Math.Max(0, lot.LoosePieceQuantity - looseHolds.GetValueOrDefault(lot.Id))));

        var packsBySku = balances.ToDictionary(balance => balance.SkuId, balance => balance.AvailableQty);
        var skuIds = packsBySku.Where(value => value.Value > 0).Select(value => value.Key)
            .Concat(loosePieces.Keys)
            .Distinct()
            .ToList();
        var skuLookup = await LoadSkuLookupAsync(catalogDbContext, skuIds, cancellationToken);
        var skuRows = skuIds
            .Select(skuId =>
            {
                skuLookup.TryGetValue(skuId, out var sku);
                var availablePacks = packsBySku.GetValueOrDefault(skuId);
                return new
                {
                    SkuId = skuId,
                    AvailablePacks = availablePacks,
                    Sku = sku,
                    AvailablePieces = ToTotalPieces(availablePacks, sku, loosePieces.GetValueOrDefault(skuId))
                };
            })
            .Where(row => row.Sku is not null)
            .Where(row => !categoryId.HasValue || row.Sku!.CategoryId == categoryId.Value)
            .ToList();

        // The collapsed inventory panel needs category totals only.  Do not build every
        // product and expiry-rate breakdown just to discard it before serialization.
        var categoryGroups = skuRows
            .GroupBy(row => new { row.Sku!.CategoryId, row.Sku.CategoryName })
            .OrderBy(group => group.Key.CategoryName)
            .ToList();

        if (includeProducts == false)
        {
            return Results.Ok(categoryGroups.Select(categoryGroup => new InventoryProductCategoryTotalResponse(
                categoryGroup.Key.CategoryId,
                categoryGroup.Key.CategoryName,
                categoryGroup.Select(row => row.Sku!.ProductId).Distinct().Count(),
                categoryGroup.Select(row => row.SkuId).Distinct().Count(),
                categoryGroup.Sum(row => row.AvailablePacks),
                categoryGroup.Any(row => row.AvailablePieces.HasValue) ? categoryGroup.Sum(row => row.AvailablePieces ?? 0) : null,
                [])).ToList());
        }

        var rows = categoryGroups
            .Select(categoryGroup => new InventoryProductCategoryTotalResponse(
                categoryGroup.Key.CategoryId,
                categoryGroup.Key.CategoryName,
                categoryGroup.Select(row => row.Sku!.ProductId).Distinct().Count(),
                categoryGroup.Select(row => row.SkuId).Distinct().Count(),
                categoryGroup.Sum(row => row.AvailablePacks),
                categoryGroup.Any(row => row.AvailablePieces.HasValue) ? categoryGroup.Sum(row => row.AvailablePieces ?? 0) : null,
                categoryGroup
                    .GroupBy(row => new { row.Sku!.ProductId, row.Sku.ProductName })
                    .Select(group => new InventoryProductTotalResponse(
                        group.Key.ProductId,
                        group.Key.ProductName,
                        group.Select(row => row.SkuId).Distinct().Count(),
                        group.Sum(row => row.AvailablePacks),
                        group.Any(row => row.AvailablePieces.HasValue) ? group.Sum(row => row.AvailablePieces ?? 0) : null,
                        group
                            .GroupBy(row => new
                            {
                                row.Sku!.OpenedExpiryDuration,
                                row.Sku.SealedExpiryDuration,
                                row.Sku.OpenedExpiryRate
                            })
                            .Select(rateGroup => new InventoryProductRateTotalResponse(
                                rateGroup.Key.OpenedExpiryDuration,
                                rateGroup.Key.SealedExpiryDuration,
                                rateGroup.Key.OpenedExpiryRate,
                                rateGroup.Select(row => row.SkuId).Distinct().Count(),
                                rateGroup.Sum(row => row.AvailablePacks),
                                rateGroup.Any(row => row.AvailablePieces.HasValue) ? rateGroup.Sum(row => row.AvailablePieces ?? 0) : null))
                            .OrderBy(row => row.OpenedExpiryRate ?? "Not set")
                            .ThenBy(row => row.OpenedExpiryDuration ?? row.SealedExpiryDuration ?? "Not set")
                            .ToList()))
                    .OrderBy(row => row.ProductName)
                    .ToList()))
            .ToList();
        return Results.Ok(rows);
    }

    private static async Task<IResult> ListStockOptionsAsync(
        Guid locationId,
        Guid skuId,
        string? entryMode,
        bool? includeExpired,
        Guid? shopifyOperationId,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        OperationsDbContext operationsDbContext,
        ICurrentUser currentUser,
        IOptions<ShopifyOptions> shopifyOptions,
        IClock clock,
        CancellationToken cancellationToken)
    {
        var canReadShopifyAllocationStock = shopifyOperationId is { } operationId &&
            await CanReadShopifyAllocationStockAsync(
                operationId, locationId, skuId, inventoryDbContext, operationsDbContext,
                currentUser, shopifyOptions.Value, cancellationToken);
        if (!CanAccessLocation(currentUser, locationId) && !canReadShopifyAllocationStock)
        {
            return Results.Forbid();
        }

        var location = await inventoryDbContext.Locations.FirstOrDefaultAsync(value => value.Id == locationId && value.IsActive, cancellationToken);
        if (location is null)
        {
            return Results.NotFound();
        }

        var sku = await catalogDbContext.Skus
            .Include(value => value.Product)
            .FirstOrDefaultAsync(value => value.Id == skuId && value.IsActive && value.DeletedAt == null, cancellationToken);
        if (sku is null)
        {
            return Results.NotFound();
        }

        var today = DateOnly.FromDateTime(clock.EgyptNow);
        var allowExpired = includeExpired == true &&
            LenseeRoles.Normalize(currentUser.Role) is LenseeRoles.Admin or LenseeRoles.ERPAdmin;
        if (includeExpired == true && !allowExpired) return Results.Forbid();
        var reservedByBatch = await LoadReservedBatchQuantitiesAsync(operationsDbContext, locationId, cancellationToken);
        var batches = await inventoryDbContext.InventoryBatches
            .Where(batch =>
                batch.LocationId == locationId &&
                batch.SkuId == skuId &&
                batch.Quantity > 0 &&
                !batch.IsQuarantined &&
                batch.ExpiryDate != null &&
                (allowExpired || batch.ExpiryDate >= today))
            .OrderBy(batch => batch.ExpiryDate == null)
            .ThenBy(batch => batch.ExpiryDate)
            .ThenBy(batch => batch.LotNumber)
            .ToListAsync(cancellationToken);

        var piecePackHolds = await LoadActivePiecePackHoldsAsync(inventoryDbContext, batches.Select(x => x.Id).ToArray(), cancellationToken);

        var packGroups = batches
            .Select(batch => new
            {
                batch.LotNumber,
                batch.ExpiryDate,
                Quantity = Math.Max(batch.Quantity - reservedByBatch.GetValueOrDefault(batch.Id) - piecePackHolds.GetValueOrDefault(batch.Id), 0)
            })
            .Where(batch => batch.Quantity > 0)
            .GroupBy(batch => (LotNumber: NormalizeBlank(batch.LotNumber), batch.ExpiryDate))
            .ToDictionary(group => group.Key, group => group.Sum(batch => batch.Quantity));

        var looseLots = await inventoryDbContext.OpenedPieceLots
            .Where(lot =>
                lot.LocationId == locationId &&
                lot.SkuId == skuId &&
                lot.LoosePieceQuantity > 0 &&
                lot.PieceExpiryDate != null &&
                (allowExpired || lot.PieceExpiryDate >= today))
            .ToListAsync(cancellationToken);
        var looseHolds = await LoadActiveLoosePieceHoldsAsync(inventoryDbContext, looseLots.Select(x => x.Id).ToArray(), cancellationToken);
        var looseByKey = looseLots.GroupBy(lot => (LotNumber: NormalizeBlank(lot.LotNumber), ExpiryDate: lot.BatchExpiryDate))
            .ToDictionary(group => group.Key, group => group.Sum(lot => Math.Max(0, lot.LoosePieceQuantity - looseHolds.GetValueOrDefault(lot.Id))));

        var allowsPieces = AllowsPieceDisplay(location.LocationType) ||
            (string.Equals(entryMode, "Pieces", StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(sku.Product.SellMode, "SealedPackOnly", StringComparison.OrdinalIgnoreCase));
        var piecesPerPack = sku.Product.PiecesPerPack.GetValueOrDefault();
        var requestedPieces = string.Equals(entryMode, "Pieces", StringComparison.OrdinalIgnoreCase);
        var keys = packGroups.Keys.Concat(looseByKey.Keys)
            .Distinct()
            .OrderBy(key => key.ExpiryDate == null)
            .ThenBy(key => key.ExpiryDate)
            .ThenBy(key => key.LotNumber)
            .ToList();

        var options = keys
            .Select(key =>
            {
                packGroups.TryGetValue(key, out var packQuantity);
                looseByKey.TryGetValue(key, out var loosePieceQuantity);
                int? pieceQuantity = allowsPieces && piecesPerPack > 0
                    ? packQuantity * piecesPerPack + loosePieceQuantity
                    : (allowsPieces && loosePieceQuantity > 0 ? loosePieceQuantity : null);
                return new StockOptionResponse(
                    locationId,
                    skuId,
                    key.LotNumber,
                    key.ExpiryDate,
                    packQuantity,
                    pieceQuantity,
                    loosePieceQuantity,
                    BuildStockOptionLabel(key.LotNumber, key.ExpiryDate, packQuantity, pieceQuantity, requestedPieces));
            })
            .Where(option => requestedPieces ? option.PieceQuantity is > 0 : option.PackQuantity > 0)
            .ToList();

        return Results.Ok(options);
    }

    private static async Task<bool> CanReadShopifyAllocationStockAsync(
        Guid operationId,
        Guid locationId,
        Guid skuId,
        InventoryDbContext inventoryDbContext,
        OperationsDbContext operationsDbContext,
        ICurrentUser currentUser,
        ShopifyOptions shopifyOptions,
        CancellationToken cancellationToken)
    {
        if (!shopifyOptions.Enabled || !IsWarehouseClerk(currentUser) ||
            currentUser.LocationId != shopifyOptions.OnlineLocationId)
        {
            return false;
        }

        var operation = await operationsDbContext.OperationLogs.AsNoTracking()
            .Include(value => value.ShopifyOrderLink)
            .Include(value => value.OperationLines)
            .FirstOrDefaultAsync(value => value.Id == operationId && !value.IsDeleted, cancellationToken);
        if (operation is null || operation.ShopifyOrderLink is null || operation.SalesChannel != "Shopify" ||
            operation.OperationType != "RetailSale" || operation.Status != "Draft" ||
            !operation.OperationLines.Any(line => line.SkuId == skuId))
        {
            return false;
        }

        var configuredLocationIsSubWarehouse = await inventoryDbContext.Locations.AsNoTracking().AnyAsync(
            location => location.Id == shopifyOptions.OnlineLocationId && location.IsActive && location.LocationType == "SubWarehouse",
            cancellationToken);
        return await inventoryDbContext.Locations.AsNoTracking().AnyAsync(
            location => location.Id == locationId && location.IsActive && location.LocationType == "SubWarehouse" &&
                (!configuredLocationIsSubWarehouse || location.Id == shopifyOptions.OnlineLocationId),
            cancellationToken);
    }

    private static async Task<IResult> ListAvailableSkuIdsAsync(
        Guid locationId,
        InventoryDbContext inventoryDbContext,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (!CanAccessLocation(currentUser, locationId))
        {
            return Results.Forbid();
        }

        var packSkuIds = await inventoryDbContext.StockBalances.AsNoTracking()
            .Where(balance => balance.LocationId == locationId && balance.AvailableQty > 0)
            .OrderBy(balance => balance.SkuId)
            .Select(balance => balance.SkuId)
            .ToListAsync(cancellationToken);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var looseLots = await inventoryDbContext.OpenedPieceLots.AsNoTracking()
            .Where(lot => lot.LocationId == locationId && lot.LoosePieceQuantity > 0 && (lot.PieceExpiryDate == null || lot.PieceExpiryDate >= today))
            .ToListAsync(cancellationToken);
        var looseHolds = await LoadActiveLoosePieceHoldsAsync(inventoryDbContext, looseLots.Select(x => x.Id).ToArray(), cancellationToken);
        var looseSkuIds = looseLots.Where(lot => lot.LoosePieceQuantity > looseHolds.GetValueOrDefault(lot.Id)).Select(lot => lot.SkuId).Distinct();
        return Results.Ok(packSkuIds.Concat(looseSkuIds).Distinct().OrderBy(id => id).ToList());
    }

    private static async Task<IResult> SetTargetQuantityAsync(
        Guid locationId,
        Guid skuId,
        TargetQuantityRequest request,
        InventoryDbContext dbContext,
        IAuditLogWriter auditLogWriter,
        CancellationToken cancellationToken)
    {
        if (request.TargetPacks < 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.TargetPacks)] = ["Target packs must be zero or greater."]
            });
        }

        var balance = await dbContext.StockBalances.FirstOrDefaultAsync(value => value.LocationId == locationId && value.SkuId == skuId, cancellationToken);
        if (balance is null)
        {
            return Results.NotFound();
        }

        balance.TargetQty = request.TargetPacks;
        await dbContext.SaveChangesAsync(cancellationToken);
        await auditLogWriter.WriteAsync("StockBalance", balance.Id, "SetTarget", new { balance.LocationId, balance.SkuId, balance.TargetQty }, cancellationToken: cancellationToken);

        return Results.NoContent();
    }

    private static async Task<IResult> ListBatchExpiryGroupsAsync(
        Guid? locationId,
        Guid? productId, Guid? skuId, string? colorName, bool? includeEmpty, int? page, int? pageSize,
        InventoryDbContext inventoryDbContext, CatalogDbContext catalogDbContext, OperationsDbContext operationsDbContext,
        ICurrentUser currentUser, IClock clock, CancellationToken cancellationToken)
    {
        if (!TryResolveLocationScope(currentUser, locationId, out var scopedLocationId, out var forbidden))
            return forbidden;

        var request = new PageRequest(page ?? 1, pageSize ?? 25);
        var batchQuery = inventoryDbContext.InventoryBatches.AsNoTracking().Include(batch => batch.Location).AsQueryable();
        var pieceQuery = inventoryDbContext.OpenedPieceLots.AsNoTracking().Include(lot => lot.Location)
            .Where(lot => lot.LoosePieceQuantity > 0);
        if (scopedLocationId.HasValue)
        {
            batchQuery = batchQuery.Where(batch => batch.LocationId == scopedLocationId.Value);
            pieceQuery = pieceQuery.Where(lot => lot.LocationId == scopedLocationId.Value);
        }
        if (skuId.HasValue)
        {
            batchQuery = batchQuery.Where(batch => batch.SkuId == skuId.Value);
            pieceQuery = pieceQuery.Where(lot => lot.SkuId == skuId.Value);
        }
        if (productId is { } selectedProductId)
        {
            var productSkuIds = await LoadProductSkuIdsAsync(catalogDbContext, selectedProductId, cancellationToken);
            batchQuery = batchQuery.Where(batch => productSkuIds.Contains(batch.SkuId));
            pieceQuery = pieceQuery.Where(lot => productSkuIds.Contains(lot.SkuId));
        }
        if (includeEmpty != true) batchQuery = batchQuery.Where(batch => batch.Quantity > 0);
        if (!string.IsNullOrWhiteSpace(colorName))
        {
            var transparent = colorName == "__transparent__";
            var matchingSkuIds = await catalogDbContext.Skus.AsNoTracking()
                .Where(sku => transparent ? sku.ColorName == null || sku.ColorName == "" : sku.ColorName == colorName)
                .Select(sku => sku.Id).ToListAsync(cancellationToken);
            batchQuery = batchQuery.Where(batch => matchingSkuIds.Contains(batch.SkuId));
            pieceQuery = pieceQuery.Where(lot => matchingSkuIds.Contains(lot.SkuId));
        }

        var batches = await batchQuery.ToListAsync(cancellationToken);
        var lots = await pieceQuery.ToListAsync(cancellationToken);
        var skus = await LoadSkuLookupAsync(catalogDbContext,
            batches.Select(batch => batch.SkuId).Concat(lots.Select(lot => lot.SkuId)), cancellationToken);
        var holds = await LoadActiveLoosePieceHoldsAsync(inventoryDbContext, lots.Select(lot => lot.Id).ToArray(), cancellationToken);
        var packHolds = await LoadActivePiecePackHoldsAsync(inventoryDbContext, batches.Select(batch => batch.Id).ToArray(), cancellationToken);
        var operationHolds = new Dictionary<Guid, int>();
        foreach (var id in batches.Select(batch => batch.LocationId).Distinct())
        {
            foreach (var (batchId, quantity) in await LoadReservedBatchQuantitiesAsync(operationsDbContext, id, cancellationToken))
                operationHolds[batchId] = quantity;
        }
        var today = DateOnly.FromDateTime(clock.EgyptNow);
        var entries = new List<BatchExpiryEntryResponse>(batches.Count + lots.Count);
        foreach (var batch in batches)
        {
            if (!skus.TryGetValue(batch.SkuId, out var sku)) continue;
            entries.Add(new BatchExpiryEntryResponse(batch.Id, batch.LocationId, batch.Location.Name,
                sku.ProductId, sku.ProductName, batch.SkuId, sku.SkuCode, sku.IsActive,
                batch.ExpiryDate, batch.LotNumber, batch.Quantity, 0, 0, batch.IsQuarantined,
                batch.Notes, sku.PiecesPerPack, "Pack",
                batch.IsQuarantined || batch.ExpiryDate is null || batch.ExpiryDate < today ? 0 :
                    Math.Max(0, batch.Quantity - packHolds.GetValueOrDefault(batch.Id) - operationHolds.GetValueOrDefault(batch.Id))));
        }
        foreach (var lot in lots)
        {
            if (!skus.TryGetValue(lot.SkuId, out var sku)) continue;
            entries.Add(new BatchExpiryEntryResponse(lot.Id, lot.LocationId, lot.Location.Name,
                sku.ProductId, sku.ProductName, lot.SkuId, sku.SkuCode, sku.IsActive,
                lot.PieceExpiryDate, lot.LotNumber, 0, lot.LoosePieceQuantity,
                lot.PieceExpiryDate is null || lot.PieceExpiryDate < today ? 0 :
                    Math.Max(0, lot.LoosePieceQuantity - holds.GetValueOrDefault(lot.Id)), false,
                null, sku.PiecesPerPack, "Piece", 0));
        }

        var groups = entries.GroupBy(entry => new { entry.LocationId, entry.ProductId, entry.ExpiryDate })
            .Select(group =>
            {
                var rows = group.OrderBy(entry => entry.SkuCode).ThenBy(entry => entry.LotNumber)
                    .ThenBy(entry => entry.Id).ToList();
                var packs = rows.Sum(entry => entry.PackQuantity);
                var pieces = rows.Sum(entry => entry.LoosePieceQuantity);
                var equivalent = rows.All(entry => entry.PackQuantity == 0 || entry.PiecesPerPack is > 0)
                    ? rows.Sum(entry => (long)entry.PackQuantity * (entry.PiecesPerPack ?? 0) + entry.LoosePieceQuantity)
                    : (long?)null;
                var skuRows = rows.GroupBy(entry => entry.SkuId).Select(skuGroup =>
                    new BatchExpirySkuResponse(skuGroup.Key, skuGroup.First().SkuCode, skuGroup.First().SkuIsActive,
                        skuGroup.Sum(entry => entry.PackQuantity), skuGroup.Sum(entry => entry.LoosePieceQuantity),
                        skuGroup.Sum(entry => entry.AvailablePieceQuantity), skuGroup.ToList()))
                    .OrderBy(sku => SignedPower(skus.GetValueOrDefault(sku.SkuId)?.PowerSign, skus.GetValueOrDefault(sku.SkuId)?.PowerValue).HasValue ? 0 : 1)
                    .ThenBy(sku => SignedPower(skus.GetValueOrDefault(sku.SkuId)?.PowerSign, skus.GetValueOrDefault(sku.SkuId)?.PowerValue))
                    .ThenBy(sku => sku.SkuCode, StringComparer.OrdinalIgnoreCase).ToList();
                return new BatchExpiryGroupResponse(group.Key.LocationId, rows[0].LocationName,
                    group.Key.ProductId, rows[0].ProductName, group.Key.ExpiryDate, packs, pieces,
                    equivalent, rows.Where(entry => entry.IsQuarantined).Sum(entry => entry.PackQuantity), skuRows);
            })
            .OrderBy(group => group.LocationName, StringComparer.OrdinalIgnoreCase).ThenBy(group => group.ProductName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group.ExpiryDate == null).ThenBy(group => group.ExpiryDate)
            .ThenBy(group => group.LocationId).ThenBy(group => group.ProductId).ToList();
        return Results.Ok(new PagedResult<BatchExpiryGroupResponse>(
            groups.Skip(request.Skip).Take(request.PageSize).ToList(), request.Page, request.PageSize, groups.Count));
    }

    private static async Task<IResult> ListBatchesAsync(
        Guid? locationId,
        Guid? skuId,
        bool? includeEmpty,
        int? page,
        int? pageSize,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (!TryResolveLocationScope(currentUser, locationId, out var scopedLocationId, out var forbidden))
        {
            return forbidden;
        }

        var request = new PageRequest(page ?? 1, pageSize ?? 25);
        var query = inventoryDbContext.InventoryBatches.Include(batch => batch.Location).AsQueryable();
        if (scopedLocationId.HasValue)
        {
            query = query.Where(batch => batch.LocationId == scopedLocationId.Value);
        }
        if (skuId.HasValue)
        {
            query = query.Where(batch => batch.SkuId == skuId.Value);
        }
        if (includeEmpty != true)
        {
            query = query.Where(batch => batch.Quantity > 0);
        }

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderBy(batch => batch.ExpiryDate == null)
            .ThenBy(batch => batch.ExpiryDate)
            .ThenBy(batch => batch.Location.Name)
            .ThenBy(batch => batch.LotNumber)
            .Skip(request.Skip)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);
        var skuLookup = await LoadSkuLookupAsync(catalogDbContext, rows.Select(row => row.SkuId), cancellationToken);
        // A batch is sealed stock. Loose pieces live in opened lots and must not be
        // repeated on every batch row for the same SKU/location.
        var response = rows.Select(batch => ToResponse(batch, skuLookup)).ToList();

        return Results.Ok(new PagedResult<InventoryBatchResponse>(response, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> ListPieceLotsAsync(
        Guid? locationId,
        Guid? productId, Guid? skuId, int? page, int? pageSize,
        InventoryDbContext inventoryDbContext, CatalogDbContext catalogDbContext,
        ICurrentUser currentUser, CancellationToken cancellationToken)
    {
        if (!TryResolveLocationScope(currentUser, locationId, out var scopedLocationId, out var forbidden))
            return forbidden;
        var request = new PageRequest(page ?? 1, pageSize ?? 25);
        var query = inventoryDbContext.OpenedPieceLots.AsNoTracking().Include(lot => lot.Location)
            .Where(lot => lot.LoosePieceQuantity > 0);
        if (scopedLocationId.HasValue) query = query.Where(lot => lot.LocationId == scopedLocationId.Value);
        if (skuId.HasValue) query = query.Where(lot => lot.SkuId == skuId.Value);
        if (productId is { } selectedProductId)
        {
            var productSkuIds = await LoadProductSkuIdsAsync(catalogDbContext, selectedProductId, cancellationToken);
            query = query.Where(lot => productSkuIds.Contains(lot.SkuId));
        }

        var total = await query.CountAsync(cancellationToken);
        var lots = await query.OrderBy(lot => lot.PieceExpiryDate == null).ThenBy(lot => lot.PieceExpiryDate)
            .ThenBy(lot => lot.Id).Skip(request.Skip).Take(request.PageSize).ToListAsync(cancellationToken);
        var holds = await LoadActiveLoosePieceHoldsAsync(inventoryDbContext, lots.Select(lot => lot.Id).ToArray(), cancellationToken);
        var skus = await LoadSkuLookupAsync(catalogDbContext, lots.Select(lot => lot.SkuId), cancellationToken);
        var items = lots.Select(lot => {
            skus.TryGetValue(lot.SkuId, out var sku);
            return new PieceLotResponse(lot.Id, lot.LocationId, lot.Location.Name, lot.SkuId,
                sku?.SkuCode, sku?.ProductName, lot.LotNumber, lot.PieceExpiryDate,
                lot.LoosePieceQuantity, Math.Max(0, lot.LoosePieceQuantity - holds.GetValueOrDefault(lot.Id)), lot.CreatedFrom);
        }).ToList();
        return Results.Ok(new PagedResult<PieceLotResponse>(items, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> ReleaseQuarantinedBatchAsync(
        Guid id, QuarantineActionRequest request, InventoryDbContext inventoryDbContext,
        StockLedgerService ledgerService, ICurrentUser currentUser, IAuditLogWriter auditLogWriter,
        CancellationToken cancellationToken)
    {
        if (!IsInventoryAdministrator(currentUser)) return Results.Forbid();
        var reason = InputText.NormalizeSingleLine(request.Reason);
        if (request.Quantity <= 0 || reason.Length == 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Quantity)] = ["A positive quantity and inspection reason are required."] });
        var batch = await inventoryDbContext.InventoryBatches.AsNoTracking().FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (batch is null) return Results.NotFound();
        try
        {
            await ledgerService.ReleaseQuarantinedBatchAsync(id, request.Quantity, currentUser.UserId ?? Guid.Empty, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            return Results.Conflict(new { code = "quarantine-action-invalid", detail = exception.Message });
        }
        await auditLogWriter.WriteAsync("InventoryBatch", id, "QuarantineRelease", new { request.Quantity, Reason = reason, ActorRole = LenseeRoles.Normalize(currentUser.Role) }, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    private static async Task<IResult> WriteOffQuarantinedBatchAsync(
        Guid id, QuarantineActionRequest request, InventoryDbContext inventoryDbContext,
        StockLedgerService ledgerService, ICurrentUser currentUser, IAuditLogWriter auditLogWriter,
        CancellationToken cancellationToken)
    {
        if (!IsInventoryAdministrator(currentUser)) return Results.Forbid();
        var reason = InputText.NormalizeSingleLine(request.Reason);
        if (request.Quantity <= 0 || reason.Length == 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Quantity)] = ["A positive quantity and inspection reason are required."] });
        var batch = await inventoryDbContext.InventoryBatches.AsNoTracking().FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (batch is null) return Results.NotFound();
        try
        {
            await ledgerService.WriteOffQuarantinedBatchAsync(id, request.Quantity, currentUser.UserId ?? Guid.Empty, cancellationToken);
        }
        catch (InvalidOperationException exception)
        {
            return Results.Conflict(new { code = "quarantine-action-invalid", detail = exception.Message });
        }
        await auditLogWriter.WriteAsync("InventoryBatch", id, "QuarantineWriteOff", new { request.Quantity, Reason = reason, ActorRole = LenseeRoles.Normalize(currentUser.Role) }, cancellationToken: cancellationToken);
        return Results.NoContent();
    }

    private static bool IsInventoryAdministrator(ICurrentUser currentUser) =>
        LenseeRoles.Normalize(currentUser.Role) is LenseeRoles.Admin or LenseeRoles.ERPAdmin;

    private static async Task<IResult> ListTransactionsAsync(
        Guid? locationId,
        Guid? productId,
        Guid? skuId,
        int? page,
        int? pageSize,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (!TryResolveLocationScope(currentUser, locationId, out var scopedLocationId, out var forbidden))
        {
            return forbidden;
        }

        var request = new PageRequest(page ?? 1, pageSize ?? 25);
        var query = inventoryDbContext.StockTransactions.Include(transaction => transaction.Location).AsQueryable();
        if (scopedLocationId.HasValue)
        {
            query = query.Where(transaction => transaction.LocationId == scopedLocationId.Value);
        }
        if (skuId.HasValue)
        {
            query = query.Where(transaction => transaction.SkuId == skuId.Value);
        }

        if (productId is { } selectedProductId)
        {
            var productSkuIds = await LoadProductSkuIdsAsync(catalogDbContext, selectedProductId, cancellationToken);
            query = query.Where(transaction => productSkuIds.Contains(transaction.SkuId));
        }

        var total = await query.CountAsync(cancellationToken);
        var rows = await query
            .OrderByDescending(transaction => transaction.CreatedAt)
            .Skip(request.Skip)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);
        var skuLookup = await LoadSkuLookupAsync(catalogDbContext, rows.Select(row => row.SkuId), cancellationToken);
        var response = rows.Select(transaction => ToResponse(transaction, skuLookup)).ToList();

        return Results.Ok(new PagedResult<StockTransactionResponse>(response, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> ListTransferBlockedBatchesAsync(
        Guid? locationId,
        Guid? productId,
        Guid? skuId,
        bool? paged,
        int? page,
        int? pageSize,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        IClock clock,
        CancellationToken cancellationToken)
    {
        if (!TryResolveLocationScope(currentUser, locationId, out var scopedLocationId, out var forbidden))
        {
            return forbidden;
        }

        var today = DateOnly.FromDateTime(clock.EgyptNow);
        var query = inventoryDbContext.InventoryBatches.AsNoTracking()
            .Include(batch => batch.Location)
            .Where(batch => batch.Quantity > 0 && batch.ExpiryDate != null && batch.ExpiryDate < today)
            .AsQueryable();
        if (scopedLocationId.HasValue)
        {
            query = query.Where(batch => batch.LocationId == scopedLocationId.Value);
        }
        if (skuId.HasValue)
        {
            query = query.Where(batch => batch.SkuId == skuId.Value);
        }

        if (productId is { } selectedProductId)
        {
            var productSkuIds = await LoadProductSkuIdsAsync(catalogDbContext, selectedProductId, cancellationToken);
            query = query.Where(batch => productSkuIds.Contains(batch.SkuId));
        }

        var total = paged == true ? await query.CountAsync(cancellationToken) : 0;
        var orderedQuery = query
            .OrderBy(batch => batch.ExpiryDate)
            .ThenBy(batch => batch.Location.Name)
            .ThenBy(batch => batch.LotNumber)
            .ThenBy(batch => batch.Id);
        var request = new PageRequest(page ?? 1, pageSize ?? 25);
        var batches = await (paged == true
                ? orderedQuery.Skip(request.Skip).Take(request.PageSize)
                : orderedQuery)
            .ToListAsync(cancellationToken);
        var skuIds = batches.Select(batch => batch.SkuId).Distinct().ToArray();
        var skuLookup = await catalogDbContext.Skus
            .Include(sku => sku.Product)
            .Where(sku => skuIds.Contains(sku.Id))
            .Select(sku => new
            {
                sku.Id,
                sku.ProductId,
                sku.SkuCode,
                ProductName = sku.Product.Name,
                sku.Product.PiecesPerPack,
                sku.Product.SellMode
            })
            .ToDictionaryAsync(sku => sku.Id, cancellationToken);

        var rows = new List<TransferBlockedBatchResponse>();
        foreach (var batch in batches)
        {
            if (!skuLookup.TryGetValue(batch.SkuId, out var sku))
            {
                continue;
            }

            rows.Add(new TransferBlockedBatchResponse(
                batch.Id,
                batch.LocationId,
                batch.Location.Name,
                batch.Location.LocationType,
                batch.SkuId,
                sku.SkuCode,
                sku.ProductName,
                batch.LotNumber,
                batch.ExpiryDate,
                batch.Quantity,
                ToPieces(batch.Quantity, new SkuLookup(sku.Id, sku.ProductId, sku.SkuCode, sku.ProductName, Guid.Empty, "Uncategorized", sku.PiecesPerPack, sku.SellMode, null, null, null, true), batch.Location.LocationType),
                null,
                null,
                "Expired"));
        }

        return paged == true
            ? Results.Ok(new PagedResult<TransferBlockedBatchResponse>(rows, request.Page, request.PageSize, total))
            : Results.Ok(rows);
    }

    private static async Task<IResult> CreateReceiptAsync(
        InventoryReceiptRequest request,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        InventoryReceiptCommandService receiptCommandService,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(idempotencyKey, out var commandKey) || commandKey == Guid.Empty)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["Idempotency-Key"] = ["A UUID Idempotency-Key header is required."]
            });
        }

        var requestHash = ComputeReceiptRequestHash(request);
        var replay = await receiptCommandService.TryReplayAsync(commandKey, requestHash, cancellationToken);
        if (replay.IsKeyReused)
        {
            return Results.Conflict(new
            {
                code = "idempotency-key-reused",
                detail = "The Idempotency-Key has already been used with a different request."
            });
        }
        if (replay.Response is not null)
        {
            return CreatedReceiptResponse(replay.Response);
        }

        var errors = ValidateReceipt(request);
        if (errors.Count > 0)
        {
            return Results.ValidationProblem(errors);
        }

        if (!await inventoryDbContext.Locations.AnyAsync(location => location.Id == request.LocationId && location.IsActive, cancellationToken))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.LocationId)] = ["Location must exist and be active."]
            });
        }

        var sku = await catalogDbContext.Skus.Include(value => value.Product)
            .FirstOrDefaultAsync(value => value.Id == request.SkuId && value.IsActive && value.DeletedAt == null && value.Product.IsActive && value.Product.DeletedAt == null, cancellationToken);
        if (sku is null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.SkuId)] = ["SKU must exist and be active."]
            });
        }
        if (request.EntryMode == "Pieces" && sku is not null &&
            (sku.Product.SellMode == "SealedPackOnly" || sku.Product.PiecesPerPack is not > 0))
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.EntryMode)] = ["This SKU cannot be received as loose pieces."] });

        var execution = await receiptCommandService.ExecuteAsync(
            commandKey,
            requestHash,
            request.LocationId,
            request.SkuId,
            request.PackQuantity,
            request.PieceQuantity,
            request.EntryMode,
            request.LotNumber,
            request.ExpiryDate,
            request.Notes,
            cancellationToken);
        if (execution.IsKeyReused)
        {
            return Results.Conflict(new
            {
                code = "idempotency-key-reused",
                detail = "The Idempotency-Key has already been used with a different request."
            });
        }
        if (execution.InvalidReference is not null)
        {
            return execution.InvalidReference == nameof(request.LocationId)
                ? Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    [nameof(request.LocationId)] = ["Location must exist and be active."]
                })
                : Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    [nameof(request.SkuId)] = ["SKU must exist and be active."]
                });
        }

        return CreatedReceiptResponse(execution.Response
            ?? throw new InvalidOperationException("The receipt command did not return a replayable response."));
    }

    private static IResult CreatedReceiptResponse(InventoryReceiptExecutionResponse stored)
    {
        var response = new InventoryReceiptResponse(stored.BatchId, stored.LocationId, stored.SkuId,
            stored.BatchPackQuantity, stored.EntryMode, stored.ReceivedPieceQuantity);
        return Results.Created($"/api/v1/inventory/batches/{response.BatchId}", response);
    }

    private static string ComputeReceiptRequestHash(InventoryReceiptRequest request)
    {
        // Preserve hashes for pack-only commands created before piece receipts existed.
        var canonical = request.EntryMode is null && request.PieceQuantity is null
            ? JsonSerializer.Serialize(new { request.LocationId, request.SkuId, request.PackQuantity, request.LotNumber, request.ExpiryDate, request.Notes }, JsonOptions)
            : JsonSerializer.Serialize(request, JsonOptions);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    private static Dictionary<string, string[]> ValidateReceipt(InventoryReceiptRequest request)
    {
        var errors = new Dictionary<string, string[]>();
        if (request.LocationId == Guid.Empty)
        {
            errors[nameof(request.LocationId)] = ["Location is required."];
        }
        if (request.SkuId == Guid.Empty)
        {
            errors[nameof(request.SkuId)] = ["SKU is required."];
        }
        if (request.EntryMode is not null and not ("Packs" or "Pieces"))
            errors[nameof(request.EntryMode)] = ["Entry mode must be Packs or Pieces."];
        if (request.EntryMode == "Pieces")
        {
            if (request.PackQuantity != 0 || request.PieceQuantity is not > 0)
                errors[nameof(request.PieceQuantity)] = ["Enter a positive piece quantity and no pack quantity."];
        }
        else if (request.PackQuantity <= 0 || request.PieceQuantity is > 0)
        {
            errors[nameof(request.PackQuantity)] = ["Pack quantity must be greater than zero."];
        }
        if (request.LotNumber?.Length > 100)
        {
            errors[nameof(request.LotNumber)] = ["Lot number must be 100 characters or fewer."];
        }

        return errors;
    }

    private static bool TryResolveLocationScope(ICurrentUser currentUser, Guid? requestedLocationId, out Guid? scopedLocationId, out IResult forbidden)
    {
        scopedLocationId = requestedLocationId;
        forbidden = Results.Forbid();
        if (!IsWarehouseClerk(currentUser))
        {
            return true;
        }

        if (currentUser.LocationId is not { } clerkLocationId)
        {
            return false;
        }

        if (requestedLocationId.HasValue && requestedLocationId.Value != clerkLocationId)
        {
            return false;
        }

        scopedLocationId = clerkLocationId;
        return true;
    }

    private static bool CanAccessLocation(ICurrentUser currentUser, Guid locationId) =>
        !IsWarehouseClerk(currentUser) || currentUser.LocationId == locationId;

    private static bool IsWarehouseClerk(ICurrentUser currentUser) =>
        string.Equals(currentUser.Role, LenseeRoles.WarehouseClerk, StringComparison.OrdinalIgnoreCase);

    private static async Task<Dictionary<Guid, SkuLookup>> LoadSkuLookupAsync(CatalogDbContext dbContext, IEnumerable<Guid> skuIds, CancellationToken cancellationToken)
    {
        var ids = skuIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        var rows = await dbContext.Skus
            .Include(sku => sku.Product)
            .ThenInclude(product => product.Category)
            .Where(sku => ids.Contains(sku.Id))
            .Select(sku => new SkuLookup(sku.Id, sku.ProductId, sku.SkuCode, sku.Product.Name, sku.Product.CategoryId, sku.Product.Category.Name, sku.Product.PiecesPerPack, sku.Product.SellMode, sku.Product.OpenedExpiryDuration, sku.Product.SealedExpiryDuration, sku.Product.OpenedExpiryRate, sku.IsActive && sku.DeletedAt == null && sku.Product.IsActive && sku.Product.DeletedAt == null, sku.ColorName, sku.PowerSign, sku.PowerValue))
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(sku => sku.Id);
    }

    private static decimal? SignedPower(string? sign, decimal? value) =>
        value is null || (value != 0 && sign is not ("-" or "+")) ? null : value == 0 ? 0 : sign == "-" ? -value : value;

    private static async Task<IReadOnlyList<StockBalanceResponse>> BuildZeroStockRowsAsync(
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        Guid? locationId,
        Guid? skuId,
        IReadOnlyCollection<StockBalance> existingBalances,
        CancellationToken cancellationToken)
    {
        var existingKeys = existingBalances
            .Select(balance => (balance.LocationId, balance.SkuId))
            .ToHashSet();
        var locationsQuery = inventoryDbContext.Locations.Where(location => location.IsActive).AsQueryable();
        if (locationId.HasValue)
        {
            locationsQuery = locationsQuery.Where(location => location.Id == locationId.Value);
        }

        var locations = await locationsQuery.OrderBy(location => location.Name).ToListAsync(cancellationToken);
        var skuQuery = catalogDbContext.Skus
            .Include(sku => sku.Product)
            .ThenInclude(product => product.Category)
            .Where(sku => sku.IsActive && sku.DeletedAt == null && sku.Product.IsActive && sku.Product.DeletedAt == null)
            .AsQueryable();
        if (skuId.HasValue)
        {
            skuQuery = skuQuery.Where(sku => sku.Id == skuId.Value);
        }

        var skus = await skuQuery
            .OrderBy(sku => sku.SkuCode)
            .Select(sku => new SkuLookup(sku.Id, sku.ProductId, sku.SkuCode, sku.Product.Name, sku.Product.CategoryId, sku.Product.Category.Name, sku.Product.PiecesPerPack, sku.Product.SellMode, sku.Product.OpenedExpiryDuration, sku.Product.SealedExpiryDuration, sku.Product.OpenedExpiryRate, true, sku.ColorName, sku.PowerSign, sku.PowerValue))
            .ToListAsync(cancellationToken);
        var rows = new List<StockBalanceResponse>();
        foreach (var location in locations)
        {
            foreach (var sku in skus)
            {
                if (existingKeys.Contains((location.Id, sku.Id)))
                {
                    continue;
                }

                rows.Add(ToZeroStockResponse(location, sku));
            }
        }

        return rows;
    }

    private static StockBalanceResponse ToZeroStockResponse(Location location, SkuLookup sku, int loosePieces = 0, int heldPieces = 0) =>
        new(
            location.Id,
            location.Name,
            location.LocationType,
            sku.Id,
            sku.SkuCode,
            sku.ProductName,
            sku.IsActive,
            sku.PiecesPerPack,
            sku.SellMode,
            0,
            ToPieces(0, sku, location.LocationType) is { } derivedPieces ? derivedPieces + loosePieces : null,
            0,
            ToPieces(0, sku, location.LocationType),
            0,
            ToPieces(0, sku, location.LocationType),
            null,
            null,
            0,
            null,
            ToTotalPieces(0, sku, loosePieces),
            FormatQuantity(0, loosePieces, sku.PiecesPerPack),
            0,
            loosePieces,
            loosePieces,
            heldPieces);

    private static StockBalanceResponse ToResponse(StockBalance balance, IReadOnlyDictionary<Guid, SkuLookup> skuLookup, int loosePieces, int heldPieces = 0)
    {
        skuLookup.TryGetValue(balance.SkuId, out var sku);
        var availablePieces = ToPieces(balance.AvailableQty, sku, balance.Location.LocationType);
        var totalPieces = sku?.PiecesPerPack is > 0 ? checked(balance.AvailableQty * sku.PiecesPerPack.Value + loosePieces) : (int?)null;
        return new StockBalanceResponse(
            balance.LocationId,
            balance.Location.Name,
            balance.Location.LocationType,
            balance.SkuId,
            sku?.SkuCode,
            sku?.ProductName,
            sku?.IsActive,
            sku?.PiecesPerPack,
            sku?.SellMode,
            balance.AvailableQty,
            availablePieces.HasValue ? availablePieces + loosePieces : null,
            balance.ReservedInWarehouseQty,
            ToPieces(balance.ReservedInWarehouseQty, sku, balance.Location.LocationType),
            balance.ReservedWithRepQty,
            ToPieces(balance.ReservedWithRepQty, sku, balance.Location.LocationType),
            balance.TargetQty,
            ToPieces(balance.TargetQty, sku, balance.Location.LocationType),
            balance.RowVersion,
            balance.LastUpdated,
            totalPieces,
            FormatQuantity(balance.AvailableQty, loosePieces, sku?.PiecesPerPack),
            balance.AvailableQty,
            loosePieces,
            loosePieces,
            heldPieces);
    }

    private static InventoryBatchResponse ToResponse(InventoryBatch batch, IReadOnlyDictionary<Guid, SkuLookup> skuLookup)
    {
        skuLookup.TryGetValue(batch.SkuId, out var sku);
        var totalPieces = sku?.PiecesPerPack is > 0 ? checked(batch.Quantity * sku.PiecesPerPack.Value) : (int?)null;
        return new InventoryBatchResponse(
            batch.Id,
            batch.LocationId,
            batch.Location.Name,
            batch.Location.LocationType,
            batch.SkuId,
            sku?.SkuCode,
            sku?.ProductName,
            sku?.IsActive,
            batch.LotNumber,
            batch.ExpiryDate,
            batch.Quantity,
            ToPieces(batch.Quantity, sku, batch.Location.LocationType),
            batch.Notes,
            batch.CreatedAt,
            batch.IsQuarantined,
            totalPieces,
            FormatQuantity(batch.Quantity, 0, sku?.PiecesPerPack),
            batch.Quantity,
            0);
    }

    private static StockTransactionResponse ToResponse(StockTransaction transaction, IReadOnlyDictionary<Guid, SkuLookup> skuLookup)
    {
        skuLookup.TryGetValue(transaction.SkuId, out var sku);
        return new StockTransactionResponse(
            transaction.Id,
            transaction.LocationId,
            transaction.Location.Name,
            transaction.Location.LocationType,
            transaction.SkuId,
            sku?.SkuCode,
            sku?.ProductName,
            sku?.IsActive,
            transaction.TransactionType,
            transaction.QuantityChange,
            transaction.QuantityUnit,
            transaction.RelatedTransactionId,
            transaction.ConversionPiecesPerPack,
            transaction.ReferenceOperationId,
            transaction.CreatedAt);
    }

    private static int? ToPieces(int? packs, SkuLookup? sku, string locationType) =>
        packs.HasValue && AllowsPieceDisplay(locationType) && sku?.PiecesPerPack is > 0 ? packs.Value * sku.PiecesPerPack.Value : null;

    private static int? ToTotalPieces(int packs, SkuLookup? sku, int loosePieces) =>
        sku?.PiecesPerPack is > 0 ? (packs * sku.PiecesPerPack.Value) + loosePieces : null;

    private static string? FormatQuantity(int packs, int loosePieces, int? piecesPerPack) =>
        piecesPerPack is > 0 ? $"{packs} packs + {loosePieces} pieces" : null;

    private static async Task<Dictionary<(Guid LocationId, Guid SkuId), int>> LoadLoosePiecesAsync(
        InventoryDbContext dbContext,
        IEnumerable<(Guid LocationId, Guid SkuId)> keys,
        CancellationToken cancellationToken)
    {
        var counts = await LoadLoosePieceCountsAsync(dbContext, keys, cancellationToken);
        return counts.ToDictionary(pair => pair.Key, pair => pair.Value.Available);
    }

    private static async Task<Dictionary<(Guid LocationId, Guid SkuId), (int Available, int Held)>> LoadLoosePieceCountsAsync(
        InventoryDbContext dbContext,
        IEnumerable<(Guid LocationId, Guid SkuId)> keys,
        CancellationToken cancellationToken)
    {
        var keyList = keys.Distinct().ToList();
        if (keyList.Count == 0)
        {
            return [];
        }

        var locationIds = keyList.Select(key => key.LocationId).Distinct().ToArray();
        var skuIds = keyList.Select(key => key.SkuId).Distinct().ToArray();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var lots = await dbContext.OpenedPieceLots
            .Where(lot => locationIds.Contains(lot.LocationId) && skuIds.Contains(lot.SkuId) && lot.LoosePieceQuantity > 0 && (lot.PieceExpiryDate == null || lot.PieceExpiryDate >= today))
            .ToListAsync(cancellationToken);

        var held = await LoadActiveLoosePieceHoldsAsync(dbContext, lots.Select(x => x.Id).ToArray(), cancellationToken);

        return lots
            .GroupBy(lot => (lot.LocationId, lot.SkuId))
            .ToDictionary(group => group.Key, group => (
                Available: group.Sum(lot => Math.Max(0, lot.LoosePieceQuantity - held.GetValueOrDefault(lot.Id))),
                Held: group.Sum(lot => Math.Min(lot.LoosePieceQuantity, held.GetValueOrDefault(lot.Id)))));
    }

    private static async Task<Dictionary<Guid, int>> LoadActiveLoosePieceHoldsAsync(InventoryDbContext db,
        Guid[] lotIds, CancellationToken ct)
    {
        if (lotIds.Length == 0) return [];
        var allocations = await db.StockPieceReservationAllocations.AsNoTracking()
            .Where(x => x.Reservation.Status == "Active" && x.SourceOpenedPieceLotId.HasValue && lotIds.Contains(x.SourceOpenedPieceLotId.Value))
            .Select(x => new { x.SourceOpenedPieceLotId, x.PieceQuantity })
            .ToListAsync(ct);
        return allocations.GroupBy(x => x.SourceOpenedPieceLotId!.Value)
            .ToDictionary(x => x.Key, x => x.Sum(y => y.PieceQuantity));
    }

    private static async Task<Dictionary<Guid, int>> LoadActivePiecePackHoldsAsync(InventoryDbContext db,
        Guid[] batchIds, CancellationToken ct)
    {
        if (batchIds.Length == 0) return [];
        var allocations = await db.StockPieceReservationAllocations.AsNoTracking()
            .Where(x => x.Reservation.Status == "Active" && x.PhysicalPacksHeld > 0 && batchIds.Contains(x.SourceBatchId))
            .Select(x => new { x.SourceBatchId, x.PhysicalPacksHeld })
            .ToListAsync(ct);
        return allocations.GroupBy(x => x.SourceBatchId)
            .ToDictionary(x => x.Key, x => x.Sum(y => y.PhysicalPacksHeld));
    }

    private static async Task<Dictionary<Guid, int>> LoadReservedBatchQuantitiesAsync(
        OperationsDbContext dbContext,
        Guid locationId,
        CancellationToken cancellationToken)
    {
        var operations = await dbContext.OperationLogs
            .Include(operation => operation.OperationVersions)
            .Where(operation =>
                !operation.IsDeleted &&
                operation.SourceLocationId == locationId &&
                operation.Status == "Reserved")
            .ToListAsync(cancellationToken);

        var reserved = new Dictionary<Guid, int>();
        foreach (var operation in operations)
        {
            foreach (var allocation in ReadOperationAllocations(operation))
            {
                foreach (var batch in allocation.Allocations)
                {
                    reserved.TryGetValue(batch.BatchId, out var current);
                    reserved[batch.BatchId] = current + batch.Quantity;
                }
            }
        }

        return reserved;
    }

    private static IReadOnlyList<InventoryTransferAllocationSnapshot> ReadOperationAllocations(OperationLog operation)
    {
        var snapshot = operation.OperationVersions
            .OrderByDescending(version => version.VersionNumber)
            .Select(version =>
            {
                try
                {
                    return JsonSerializer.Deserialize<InventoryOperationSnapshot>(version.SnapshotData, JsonOptions);
                }
                catch
                {
                    return null;
                }
            })
            // Older audit snapshots and newer Shopify reservation snapshots do
            // not necessarily contain transfer allocations. Treat an omitted
            // collection as an empty snapshot while searching older versions.
            .FirstOrDefault(value => value?.TransferAllocations?.Count > 0);

        return snapshot?.TransferAllocations ?? [];
    }

    private static string BuildStockOptionLabel(string? lotNumber, DateOnly? expiryDate, int packQuantity, int? pieceQuantity, bool requestedPieces)
    {
        var expiry = expiryDate?.ToString("dd/MM/yyyy") ?? "No expiry";
        var lot = string.IsNullOrWhiteSpace(lotNumber) ? "No lot" : lotNumber;
        var quantity = requestedPieces && pieceQuantity.HasValue
            ? $"{pieceQuantity.Value} piece(s)"
            : $"{packQuantity} pack(s)";
        return $"{expiry} / {lot} / {quantity}";
    }

    private static string? NormalizeBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeLocationType(string? value) => value?.Trim() switch
    {
        "MainWarehouse" => "MainWarehouse",
        "SubWarehouse" => "SubWarehouse",
        "Retail" => "Retail",
        "Online" => "Online",
        _ => null
    };

    private static bool AllowsPieceDisplay(string locationType) =>
        !string.Equals(locationType, "MainWarehouse", StringComparison.OrdinalIgnoreCase);

}

public sealed record LocationResponse(Guid Id, string Name, string LocationType, bool IsActive);

public sealed record CreateLocationRequest(string Name, string LocationType);

public sealed record StockBalanceResponse(
    Guid LocationId,
    string LocationName,
    string LocationType,
    Guid SkuId,
    string? SkuCode,
    string? ProductName,
    bool? SkuIsActive,
    int? PiecesPerPack,
    string? SellMode,
    int AvailablePacks,
    int? AvailablePieces,
    int ReservedInWarehousePacks,
    int? ReservedInWarehousePieces,
    int ReservedWithRepPacks,
    int? ReservedWithRepPieces,
    int? TargetPacks,
    int? TargetPieces,
    int RowVersion,
    DateTime? LastUpdated,
    int? TotalPieces = null,
    string? DisplayQuantity = null,
    int? DisplayPacks = null,
    int? DisplayPieces = null,
    int AvailableLoosePieces = 0,
    int HeldLoosePieces = 0);

public sealed record InventoryProductCategoryTotalResponse(
    Guid CategoryId,
    string CategoryName,
    int ProductCount,
    int SkuCount,
    int TotalPacks,
    int? TotalPieces,
    IReadOnlyList<InventoryProductTotalResponse> Products);

public sealed record InventoryProductTotalResponse(
    Guid ProductId,
    string ProductName,
    int SkuCount,
    int TotalPacks,
    int? TotalPieces,
    IReadOnlyList<InventoryProductRateTotalResponse> RateTotals);

public sealed record InventoryProductRateTotalResponse(
    string? OpenedExpiryDuration,
    string? SealedExpiryDuration,
    string? OpenedExpiryRate,
    int SkuCount,
    int TotalPacks,
    int? TotalPieces);

public sealed record InventoryBatchResponse(
    Guid Id,
    Guid LocationId,
    string LocationName,
    string LocationType,
    Guid SkuId,
    string? SkuCode,
    string? ProductName,
    bool? SkuIsActive,
    string? LotNumber,
    DateOnly? ExpiryDate,
    int PackQuantity,
    int? PieceQuantity,
    string? Notes,
    DateTime CreatedAt,
    bool IsQuarantined = false,
    int? TotalPieces = null,
    string? DisplayQuantity = null,
    int? DisplayPacks = null,
    int? DisplayPieces = null);

public sealed record BatchExpiryEntryResponse(
    Guid Id, Guid LocationId, string LocationName, Guid ProductId, string ProductName,
    Guid SkuId, string SkuCode, bool SkuIsActive, DateOnly? ExpiryDate, string? LotNumber,
    int PackQuantity, int LoosePieceQuantity, int AvailablePieceQuantity, bool IsQuarantined,
    string? Notes, int? PiecesPerPack, string StockUnit, int AvailablePackQuantity);

public sealed record BatchExpirySkuResponse(
    Guid SkuId, string SkuCode, bool SkuIsActive, int PackQuantity,
    int LoosePieceQuantity, int AvailablePieceQuantity, IReadOnlyList<BatchExpiryEntryResponse> Entries);

public sealed record BatchExpiryGroupResponse(
    Guid LocationId, string LocationName, Guid ProductId, string ProductName,
    DateOnly? ExpiryDate, int PackQuantity, int LoosePieceQuantity,
    long? TotalPieces, int QuarantinedPacks,
    IReadOnlyList<BatchExpirySkuResponse> Skus);

public sealed record QuarantineActionRequest(int Quantity, string Reason);

public sealed record StockOptionResponse(
    Guid LocationId,
    Guid SkuId,
    string? LotNumber,
    DateOnly? ExpiryDate,
    int PackQuantity,
    int? PieceQuantity,
    int LoosePieceQuantity,
    string Label);

public sealed record StockTransactionResponse(
    Guid Id,
    Guid LocationId,
    string LocationName,
    string LocationType,
    Guid SkuId,
    string? SkuCode,
    string? ProductName,
    bool? SkuIsActive,
    string TransactionType,
    int QuantityChange,
    string? QuantityUnit,
    Guid? RelatedTransactionId,
    int? ConversionPiecesPerPack,
    Guid? ReferenceOperationId,
    DateTime CreatedAt);

public sealed record TransferBlockedBatchResponse(
    Guid Id,
    Guid LocationId,
    string LocationName,
    string LocationType,
    Guid SkuId,
    string? SkuCode,
    string? ProductName,
    string? LotNumber,
    DateOnly? ExpiryDate,
    int PackQuantity,
    int? PieceQuantity,
    string? OpenedExpiryDuration,
    DateOnly? MinimumTransferExpiryDate,
    string Reason);

public sealed record TargetQuantityRequest(int? TargetPacks);

public sealed record InventoryReceiptRequest(Guid LocationId, Guid SkuId, int PackQuantity, string? LotNumber, DateOnly? ExpiryDate, string? Notes, string? EntryMode = null, int? PieceQuantity = null);

public sealed record InventoryReceiptResponse(Guid BatchId, Guid LocationId, Guid SkuId, int BatchPackQuantity, string? EntryMode = null, int? ReceivedPieceQuantity = null);

public sealed record PieceLotResponse(Guid Id, Guid LocationId, string LocationName, Guid SkuId,
    string? SkuCode, string? ProductName, string? LotNumber, DateOnly? ExpiryDate,
    int LoosePieceQuantity, int AvailablePieceQuantity, Guid? SourceOperationId);

internal sealed record SkuLookup(Guid Id, Guid ProductId, string SkuCode, string ProductName, Guid CategoryId, string CategoryName, int? PiecesPerPack, string? SellMode, string? OpenedExpiryDuration, string? SealedExpiryDuration, string? OpenedExpiryRate, bool IsActive, string? ColorName = null, string? PowerSign = null, decimal? PowerValue = null);
internal sealed record StockColorOptionsResponse(IReadOnlyList<string> Colors, bool HasTransparent);

internal sealed record InventoryOperationSnapshot(
    string OperationType,
    string Status,
    Guid? SourceLocationId,
    Guid? DestinationLocationId,
    IReadOnlyList<InventoryOperationLineSnapshot> Lines,
    IReadOnlyList<InventoryTransferAllocationSnapshot> TransferAllocations);

internal sealed record InventoryOperationLineSnapshot(Guid SkuId, string SkuCode, string ProductName, string Section, int PackQuantity, string? LotNumber, DateOnly? ExpiryDate);

internal sealed record InventoryTransferAllocationSnapshot(Guid SkuId, IReadOnlyList<BatchAllocation> Allocations);
