using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Serialization;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.Identity.Data;
using Lensee.Modules.Inventory.Data;
using Lensee.Modules.Operations.Data;
using Lensee.SharedKernel.Abstractions;
using Lensee.SharedKernel.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lensee.Tests;

[CollectionDefinition(CollectionName, DisableParallelization = true)]
public sealed class InventoryEndpointContractTestCollection
{
    public const string CollectionName = "Inventory endpoint contract tests";
}

[Collection(InventoryEndpointContractTestCollection.CollectionName)]
public sealed class InventoryEndpointContractTests : IClassFixture<InventoryEndpointFactory>
{
    private readonly InventoryEndpointFactory _factory;

    public InventoryEndpointContractTests(InventoryEndpointFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task Admin_CanReadInventoryAndPostReceipt()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        var receipt = await PostReceiptAsync(client, new
        {
            locationId = seed.LocationA,
            skuId = seed.SkuId,
            packQuantity = 7,
            lotNumber = "A-1",
            expiryDate = "2028-06-01",
            notes = "Contract test"
        });
        var balances = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>("/api/v1/inventory/stock-balances");

        Assert.Equal(HttpStatusCode.Created, receipt.StatusCode);
        Assert.NotNull(balances);
        Assert.Contains(balances!.Items, balance => balance.LocationId == seed.LocationA && balance.SkuId == seed.SkuId && balance.AvailablePacks == 7);
        Assert.Contains(balances.Items, balance => balance.LocationId == seed.LocationA && balance.SkuId == seed.SkuId && balance.AvailablePieces is null);
    }

    [Fact]
    public async Task MainWarehousePieceMode_ReturnsEligibleBatchExpiryOptionsForBothModeProduct()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);
        var expiry = DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(6);
        var receipt = await PostReceiptAsync(client, new
        {
            locationId = seed.LocationA,
            skuId = seed.SkuId,
            packQuantity = 2,
            lotNumber = "PIECE-OPTIONS-MAIN",
            expiryDate = expiry.ToString("yyyy-MM-dd")
        });

        var options = await client.GetFromJsonAsync<List<StockOptionContract>>(
            $"/api/v1/inventory/stock-options?locationId={seed.LocationA}&skuId={seed.SkuId}&entryMode=Pieces");

        Assert.Equal(HttpStatusCode.Created, receipt.StatusCode);
        Assert.NotNull(options);
        var option = Assert.Single(options!);
        Assert.Equal(expiry, option.ExpiryDate);
        Assert.Equal(4, option.PieceQuantity);
    }

    [Fact]
    public async Task CLevel_CanReadButCannotWriteInventory()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.CLevel, LenseePermissions.InventoryRead);

        var read = await client.GetAsync("/api/v1/inventory/locations");
        var write = await client.PostAsJsonAsync("/api/v1/inventory/receipts", new { locationId = seed.LocationA, skuId = seed.SkuId, packQuantity = 1 });

        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
    }

    [Fact]
    public async Task OnlyPrimaryAdminCanCreateWarehouseLocations()
    {
        await _factory.SeedAsync();
        var primaryAdminId = Guid.NewGuid();
        var secondaryAdminId = Guid.NewGuid();
        using (var scope = _factory.Services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            identity.Users.AddRange(
                new User { Id = primaryAdminId, Username = "primary", FullName = "Primary Admin", PasswordHash = "hash", Role = LenseeRoles.Admin, IsPrimaryAdmin = true, IsActive = true, CreatedAt = DateTime.UtcNow },
                new User { Id = secondaryAdminId, Username = "secondary", FullName = "Secondary Admin", PasswordHash = "hash", Role = LenseeRoles.Admin, IsActive = true, CreatedAt = DateTime.UtcNow });
            await identity.SaveChangesAsync();
        }

        using var secondary = _factory.CreateClient();
        secondary.AuthorizeAs(LenseeRoles.Admin, secondaryAdminId, LenseePermissions.UsersWrite);
        var denied = await secondary.PostAsJsonAsync("/api/v1/inventory/locations", new { name = "Sub Annex", locationType = "SubWarehouse" });

        using var primary = _factory.CreateClient();
        primary.AuthorizeAs(LenseeRoles.Admin, primaryAdminId, LenseePermissions.UsersWrite);
        var created = await primary.PostAsJsonAsync("/api/v1/inventory/locations", new { name = "Sub Annex", locationType = "SubWarehouse" });
        var duplicate = await primary.PostAsJsonAsync("/api/v1/inventory/locations", new { name = "sub annex", locationType = "SubWarehouse" });
        var retail = await primary.PostAsJsonAsync("/api/v1/inventory/locations", new { name = "Retail Annex", locationType = "Retail" });
        var online = await primary.PostAsJsonAsync("/api/v1/inventory/locations", new { name = "Online Annex", locationType = "Online" });
        var secondMain = await primary.PostAsJsonAsync("/api/v1/inventory/locations", new { name = "Second Main", locationType = "MainWarehouse" });

        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, secondMain.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, retail.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, online.StatusCode);
    }

    [Fact]
    public async Task OnlineLocation_ReturnsDerivedAvailablePieces()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        await PostReceiptAsync(client, new
        {
            locationId = seed.LocationB,
            skuId = seed.SkuId,
            packQuantity = 7
        });
        var balances = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.LocationB}");

        Assert.Contains(balances!.Items, balance => balance.LocationId == seed.LocationB && balance.AvailablePacks == 7 && balance.AvailablePieces == 14);
    }

    [Fact]
    public async Task IncludeZeroStock_ShowsActiveSkusWithoutStockBalance()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead);

        var normal = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.LocationA}");
        var withZero = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.LocationA}&includeZeroStock=true");

        Assert.Empty(normal!.Items);
        Assert.Contains(withZero!.Items, balance =>
            balance.LocationId == seed.LocationA &&
            balance.SkuId == seed.SkuId &&
            balance.AvailablePacks == 0 &&
            balance.AvailablePieces is null);
    }

    [Fact]
    public async Task PieceOnlyStock_AppearsInBalanceListWithoutDoubleCounting()
    {
        await _factory.ResetAsync();
        var seed = await _factory.SeedAsync(withBalance: true);
        using (var scope = _factory.Services.CreateScope())
        {
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            inventory.OpenedPieceLots.AddRange(
                new OpenedPieceLot { Id = Guid.NewGuid(), LocationId = seed.LocationA, SkuId = seed.SkuId, SourceBatchId = Guid.NewGuid(), OpenedDate = new DateOnly(2026, 12, 12), PieceExpiryDate = new DateOnly(2028, 1, 1), LoosePieceQuantity = 24, CreatedBy = Guid.NewGuid(), CreatedAt = DateTime.UtcNow },
                new OpenedPieceLot { Id = Guid.NewGuid(), LocationId = seed.LocationB, SkuId = seed.SkuId, SourceBatchId = Guid.NewGuid(), OpenedDate = new DateOnly(2026, 12, 12), PieceExpiryDate = new DateOnly(2028, 1, 1), LoosePieceQuantity = 16, CreatedBy = Guid.NewGuid(), CreatedAt = DateTime.UtcNow },
                new OpenedPieceLot { Id = Guid.NewGuid(), LocationId = seed.LocationB, SkuId = seed.SkuId, SourceBatchId = Guid.NewGuid(), OpenedDate = new DateOnly(2026, 12, 12), PieceExpiryDate = new DateOnly(2020, 1, 1), LoosePieceQuantity = 9, CreatedBy = Guid.NewGuid(), CreatedAt = DateTime.UtcNow });
            await inventory.SaveChangesAsync();
        }
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead);
        var first = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>($"/api/v1/inventory/stock-balances?skuId={seed.SkuId}&pageSize=1&page=1");
        var second = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>($"/api/v1/inventory/stock-balances?skuId={seed.SkuId}&pageSize=1&page=2");
        Assert.Equal(2, first!.TotalCount);
        Assert.Equal(2, second!.TotalCount);
        var rows = first.Items.Concat(second.Items).ToList();
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, row => row.LocationId == seed.LocationB && row.AvailablePacks == 0 && row.AvailableLoosePieces == 16);
        Assert.Contains(rows, row => row.LocationId == seed.LocationA && row.AvailableLoosePieces == 24);
    }

    [Fact]
    public async Task StockBalances_FilterByColorBeforePaginationAndCountAcrossLocations()
    {
        await _factory.ResetAsync();
        var seed = await _factory.SeedAsync(withBalance: true);
        Guid transparentSkuId;
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var source = await catalog.Skus.Include(sku => sku.Product).FirstAsync(sku => sku.Id == seed.SkuId);
            source.ColorName = $"Hazel-{seed.SkuId:N}";
            transparentSkuId = Guid.NewGuid();
            catalog.Skus.Add(new Sku
            {
                Id = transparentSkuId,
                ProductId = source.ProductId,
                SkuCode = $"LEN-TRANSPARENT-{transparentSkuId:N}",
                ColorName = null,
                IsActive = true
            });
            await catalog.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead);
        var hazel = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>(
            $"/api/v1/inventory/stock-balances?skuId={seed.SkuId}&colorName=Hazel-{seed.SkuId:N}&includeZeroStock=true&page=1&pageSize=1");
        var transparent = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>(
            "/api/v1/inventory/stock-balances?colorName=__transparent__&includeZeroStock=true");

        Assert.NotNull(hazel);
        Assert.Equal(2, hazel!.TotalCount);
        Assert.Single(hazel.Items);
        Assert.All(hazel.Items, item => Assert.Equal(seed.SkuId, item.SkuId));
        Assert.NotNull(transparent);
        Assert.Contains(transparent!.Items, item => item.SkuId == transparentSkuId);
    }

    [Fact]
    public async Task StockBalances_FilterByProductBeforePaginationIncludingZeroStock()
    {
        await _factory.ResetAsync();
        var matching = await _factory.SeedAsync(withBalance: true);
        var other = await _factory.SeedAsync(withBalance: true);
        using var scope = _factory.Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var productId = await catalog.Skus.Where(sku => sku.Id == matching.SkuId)
            .Select(sku => sku.ProductId).SingleAsync();

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead);
        var filter = $"/api/v1/inventory/stock-balances?productId={productId}";
        var stocked = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>(filter);
        var zeroStock = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>(
            $"{filter}&includeZeroStock=true&pageSize=1&page=2");
        var differentSku = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>(
            $"{filter}&skuId={other.SkuId}");

        Assert.Equal(matching.SkuId, Assert.Single(stocked!.Items).SkuId);
        Assert.Equal(4, zeroStock!.TotalCount);
        Assert.Equal(matching.SkuId, Assert.Single(zeroStock.Items).SkuId);
        Assert.Equal(0, differentSku!.TotalCount);
    }

    [Fact]
    public async Task ProductTotals_ReturnsExpandableValidityBreakdown()
    {
        var seed = await _factory.SeedProductTotalRatesAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead);

        var rows = await client.GetFromJsonAsync<IReadOnlyList<ProductCategoryTotalContract>>($"/api/v1/inventory/product-totals?locationId={seed.LocationA}");
        var otherLocationRows = await client.GetFromJsonAsync<IReadOnlyList<ProductCategoryTotalContract>>($"/api/v1/inventory/product-totals?locationId={seed.LocationB}");
        using var clerk = _factory.CreateClient();
        clerk.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.LocationA, LenseePermissions.InventoryRead);
        var forbidden = await clerk.GetAsync($"/api/v1/inventory/product-totals?locationId={seed.LocationB}");

        Assert.NotNull(rows);
        var category = Assert.Single(rows!);
        Assert.Contains("Lenses", category.CategoryName, StringComparison.Ordinal);
        Assert.Equal(2, category.ProductCount);
        Assert.Equal(3, category.SkuCount);
        Assert.Equal(11, category.TotalPacks);
        Assert.Equal(22, category.TotalPieces);

        var monthly = Assert.Single(category.Products, row => row.ProductName.Contains("3 Months", StringComparison.Ordinal));
        Assert.Equal(2, monthly.SkuCount);
        Assert.Equal(8, monthly.TotalPacks);
        Assert.Equal(16, monthly.TotalPieces);
        var monthlyRate = Assert.Single(monthly.RateTotals);
        Assert.Equal("3 months", monthlyRate.OpenedExpiryDuration);
        Assert.Equal("3 months", monthlyRate.SealedExpiryDuration);
        Assert.Equal("Monthly", monthlyRate.OpenedExpiryRate);
        Assert.Equal(2, monthlyRate.SkuCount);
        Assert.Equal(8, monthlyRate.TotalPacks);
        Assert.Equal(16, monthlyRate.TotalPieces);

        var daily = Assert.Single(category.Products, row => row.ProductName.Contains("1 Day", StringComparison.Ordinal));
        var dailyRate = Assert.Single(daily.RateTotals);
        Assert.Equal("Daily", dailyRate.OpenedExpiryRate);
        Assert.Equal(3, daily.TotalPacks);
        Assert.Equal(6, daily.TotalPieces);

        Assert.Empty(otherLocationRows!);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task WarehouseClerk_ReadsOnlyAssignedLocation()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.LocationA, LenseePermissions.InventoryRead);

        var ownLocations = await client.GetFromJsonAsync<IReadOnlyList<LocationContract>>("/api/v1/inventory/locations");
        var otherLocation = await client.GetAsync($"/api/v1/inventory/stock-balances?locationId={seed.LocationB}");

        Assert.Single(ownLocations!);
        Assert.Equal(seed.LocationA, ownLocations![0].Id);
        Assert.Equal(HttpStatusCode.Forbidden, otherLocation.StatusCode);
    }

    [Fact]
    public async Task Accountant_CannotReadInventory()
    {
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Accountant, LenseePermissions.PaymentsRead);

        var response = await client.GetAsync("/api/v1/inventory/locations");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AdminCanEditTargetQuantity_ButNonAdminCannot()
    {
        var seed = await _factory.SeedAsync(withBalance: true);
        using var admin = _factory.CreateClient();
        admin.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);
        using var clerk = _factory.CreateClient();
        clerk.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.LocationA, LenseePermissions.InventoryRead);

        var adminResponse = await admin.PutAsJsonAsync($"/api/v1/inventory/stock-balances/{seed.LocationA}/{seed.SkuId}/target", new { targetPacks = 10 });
        var clerkResponse = await clerk.PutAsJsonAsync($"/api/v1/inventory/stock-balances/{seed.LocationA}/{seed.SkuId}/target", new { targetPacks = 11 });

        Assert.Equal(HttpStatusCode.NoContent, adminResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, clerkResponse.StatusCode);
    }

    [Fact]
    public async Task Receipt_RejectsMissingAndInvalidPayloadFields()
    {
        await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        var response = await PostReceiptAsync(client, new
        {
            locationId = Guid.Empty,
            skuId = Guid.Empty,
            packQuantity = 0,
            lotNumber = new string('A', 101)
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("LocationId", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Receipt_RequiresAndDurablyReplaysIdempotencyKey()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);
        var payload = new { locationId = seed.LocationA, skuId = seed.SkuId, packQuantity = 3, lotNumber = "replay-1" };

        var missing = await client.PostAsJsonAsync("/api/v1/inventory/receipts", payload);
        var key = Guid.NewGuid();
        var first = await PostReceiptAsync(client, payload, key);
        var replay = await PostReceiptAsync(client, payload, key);
        var changed = await PostReceiptAsync(client, new { locationId = seed.LocationA, skuId = seed.SkuId, packQuantity = 4, lotNumber = "replay-1" }, key);
        var balances = await client.GetFromJsonAsync<PagedContract<StockBalanceContract>>($"/api/v1/inventory/stock-balances?locationId={seed.LocationA}");

        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
        Assert.Contains(balances!.Items, value => value.LocationId == seed.LocationA && value.SkuId == seed.SkuId && value.AvailablePacks == 3);
    }

    [Fact]
    public async Task Receipt_PiecesStayLooseAndReplayWithoutDuplicatingStock()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);
        var key = Guid.NewGuid();
        var payload = new { locationId = seed.LocationA, skuId = seed.SkuId, packQuantity = 0, entryMode = "Pieces", pieceQuantity = 5, lotNumber = "loose-receipt" };

        var first = await PostReceiptAsync(client, payload, key);
        var replay = await PostReceiptAsync(client, payload, key);
        using var scope = _factory.Services.CreateScope();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var lots = await inventory.OpenedPieceLots.Where(lot => lot.LocationId == seed.LocationA && lot.SkuId == seed.SkuId).ToListAsync();

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Contains(lots, lot => lot.LoosePieceQuantity == 5);
        Assert.Single(lots);
    }

    [Fact]
    public async Task Receipt_ReplaysCompletedCommandAfterReferencedRecordsBecomeInactive()
    {
        var seed = await _factory.SeedAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);
        var key = Guid.NewGuid();
        var payload = new { locationId = seed.LocationA, skuId = seed.SkuId, packQuantity = 3, lotNumber = "inactive-replay" };

        var first = await PostReceiptAsync(client, payload, key);
        var firstBody = await first.Content.ReadFromJsonAsync<InventoryReceiptContract>();
        await _factory.DeactivateSeedAsync(seed.LocationA, seed.SkuId);
        var replay = await PostReceiptAsync(client, payload, key);
        var replayBody = await replay.Content.ReadFromJsonAsync<InventoryReceiptContract>();
        var changed = await PostReceiptAsync(client, new { locationId = seed.LocationA, skuId = seed.SkuId, packQuantity = 4, lotNumber = "inactive-replay" }, key);

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(firstBody, replayBody);
        Assert.Equal(HttpStatusCode.Conflict, changed.StatusCode);
    }

    [Fact]
    public async Task Receipt_RejectsInactiveLocationAndSku()
    {
        var seed = await _factory.SeedAsync();
        await _factory.DeactivateSeedAsync(seed.LocationA, seed.SkuId);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        var response = await PostReceiptAsync(client, new
        {
            locationId = seed.LocationA,
            skuId = seed.SkuId,
            packQuantity = 1
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("LocationId", await response.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> PostReceiptAsync(HttpClient client, object body, Guid? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/inventory/receipts")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.TryAddWithoutValidation("Idempotency-Key", (idempotencyKey ?? Guid.NewGuid()).ToString());
        return client.SendAsync(request);
    }

    [Fact]
    public async Task TargetQuantity_RejectsNegativePacks()
    {
        var seed = await _factory.SeedAsync(withBalance: true);
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        var response = await client.PutAsJsonAsync($"/api/v1/inventory/stock-balances/{seed.LocationA}/{seed.SkuId}/target", new { targetPacks = -1 });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GenericStockTransactionPost_IsNotExposed()
    {
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead, LenseePermissions.InventoryWrite);

        var response = await client.PostAsJsonAsync("/api/v1/inventory/transactions", new { });

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task BatchExpiryGroups_CombineSkuPacksAndLoosePiecesWithoutMixingLocations()
    {
        var seed = await _factory.SeedAsync();
        var secondSkuId = Guid.NewGuid();
        var expiry = new DateOnly(2028, 6, 1);
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var productId = (await catalog.Skus.SingleAsync(sku => sku.Id == seed.SkuId)).ProductId;
            catalog.Skus.Add(new Sku { Id = secondSkuId, ProductId = productId, SkuCode = $"SECOND-{secondSkuId:N}", ColorName = "Blue", IsActive = true });
            var sourceBatchId = Guid.NewGuid();
            inventory.InventoryBatches.AddRange(
                new InventoryBatch { Id = sourceBatchId, LocationId = seed.LocationA, SkuId = seed.SkuId, LotNumber = "A", ExpiryDate = expiry, Quantity = 3, CreatedAt = DateTime.UtcNow },
                new InventoryBatch { Id = Guid.NewGuid(), LocationId = seed.LocationA, SkuId = secondSkuId, LotNumber = "B", ExpiryDate = expiry, Quantity = 2, CreatedAt = DateTime.UtcNow },
                new InventoryBatch { Id = Guid.NewGuid(), LocationId = seed.LocationB, SkuId = seed.SkuId, LotNumber = "C", ExpiryDate = expiry, Quantity = 4, CreatedAt = DateTime.UtcNow },
                new InventoryBatch { Id = Guid.NewGuid(), LocationId = seed.LocationA, SkuId = seed.SkuId, LotNumber = null, ExpiryDate = expiry.AddDays(1), Quantity = 0, CreatedAt = DateTime.UtcNow });
            inventory.OpenedPieceLots.Add(new OpenedPieceLot
            {
                Id = Guid.NewGuid(),
                LocationId = seed.LocationA,
                SkuId = seed.SkuId,
                SourceBatchId = sourceBatchId,
                LotNumber = null,
                PieceExpiryDate = expiry,
                OpenedDate = expiry.AddDays(-10),
                LoosePieceQuantity = 5,
                CreatedBy = Guid.NewGuid(),
                CreatedAt = DateTime.UtcNow
            });
            await catalog.SaveChangesAsync();
            await inventory.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.InventoryRead);
        var result = await client.GetFromJsonAsync<PagedContract<BatchExpiryGroupContract>>(
            $"/api/v1/inventory/batch-expiry-groups?locationId={seed.LocationA}&pageSize=1");
        Assert.NotNull(result);
        Assert.Equal(1, result!.TotalCount);
        var group = Assert.Single(result.Items);
        Assert.Equal(5, group.PackQuantity);
        Assert.Equal(5, group.LoosePieceQuantity);
        Assert.Equal(15, group.TotalPieces);
        Assert.Equal(2, group.Skus.Count);
        Assert.Contains(group.Skus.SelectMany(sku => sku.Entries), entry => entry.StockUnit == "Piece" && entry.LotNumber is null);
        Assert.Contains(group.Skus.SelectMany(sku => sku.Entries), entry => entry.StockUnit == "Pack" && entry.PackQuantity == 3 && entry.AvailablePackQuantity == 3);
        Assert.Contains(group.Skus.SelectMany(sku => sku.Entries), entry => entry.StockUnit == "Piece" && entry.LoosePieceQuantity == 5 && entry.AvailablePieceQuantity == 5);

        var blue = await client.GetFromJsonAsync<PagedContract<BatchExpiryGroupContract>>(
            $"/api/v1/inventory/batch-expiry-groups?locationId={seed.LocationA}&colorName=Blue");
        Assert.Equal(2, Assert.Single(blue!.Items).PackQuantity);
        var empty = await client.GetFromJsonAsync<PagedContract<BatchExpiryGroupContract>>(
            $"/api/v1/inventory/batch-expiry-groups?locationId={seed.LocationA}&includeEmpty=true&pageSize=1&page=2");
        Assert.Equal(2, empty!.TotalCount);
        Assert.Single(empty.Items);

        using var clerk = _factory.CreateClient();
        clerk.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.LocationA, LenseePermissions.InventoryRead);
        var scoped = await clerk.GetFromJsonAsync<PagedContract<BatchExpiryGroupContract>>("/api/v1/inventory/batch-expiry-groups");
        Assert.Equal(1, scoped!.TotalCount);
        Assert.Equal(seed.LocationA, Assert.Single(scoped.Items).LocationId);
        var forbidden = await clerk.GetAsync($"/api/v1/inventory/batch-expiry-groups?locationId={seed.LocationB}");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }
}

public sealed class InventoryEndpointFactory : WebApplicationFactory<Program>
{
    private readonly string _databaseName = $"inventory-contracts-{Guid.NewGuid()}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(configuration =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=lensee_inventory_contract_tests;Username=test;Password=test",
                ["Jwt:Secret"] = "InventoryContractTestsNeedASecret123!",
                ["Jwt:Issuer"] = "Lensee",
                ["Jwt:Audience"] = "Lensee.App"
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<CatalogDbContext>>();
            services.RemoveAll<DbContextOptions<IdentityDbContext>>();
            services.RemoveAll<DbContextOptions<InventoryDbContext>>();
            services.RemoveAll<DbContextOptions<OperationsDbContext>>();
            services.RemoveAll<IAuditLogWriter>();
            services.AddDbContext<CatalogDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<IdentityDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<InventoryDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<OperationsDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddSingleton<IAuditLogWriter, NoOpAuditLogWriter>();

            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthHandler.TestScheme;
                options.DefaultChallengeScheme = TestAuthHandler.TestScheme;
                options.DefaultForbidScheme = TestAuthHandler.TestScheme;
            }).AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.TestScheme, _ => { });
        });
    }

    public async Task<InventorySeed> SeedAsync(bool withBalance = false)
    {
        using var scope = Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var locationA = Guid.NewGuid();
        var locationB = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var brandId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var skuId = Guid.NewGuid();

        inventory.Locations.AddRange(
            new Location { Id = locationA, Name = $"Roxy {locationA:N}", LocationType = "MainWarehouse", IsActive = true },
            new Location { Id = locationB, Name = $"Online {locationB:N}", LocationType = "Online", IsActive = true });
        catalog.Categories.Add(new Category { Id = categoryId, Name = $"Lenses {categoryId:N}" });
        catalog.Brands.Add(new Brand { Id = brandId, Name = $"Lansee {brandId:N}" });
        catalog.Products.Add(new Product
        {
            Id = productId,
            CategoryId = categoryId,
            BrandId = brandId,
            Name = $"Monthly Lens {productId:N}",
            ProductType = "Lens",
            ExpiryType = "Batch",
            OpenedExpiryDuration = "6 months",
            PiecesPerPack = 2,
            SellMode = "Both",
            ClinicalParams = "{}",
            ExtendedAttributes = "{}",
            IsActive = true,
            CreatedAt = DateTime.UtcNow
        });
        catalog.Skus.Add(new Sku { Id = skuId, ProductId = productId, SkuCode = $"LEN-{skuId:N}", ColorName = "Hazel", IsActive = true });
        if (withBalance)
        {
            inventory.StockBalances.Add(new StockBalance
            {
                Id = Guid.NewGuid(),
                LocationId = locationA,
                SkuId = skuId,
                AvailableQty = 2,
                LastUpdated = DateTime.UtcNow
            });
        }

        await catalog.SaveChangesAsync();
        await inventory.SaveChangesAsync();
        return new InventorySeed(locationA, locationB, skuId);
    }

    public async Task ResetAsync()
    {
        using var scope = Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        await catalog.Database.EnsureDeletedAsync();
    }

    public async Task DeactivateSeedAsync(Guid locationId, Guid skuId)
    {
        using var scope = Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var location = await inventory.Locations.FindAsync(locationId);
        var sku = await catalog.Skus.FindAsync(skuId);
        location!.IsActive = false;
        sku!.IsActive = false;
        await catalog.SaveChangesAsync();
        await inventory.SaveChangesAsync();
    }

    public async Task<InventorySeed> SeedProductTotalRatesAsync()
    {
        using var scope = Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var locationA = Guid.NewGuid();
        var locationB = Guid.NewGuid();
        var categoryId = Guid.NewGuid();
        var brandId = Guid.NewGuid();
        var monthlyProductId = Guid.NewGuid();
        var dailyProductId = Guid.NewGuid();
        var monthlySkuA = Guid.NewGuid();
        var monthlySkuB = Guid.NewGuid();
        var dailySku = Guid.NewGuid();

        inventory.Locations.AddRange(
            new Location { Id = locationA, Name = $"Roxy {locationA:N}", LocationType = "Online", IsActive = true },
            new Location { Id = locationB, Name = $"Other {locationB:N}", LocationType = "Online", IsActive = true });
        catalog.Categories.Add(new Category { Id = categoryId, Name = $"Lenses {categoryId:N}" });
        catalog.Brands.Add(new Brand { Id = brandId, Name = $"Clear Vision {brandId:N}" });
        catalog.Products.AddRange(
            new Product
            {
                Id = monthlyProductId,
                CategoryId = categoryId,
                BrandId = brandId,
                Name = $"Clear Vision Colored Lens Pack - 3 Months {monthlyProductId:N}",
                ProductType = "Lens",
                ExpiryType = "Batch",
                OpenedExpiryDuration = "3 months",
                SealedExpiryDuration = "3 months",
                OpenedExpiryRate = "Monthly",
                PiecesPerPack = 2,
                SellMode = "SinglePiece",
                ClinicalParams = "{}",
                ExtendedAttributes = "{}",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            },
            new Product
            {
                Id = dailyProductId,
                CategoryId = categoryId,
                BrandId = brandId,
                Name = $"Clear Vision Colored Lens Pack - 1 Day {dailyProductId:N}",
                ProductType = "Lens",
                ExpiryType = "Batch",
                OpenedExpiryDuration = "1 day",
                SealedExpiryDuration = "1 day",
                OpenedExpiryRate = "Daily",
                PiecesPerPack = 2,
                SellMode = "SinglePiece",
                ClinicalParams = "{}",
                ExtendedAttributes = "{}",
                IsActive = true,
                CreatedAt = DateTime.UtcNow
            });
        catalog.Skus.AddRange(
            new Sku { Id = monthlySkuA, ProductId = monthlyProductId, SkuCode = $"CM3-A-{monthlySkuA:N}", ColorName = "Blue", IsActive = true },
            new Sku { Id = monthlySkuB, ProductId = monthlyProductId, SkuCode = $"CM3-B-{monthlySkuB:N}", ColorName = "Hazel", IsActive = true },
            new Sku { Id = dailySku, ProductId = dailyProductId, SkuCode = $"CD1-{dailySku:N}", ColorName = "Gray", IsActive = true });
        inventory.StockBalances.AddRange(
            new StockBalance { Id = Guid.NewGuid(), LocationId = locationA, SkuId = monthlySkuA, AvailableQty = 5, LastUpdated = DateTime.UtcNow },
            new StockBalance { Id = Guid.NewGuid(), LocationId = locationA, SkuId = monthlySkuB, AvailableQty = 3, LastUpdated = DateTime.UtcNow },
            new StockBalance { Id = Guid.NewGuid(), LocationId = locationA, SkuId = dailySku, AvailableQty = 3, LastUpdated = DateTime.UtcNow });

        await catalog.SaveChangesAsync();
        await inventory.SaveChangesAsync();
        return new InventorySeed(locationA, locationB, monthlySkuA);
    }
}

internal sealed class NoOpAuditLogWriter : IAuditLogWriter
{
    public Task WriteAsync(string entityType, Guid entityId, string action, object? changedFields = null, int? stockDeltaApplied = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task WriteSystemAsync(string actorName, string entityType, Guid entityId, string action, object? changedFields = null, int? stockDeltaApplied = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task WriteForUserAsync(Guid actorUserId, string actorName, string entityType, Guid entityId, string action, object? changedFields = null, int? stockDeltaApplied = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
}

public sealed record InventorySeed(Guid LocationA, Guid LocationB, Guid SkuId);
public sealed record StockOptionContract(Guid LocationId, Guid SkuId, string? LotNumber, DateOnly? ExpiryDate, int PackQuantity, int? PieceQuantity, int LoosePieceQuantity, string Label);

public sealed record LocationContract(Guid Id, string Name, string LocationType, bool IsActive);

public sealed record StockBalanceContract(Guid LocationId, string LocationType, Guid SkuId, int AvailablePacks, int? AvailablePieces, int AvailableLoosePieces = 0, int HeldLoosePieces = 0);

public sealed record InventoryReceiptContract(Guid BatchId, Guid LocationId, Guid SkuId, int BatchPackQuantity);
public sealed record BatchExpiryEntryContract(string StockUnit, string? LotNumber, int PackQuantity, int LoosePieceQuantity, int AvailablePackQuantity, int AvailablePieceQuantity);
public sealed record BatchExpirySkuContract(Guid SkuId, IReadOnlyList<BatchExpiryEntryContract> Entries);
public sealed record BatchExpiryGroupContract(Guid LocationId, int PackQuantity, int LoosePieceQuantity, long? TotalPieces, IReadOnlyList<BatchExpirySkuContract> Skus);

public sealed record ProductCategoryTotalContract(Guid CategoryId, string CategoryName, int ProductCount, int SkuCount, int TotalPacks, int? TotalPieces, IReadOnlyList<ProductTotalContract> Products);
public sealed record ProductTotalContract(Guid ProductId, string ProductName, int SkuCount, int TotalPacks, int? TotalPieces, IReadOnlyList<ProductRateTotalContract> RateTotals);

public sealed record ProductRateTotalContract(string? OpenedExpiryDuration, string? SealedExpiryDuration, string? OpenedExpiryRate, int SkuCount, int TotalPacks, int? TotalPieces);
