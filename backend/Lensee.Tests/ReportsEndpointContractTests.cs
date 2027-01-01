using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.IO.Compression;
using System.Text;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.CRM.Data;
using Lensee.Modules.Identity.Data;
using Lensee.Modules.Inventory.Data;
using Lensee.Modules.Operations.Data;
using Lensee.Modules.Payments.Data;
using Lensee.Modules.Reporting.Application;
using Lensee.Modules.Reporting.Data;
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

public sealed class ReportsEndpointContractTests : IClassFixture<ReportsEndpointFactory>
{
    private readonly ReportsEndpointFactory _factory;

    public ReportsEndpointContractTests(ReportsEndpointFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task ExportLog_RejectsUnsupportedReportType()
    {
        await _factory.ResetAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead);

        var response = await client.PostAsJsonAsync("/api/v1/reports/exports", new
        {
            reportType = "custom-script",
            generatedUrl = "demo://reports/custom-script"
        });
        var count = await _factory.CountExportLogsAsync();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, count);
    }

    [Fact]
    public async Task ExportLog_WritesCleanAuditAndCanNavigateToExistingExport()
    {
        await _factory.ResetAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            identity.AuditLogs.RemoveRange(identity.AuditLogs);
            await identity.SaveChangesAsync();
        }
        var userId = Guid.NewGuid();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, userId, LenseePermissions.ReportsRead, LenseePermissions.AuditRead);

        var createdResponse = await client.PostAsJsonAsync("/api/v1/reports/exports", new
        {
            reportType = "stock.csv",
            generatedUrl = "demo://reports/stock.csv"
        });
        var created = await createdResponse.Content.ReadFromJsonAsync<JsonElement>();
        var exportId = created.GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.Created, createdResponse.StatusCode);
        using (var scope = _factory.Services.CreateScope())
        {
            var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            var audit = await identity.AuditLogs.SingleAsync(value => value.EntityType == "Export");
            Assert.Equal(exportId, audit.EntityId);
            Assert.Equal("Exported", audit.Action);
            Assert.Contains("stock.csv", audit.ChangedFields);
            Assert.DoesNotContain("REF-", audit.ChangedFields);
        }

        var historyResponse = await client.GetAsync("/api/v1/audit?page=1&pageSize=25&entityType=Export");
        var history = await historyResponse.Content.ReadFromJsonAsync<JsonElement>();
        var auditId = history.GetProperty("items")[0].GetProperty("id").GetGuid();
        Assert.True(history.GetProperty("items")[0].GetProperty("canOpenRecord").GetBoolean());
        using var navigation = await client.GetAsync($"/api/v1/audit/{auditId}/navigation-reference");
        Assert.Equal(HttpStatusCode.OK, navigation.StatusCode);
    }

    [Fact]
    public async Task Catalog_IsAuthorizedAndDeclaresBilingualTypedExports()
    {
        using var anonymous = _factory.CreateClient();
        using var denied = await anonymous.GetAsync("/api/v1/reports/catalog");
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead);
        using var response = await client.GetAsync("/api/v1/reports/catalog");
        await using var content = await response.Content.ReadAsStreamAsync();
        using var payload = await JsonDocument.ParseAsync(content);
        var stock = payload.RootElement.EnumerateArray().Single(item => item.GetProperty("key").GetString() == "stock");
        var recalls = payload.RootElement.EnumerateArray().Single(item => item.GetProperty("key").GetString() == "merchant-expiry-recalls");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(stock.GetProperty("formats").EnumerateArray(), value => value.GetString() == "xlsx");
        Assert.Contains(stock.GetProperty("languages").EnumerateArray(), value => value.GetString() == "bi");
        Assert.Contains(recalls.GetProperty("formats").EnumerateArray(), value => value.GetString() == "pdf");
        Assert.Contains(recalls.GetProperty("formats").EnumerateArray(), value => value.GetString() == "xlsx");
        Assert.Contains(recalls.GetProperty("formats").EnumerateArray(), value => value.GetString() == "csv");
    }

    [Theory]
    [InlineData(LenseeRoles.Admin, true)]
    [InlineData(LenseeRoles.CLevel, true)]
    [InlineData(LenseeRoles.ERPAdmin, false)]
    [InlineData(LenseeRoles.Accountant, false)]
    [InlineData(LenseeRoles.WarehouseClerk, false)]
    public async Task Catalog_FinancialSummaryRequiresExecutiveRole(string role, bool expectedVisible)
    {
        using var client = _factory.CreateClient();
        var permissions = expectedVisible
            ? new[] { LenseePermissions.ReportsRead, LenseePermissions.ExecutiveSummaryRead }
            : [LenseePermissions.ReportsRead];
        client.AuthorizeAs(role, permissions);

        using var response = await client.GetAsync("/api/v1/reports/catalog");
        response.EnsureSuccessStatusCode();
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var visible = payload.RootElement.EnumerateArray()
            .Any(item => item.GetProperty("key").GetString() == "financial-summary");

        Assert.Equal(expectedVisible, visible);
    }

    [Theory]
    [InlineData(LenseeRoles.ERPAdmin)]
    [InlineData(LenseeRoles.Accountant)]
    [InlineData(LenseeRoles.WarehouseClerk)]
    public async Task FinancialSummaryExport_RejectsRolesWithoutExecutiveAccess(string role)
    {
        using var client = _factory.CreateClient();
        client.AuthorizeAs(role, LenseePermissions.ReportsRead);

        using var response = await client.GetAsync("/api/v1/reports/financial-summary/export?format=pdf&language=en");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task FinancialSummaryExport_UsesFixedKeyWithoutQueryParameter()
    {
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead, LenseePermissions.ExecutiveSummaryRead);

        using var response = await client.GetAsync("/api/v1/reports/financial-summary/export?format=csv&language=en");
        using var queryOverride = await client.GetAsync("/api/v1/reports/financial-summary/export?format=csv&language=en&key=operations");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, queryOverride.StatusCode);
        Assert.Contains("format", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("format", await queryOverride.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MerchantExpiryRecallReport_IncludesSiblingSkuHistoryAndPrioritizesNoStockStatus()
    {
        await _factory.ResetAsync();
        var seed = await _factory.SeedPrintableDocumentsAsync();
        var expiry = new DateOnly(2028, 6, 1);
        Guid existingSkuId;
        Guid siblingSkuId;
        using (var scope = _factory.Services.CreateScope())
        {
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            existingSkuId = operations.OperationLines.Single(line => line.OperationId == seed.OperationId).SkuId;
            var productId = catalog.Skus.Single(sku => sku.Id == existingSkuId).ProductId;
            siblingSkuId = Guid.NewGuid();
            var noHistorySkuId = Guid.NewGuid();
            catalog.Skus.Add(new Sku { Id = siblingSkuId, ProductId = productId, SkuCode = "SIBLING-SKU", IsActive = true });
            catalog.Skus.Add(new Sku { Id = noHistorySkuId, ProductId = productId, SkuCode = "NO-HISTORY-SKU", IsActive = true });
            var saleId = Guid.NewGuid();
            operations.OperationLogs.Add(new OperationLog
            {
                Id = saleId,
                OperationNumber = "OP-RECALLED-SKU-SALE",
                OperationType = "WholesaleSale",
                Status = "Completed",
                ClientId = seed.MerchantId,
                ClientName = "Prototype Optical Center",
                CreatedBy = Guid.NewGuid(),
                CreatedAt = new DateTime(2026, 8, 5),
                ConfirmedAt = new DateTime(2026, 8, 5)
            });
            operations.OperationLines.Add(new OperationLine
            {
                Id = Guid.NewGuid(),
                OperationId = saleId,
                SkuId = existingSkuId,
                ProductNameSnapshot = "Horizon Clear -0.75",
                SkuCodeSnapshot = "CLR-HZ-075",
                Section = "Main",
                Quantity = 1,
                EntryMode = "Packs",
                PiecesPerPackSnapshot = 10,
                LotNumber = "RECALLED-LOT",
                ExpiryDate = expiry
            });
            var returnId = Guid.NewGuid();
            operations.OperationLogs.Add(new OperationLog
            {
                Id = returnId,
                OperationNumber = "OP-SIBLING-SALE-RETURN",
                OperationType = "Return",
                Status = "Confirmed",
                ClientId = seed.MerchantId,
                ClientName = "Prototype Optical Center",
                CreatedBy = Guid.NewGuid(),
                CreatedAt = new DateTime(2026, 8, 6),
                ConfirmedAt = new DateTime(2026, 8, 6)
            });
            operations.OperationLines.Add(new OperationLine
            {
                Id = Guid.NewGuid(),
                OperationId = returnId,
                SkuId = siblingSkuId,
                ProductNameSnapshot = "Horizon Clear -0.75",
                SkuCodeSnapshot = "SIBLING-SKU",
                Section = "Main",
                Quantity = 8,
                EntryMode = "Pieces",
                LotNumber = "SIBLING-LOT",
                ExpiryDate = expiry
            });
            operations.MerchantExpiryRecalls.AddRange(
                new MerchantExpiryRecall
                {
                    Id = Guid.NewGuid(),
                    MerchantId = seed.MerchantId,
                    SkuId = existingSkuId,
                    LotNumber = "LEGACY-A",
                    ExpiryDate = expiry,
                    Status = "Completed",
                    SoldQuantity = 1,
                    ReturnedQuantity = 1,
                    ResolutionNote = "Legacy resolution A",
                    NoStockApprovalNote = "Legacy approval A",
                    CreatedAt = new DateTime(2026, 8, 1),
                    UpdatedAt = new DateTime(2026, 8, 2)
                },
                new MerchantExpiryRecall
                {
                    Id = Guid.NewGuid(),
                    MerchantId = seed.MerchantId,
                    SkuId = noHistorySkuId,
                    LotNumber = "NO-HISTORY-LOT",
                    ExpiryDate = expiry,
                    Status = "NoStock",
                    SoldQuantity = 0,
                    ReturnedQuantity = 0,
                    ResolutionNote = "Legacy resolution B",
                    NoStockApprovalNote = "Legacy approval B",
                    CreatedAt = new DateTime(2026, 8, 1),
                    UpdatedAt = new DateTime(2026, 8, 3)
                });
            await catalog.SaveChangesAsync();
            await operations.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead);
        using var response = await client.GetAsync("/api/v1/reports/merchant-expiry-recalls");
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        var row = payload.GetProperty("items").EnumerateArray().Single();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("NoStock", row.GetProperty("status").GetString());
        Assert.Contains(row.GetProperty("skus").EnumerateArray(), sku => sku.GetProperty("skuId").GetGuid() == siblingSkuId &&
            sku.GetProperty("returnedPhysicalPieces").GetInt32() == 8 && sku.GetProperty("remainingPhysicalPieces").GetInt32() == 0);
        Assert.Equal(10, row.GetProperty("soldPhysicalPieces").GetInt32());
        Assert.Equal(8, row.GetProperty("returnedPhysicalPieces").GetInt32());
        Assert.Equal(2, row.GetProperty("remainingPhysicalPieces").GetInt32());
        Assert.Contains("Legacy resolution A", row.GetProperty("resolutionNote").GetString());
        Assert.Contains("Legacy resolution B", row.GetProperty("resolutionNote").GetString());
        Assert.Contains("Legacy approval A", row.GetProperty("noStockApprovalNote").GetString());
        Assert.Contains("Legacy approval B", row.GetProperty("noStockApprovalNote").GetString());
    }

    [Fact]
    public async Task ReportingAuthorization_EnforcesPermissionRoleAndLocationScope()
    {
        await _factory.ResetAsync();
        var seed = await _factory.SeedPrintableDocumentsAsync();
        using var client = _factory.CreateClient();

        client.AuthorizeAs(LenseeRoles.Admin);
        using var missingPermission = await client.GetAsync("/api/v1/reports/catalog");
        Assert.Equal(HttpStatusCode.Forbidden, missingPermission.StatusCode);

        client.AuthorizeAs(LenseeRoles.Accountant, LenseePermissions.ReportsRead);
        using var accountantStock = await client.GetAsync("/api/v1/reports/stock/export?format=xlsx&language=en&groupingLevel=product");
        Assert.Equal(HttpStatusCode.Forbidden, accountantStock.StatusCode);

        client.AuthorizeAsAtLocation(LenseeRoles.WarehouseClerk, seed.LocationId, LenseePermissions.ReportsRead);
        using var foreignLocation = await client.GetAsync($"/api/v1/reports/stock/export?format=csv&language=en&groupingLevel=product&locationId={Guid.NewGuid()}");
        using var scopedLocation = await client.GetAsync("/api/v1/reports/stock/export?format=csv&language=en&groupingLevel=product");
        Assert.Equal(HttpStatusCode.Forbidden, foreignLocation.StatusCode);
        Assert.Equal(HttpStatusCode.OK, scopedLocation.StatusCode);
    }

    [Fact]
    public async Task StandardRoutes_ReturnAllMimeTypesServerFilenamesAndProblemDetails()
    {
        await _factory.ResetAsync();
        var seed = await _factory.SeedPrintableDocumentsAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead);

        var expectations = new[]
        {
            (Path: "/api/v1/reports/operations/export?format=pdf&language=bi&groupingLevel=product", Mime: "application/pdf", Extension: ".pdf"),
            (Path: "/api/v1/reports/operations/export?format=xlsx&language=ar&groupingLevel=skuBatch", Mime: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", Extension: ".xlsx"),
            (Path: "/api/v1/reports/operations/export?format=csv&language=en&groupingLevel=sku", Mime: "text/csv", Extension: ".csv"),
            (Path: "/api/v1/reports/merchant-expiry-recalls/export?format=csv&language=en&groupingLevel=productBatch", Mime: "text/csv", Extension: ".csv"),
            (Path: $"/api/v1/documents/supply-landed-cost/{seed.ShipmentId}?format=xlsx&language=bi&groupingLevel=product", Mime: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", Extension: ".xlsx")
        };

        foreach (var expectation in expectations)
        {
            using var response = await client.GetAsync(expectation.Path);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{expectation.Path}: {await response.Content.ReadAsStringAsync()}");
            Assert.Equal(expectation.Mime, response.Content.Headers.ContentType?.MediaType);
            Assert.EndsWith(expectation.Extension, response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.True((await response.Content.ReadAsByteArrayAsync()).Length > 20);
        }

        using var missingGrouping = await client.GetAsync("/api/v1/reports/operations/export?format=pdf&language=en");
        using var badLanguage = await client.GetAsync("/api/v1/reports/operations/export?format=pdf&language=fr&groupingLevel=product");
        using var badFormat = await client.GetAsync($"/api/v1/documents/operation-bill/{seed.OperationId}?format=csv&language=en&groupingLevel=product");
        using var missingKey = await client.GetAsync($"/api/v1/documents/not-a-document/{seed.OperationId}?format=pdf&language=en");
        using var badOperationType = await client.GetAsync("/api/v1/reports/operations/export?format=csv&operationType=Invented&groupingLevel=product");
        using var badSupplyStatus = await client.GetAsync("/api/v1/reports/supply/export?format=xlsx&status=Invented&groupingLevel=product");

        Assert.Equal(HttpStatusCode.BadRequest, missingGrouping.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badLanguage.StatusCode);
        Assert.Equal("application/problem+json", badLanguage.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.BadRequest, badFormat.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missingKey.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badOperationType.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, badSupplyStatus.StatusCode);
    }

    [Fact]
    public async Task PaymentReportDocument_LocalizesSettlementAndWorkflowInArabicAndBilingualExports()
    {
        await _factory.ResetAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead);
        await _factory.SeedPrintableDocumentsAsync();

        var report = await client.GetFromJsonAsync<JsonElement>("/api/v1/reports/payments");
        var payment = report.GetProperty("items").EnumerateArray().First();
        var settlement = payment.GetProperty("settlementStatus").GetString()!;
        var workflow = payment.GetProperty("status").GetString()!;

        using var arabicResponse = await client.GetAsync("/api/v1/reports/payments/export?format=csv&language=ar");
        var arabicCsv = await arabicResponse.Content.ReadAsStringAsync();
        using var bilingualResponse = await client.GetAsync("/api/v1/reports/payments/export?format=csv&language=bi");
        var bilingualCsv = await bilingualResponse.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, arabicResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, bilingualResponse.StatusCode);
        Assert.Contains("\"التسوية\"", arabicCsv);
        Assert.Contains("\"سير العمل\"", arabicCsv);
        Assert.Contains("\"التسوية / Settlement\"", bilingualCsv);
        Assert.Contains("\"سير العمل / Workflow\"", bilingualCsv);
        Assert.Contains($"\"{DocumentTranslations.Arabic(settlement)}\"", arabicCsv);
        Assert.Contains($"\"{DocumentTranslations.Arabic(workflow)}\"", arabicCsv);
        Assert.Contains($"\"{DocumentTranslations.Arabic(settlement)} / {settlement}\"", bilingualCsv);
        Assert.Contains($"\"{DocumentTranslations.Arabic(workflow)} / {workflow}\"", bilingualCsv);
    }

    [Fact]
    public async Task CompleteExport_RejectsOverLimitResultInsteadOfSilentlyTruncating()
    {
        await using var factory = new LimitedReportsEndpointFactory();
        await factory.SeedPrintableDocumentsAsync();
        await factory.SeedPrintableDocumentsAsync();
        using var client = factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead);

        using var response = await client.GetAsync("/api/v1/reports/operations/export?format=xlsx&language=en&groupingLevel=product");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadAsStringAsync();
        Assert.Contains("more than 1 source rows", problem, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ListReports_ReturnCanonicalPagedContract_WhileExportUsesAllFilteredRows()
    {
        await _factory.ResetAsync();
        await _factory.SeedPrintableDocumentsAsync();
        await _factory.SeedPrintableDocumentsAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead);

        using var pageResponse = await client.GetAsync("/api/v1/reports/operations?page=1&pageSize=1");
        await using var pageStream = await pageResponse.Content.ReadAsStreamAsync();
        using var page = await JsonDocument.ParseAsync(pageStream);
        Assert.Equal(HttpStatusCode.OK, pageResponse.StatusCode);
        Assert.Equal(1, page.RootElement.GetProperty("page").GetInt32());
        Assert.Equal(1, page.RootElement.GetProperty("pageSize").GetInt32());
        Assert.True(page.RootElement.GetProperty("totalCount").GetInt32() >= 2);
        Assert.True(page.RootElement.GetProperty("totalPages").GetInt32() >= 2);
        Assert.Single(page.RootElement.GetProperty("items").EnumerateArray());

        using var sorted = await client.GetAsync("/api/v1/reports/operations?page=1&pageSize=1&sortBy=total&sortDirection=asc");
        Assert.Equal(HttpStatusCode.OK, sorted.StatusCode);

        using var invalidSort = await client.GetAsync("/api/v1/reports/operations?sortBy=not-a-field");
        Assert.Equal(HttpStatusCode.BadRequest, invalidSort.StatusCode);

        using var export = await client.GetAsync("/api/v1/reports/operations/export?format=csv&language=en&groupingLevel=sku");
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        var csv = await export.Content.ReadAsStringAsync();
        Assert.True(csv.Split('\n').Length >= 3);

        using var pageOnlyExport = await client.GetAsync("/api/v1/reports/operations/export?format=csv&language=en&groupingLevel=sku&scope=page&page=1&pageSize=1");
        Assert.Equal(HttpStatusCode.OK, pageOnlyExport.StatusCode);
        var pageOnlyCsv = await pageOnlyExport.Content.ReadAsStringAsync();
        Assert.Equal(2, pageOnlyCsv.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task StockExport_AllScopeIncludesRowsBeyondTheInteractivePageLimit()
    {
        await _factory.ResetAsync();
        await _factory.SeedStockRowsAsync(101);
        using (var scope = _factory.Services.CreateScope())
        {
            var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
            var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            var repeatedSkuId = await catalog.Skus.Where(value => value.SkuCode == "ALL-ROWS-000").Select(value => value.Id).SingleAsync();
            var secondLocationId = Guid.NewGuid();
            inventory.Locations.Add(new Location { Id = secondLocationId, Name = "Secondary QA Location", LocationType = "Warehouse", IsActive = true });
            inventory.StockBalances.Add(new StockBalance
            {
                Id = Guid.NewGuid(),
                LocationId = secondLocationId,
                SkuId = repeatedSkuId,
                AvailableQty = 7,
                TargetQty = 7,
                LastUpdated = DateTime.UtcNow
            });
            await inventory.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead);

        var skuCsv = string.Empty;
        foreach (var level in new[] { "product", "productBatch", "sku", "skuBatch" })
        {
            using var export = await client.GetAsync($"/api/v1/reports/stock/export?format=csv&language=en&groupingLevel={level}&scope=all");
            var csv = await export.Content.ReadAsStringAsync();
            if (level == "sku") skuCsv = csv;
            var header = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].TrimStart('\uFEFF');

            Assert.Equal(HttpStatusCode.OK, export.StatusCode);
            Assert.StartsWith("\"Location\",\"Product\"", header, StringComparison.Ordinal);
            Assert.DoesNotContain("Lot number", header, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\"All rows export warehouse\"", csv, StringComparison.Ordinal);
            Assert.Contains("\"Secondary QA Location\"", csv, StringComparison.Ordinal);
            if (level == "sku")
            {
                var repeatedSkuRows = csv.Split('\n').Where(line => line.Contains("ALL-ROWS-000", StringComparison.Ordinal)).ToArray();
                Assert.Equal(2, repeatedSkuRows.Length);
                Assert.Contains(repeatedSkuRows, line => line.StartsWith("\"All rows export warehouse\"", StringComparison.Ordinal) && line.Contains("\"1\"", StringComparison.Ordinal));
                Assert.Contains(repeatedSkuRows, line => line.StartsWith("\"Secondary QA Location\"", StringComparison.Ordinal) && line.Contains("\"7\"", StringComparison.Ordinal));
            }
        }

        using var interactive = await client.GetAsync("/api/v1/reports/stock?page=1&pageSize=1000");
        var interactivePage = await interactive.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.OK, interactive.StatusCode);
        Assert.Equal(100, interactivePage.GetProperty("pageSize").GetInt32());
        Assert.Equal(100, interactivePage.GetProperty("items").GetArrayLength());
        for (var index = 0; index < 101; index++)
        {
            Assert.Contains($"ALL-ROWS-{index:D3}", skuCsv, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task PrintableDocuments_RenderInEnglishAndArabic_AndLogExports()
    {
        await _factory.ResetAsync();
        var seed = await _factory.SeedPrintableDocumentsAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead);

        var paths = new[]
        {
            $"/api/v1/reports/operations/{seed.OperationId}/bill.pdf?format=pdf&groupingLevel=skuBatch",
            $"/api/v1/reports/payments/{seed.PaymentId}/receipt.pdf",
            $"/api/v1/reports/payments/{seed.CashPaymentId}/cash-receipt.pdf",
            $"/api/v1/reports/supply/{seed.ShipmentId}/landed-cost.pdf?format=pdf&groupingLevel=product",
            $"/api/v1/reports/merchants/{seed.MerchantId}/statement.pdf",
            $"/api/v1/reports/stocktakes/{seed.StocktakeId}/summary.pdf?format=pdf&groupingLevel=sku"
        };

        foreach (var path in paths)
        {
            foreach (var language in new[] { "en", "ar" })
            {
                var separator = path.Contains('?', StringComparison.Ordinal) ? '&' : '?';
                using var response = await client.GetAsync($"{path}{separator}language={language}");
                var pdf = await response.Content.ReadAsByteArrayAsync();

                Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {await response.Content.ReadAsStringAsync()}");
                Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
                Assert.True(pdf.Length > 1_000);
                Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdf, 0, 4));
            }
        }

        Assert.Equal(12, await _factory.CountExportLogsAsync());
    }

    [Fact]
    public async Task SupplyLandedCostExport_ShowsUnavailableWhenSupplierAndImportCostsAreMissing()
    {
        await _factory.ResetAsync();
        var seed = await _factory.SeedPrintableDocumentsAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var shipment = await operations.SupplyShipments
                .Include(value => value.Lines)
                .Include(value => value.Costs)
                .SingleAsync(value => value.Id == seed.ShipmentId);
            shipment.ShipmentDate = new DateTime(2026, 8, 5, 10, 30, 0, DateTimeKind.Utc);
            shipment.ProductSubtotal = 0m;
            shipment.CostSubtotal = 0m;
            shipment.LandedTotal = 0m;
            foreach (var line in shipment.Lines)
            {
                line.UnitPrice = null;
                line.LineSubtotal = 0m;
                line.AllocatedCost = 0m;
                line.LandedUnitCost = 0m;
            }
            operations.SupplyShipmentCosts.RemoveRange(shipment.Costs);
            await operations.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead);
        foreach (var path in new[]
        {
            $"/api/v1/documents/supply-landed-cost/{seed.ShipmentId}?format=xlsx&language=en&groupingLevel=skuBatch",
            "/api/v1/reports/supply/export?format=xlsx&language=en&groupingLevel=skuBatch&from=2026-08-05T00:00:00Z&to=2026-08-06T00:00:00Z"
        })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var workbook = new ZipArchive(stream, ZipArchiveMode.Read);
            var workbookText = string.Join("\n", workbook.Entries
                .Where(entry => entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .Select(entry =>
                {
                    using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                    return reader.ReadToEnd();
                }));

            Assert.Contains("Supplier product subtotal", workbookText);
            Assert.Contains("Import cost total", workbookText);
            Assert.Contains("Landed cost total", workbookText);
            Assert.Contains("Cost unavailable", workbookText);
            Assert.Contains("CLR-HZ-075", workbookText);
            Assert.DoesNotContain("Products</t>", workbookText, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task SupplyLandedCostExport_KeepsShipmentImportTotalWhenLinePricesAreMissing()
    {
        await _factory.ResetAsync();
        var seed = await _factory.SeedPrintableDocumentsAsync();
        using (var scope = _factory.Services.CreateScope())
        {
            var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
            var shipment = await operations.SupplyShipments
                .Include(value => value.Lines)
                .Include(value => value.Costs)
                .SingleAsync(value => value.Id == seed.ShipmentId);
            shipment.ShipmentDate = new DateTime(2026, 8, 6, 10, 30, 0, DateTimeKind.Utc);
            shipment.ProductSubtotal = 0m;
            shipment.CostSubtotal = 777.25m;
            shipment.LandedTotal = 777.25m;
            foreach (var line in shipment.Lines)
            {
                line.UnitPrice = null;
                line.LineSubtotal = 0m;
                line.AllocatedCost = 0m;
                line.LandedUnitCost = 0m;
            }
            operations.SupplyShipmentCosts.RemoveRange(shipment.Costs);
            operations.SupplyShipmentCosts.Add(new SupplyShipmentCost
            {
                Id = Guid.NewGuid(),
                ShipmentId = shipment.Id,
                CostType = "Freight",
                Description = "Recorded shipment freight",
                Amount = 777.25m
            });
            await operations.SaveChangesAsync();
        }

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.ReportsRead);
        using (var reportResponse = await client.GetAsync("/api/v1/reports/supply?pageSize=50"))
        {
            Assert.Equal(HttpStatusCode.OK, reportResponse.StatusCode);
            using var report = JsonDocument.Parse(await reportResponse.Content.ReadAsStringAsync());
            var row = report.RootElement.GetProperty("items").EnumerateArray()
                .Single(item => item.GetProperty("id").GetGuid() == seed.ShipmentId);
            Assert.Equal(777.25m, row.GetProperty("costSubtotal").GetDecimal());
            Assert.True(row.GetProperty("hasImportCosts").GetBoolean());
            Assert.All(row.GetProperty("items").EnumerateArray(), item => Assert.Equal(JsonValueKind.Null, item.GetProperty("importCostTotal").ValueKind));
        }
        foreach (var path in new[]
        {
            $"/api/v1/documents/supply-landed-cost/{seed.ShipmentId}?format=xlsx&language=en&groupingLevel=skuBatch",
            "/api/v1/reports/supply/export?format=xlsx&language=en&groupingLevel=skuBatch&from=2026-08-06T00:00:00Z&to=2026-08-07T00:00:00Z"
        })
        {
            using var response = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var workbook = new ZipArchive(stream, ZipArchiveMode.Read);
            var workbookText = string.Join("\n", workbook.Entries
                .Where(entry => entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                .Select(entry =>
                {
                    using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                    return reader.ReadToEnd();
                }));

            Assert.Contains("Import cost total", workbookText);
            Assert.True(workbookText.Contains("777.25", StringComparison.Ordinal), path);
            Assert.Contains("Allocated import cost", workbookText);
            Assert.Contains("Landed cost total", workbookText);
            Assert.Contains("Cost unavailable", workbookText);
        }
    }

    [Theory]
    [InlineData("Return", "Confirmed", "PendingAdminReview", "Settled", "Settled", 0)]
    [InlineData("RetailSale", "FailedDelivery", "PendingAccountant", "Settled", "RefundSettled", 0)]
    [InlineData("RetailSale", "FailedDelivery", "PendingAccountant", null, "FailedDelivery", 0)]
    [InlineData("RetailSale", "FailedDelivery", "Cancelled", null, "Cancelled", 0)]
    [InlineData("RetailSale", "FailedDelivery", "PendingAccountant", "Held", null, 0)]
    [InlineData("RetailSale", "Completed", "PendingAccountant", "Cancelled", null, 900)]
    public async Task PaymentReportAndHistory_ResolveOnlySupportedCollectionStates(
        string operationType, string operationStatus, string logStatus, string? entitlementStatus,
        string? resolvedState, int remaining)
    {
        var operationId = Guid.NewGuid();
        var operationNumber = $"OP-{operationId:N}";
        var reference = $"PAY-{operationId:N}";
        using var scope = _factory.Services.CreateScope();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        operations.OperationLogs.Add(new OperationLog
        {
            Id = operationId,
            OperationNumber = operationNumber,
            OperationType = operationType,
            Status = operationStatus,
            CreatedAt = DateTime.UtcNow,
            DeliveryFee = operationStatus == "FailedDelivery" ? 80m : 0m,
            CodCharge = operationStatus == "FailedDelivery" ? 20m : 0m
        });
        payments.MainPaymentLogs.Add(new MainPaymentLog
        {
            Id = Guid.NewGuid(),
            OperationId = operationId,
            Reference = reference,
            Status = logStatus,
            PaymentMethod = "BankTransfer",
            TotalAmount = 900m,
            InitializedAt = DateTime.UtcNow,
            LastModifiedAt = DateTime.UtcNow
        });
        if (entitlementStatus is not null)
        {
            var entitlementId = Guid.NewGuid();
            var openClaim = entitlementStatus == "Held";
            payments.ReturnEntitlements.Add(new ReturnEntitlement
            {
                Id = entitlementId,
                ReturnOperationId = operationId,
                BeneficiaryKind = "Anonymous",
                Status = entitlementStatus,
                NormalAmount = 900m,
                CreatedAt = DateTime.UtcNow,
                SettledAmount = entitlementStatus == "Settled" ? 900m : openClaim ? 200m : 0m,
                SourceSettledAmount = entitlementStatus == "Settled" ? 900m : openClaim ? 200m : 0m,
                ReservedAmount = openClaim ? 300m : 0m,
                ReservedScope = openClaim ? "SourceOperation" : null
            });
            if (openClaim)
            {
                payments.ReturnEntitlementWaivers.AddRange(
                    new ReturnEntitlementWaiver { Id = Guid.NewGuid(), ReturnEntitlementId = entitlementId, Scope = "SourceOperation", Status = "Approved", Amount = 50m, Reason = "Approved waiver" },
                    new ReturnEntitlementWaiver { Id = Guid.NewGuid(), ReturnEntitlementId = entitlementId, Scope = "SourceOperation", Status = "PendingReview", Amount = 25m, Reason = "Pending waiver" });
            }
        }
        if (operationType == "Return")
        {
            payments.CashRecords.Add(new CashRecord
            {
                Id = Guid.NewGuid(),
                OperationId = operationId,
                Reference = $"REF-{operationId:N}",
                PaymentType = "CashRefund",
                Status = "Completed",
                Amount = 900m,
                PaymentDate = DateTime.UtcNow
            });
        }
        await operations.SaveChangesAsync();
        await payments.SaveChangesAsync();

        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.PaymentsRead, LenseePermissions.ReportsRead);
        var report = await client.GetFromJsonAsync<JsonElement>($"/api/v1/reports/payments?search={operationNumber}");
        var row = Assert.Single(report.GetProperty("items").EnumerateArray());
        Assert.Equal(logStatus, row.GetProperty("status").GetString());
        Assert.Equal(resolvedState ?? (entitlementStatus is null or "Cancelled" ? "Outstanding" : "ReviewPending"), row.GetProperty("settlementStatus").GetString());
        Assert.Equal((decimal)remaining, row.GetProperty("remainingAmount").GetDecimal());
        if (operationStatus == "FailedDelivery")
        {
            Assert.Equal(80m, row.GetProperty("quotedDeliveryFee").GetDecimal());
            Assert.Equal(20m, row.GetProperty("quotedCodCharge").GetDecimal());
        }
        if (entitlementStatus == "Held")
        {
            Assert.Equal(650m, row.GetProperty("returnSettlementRemaining").GetDecimal());
            Assert.Equal(0m, row.GetProperty("refundDue").GetDecimal());
        }

        var history = await client.GetFromJsonAsync<JsonElement>("/api/v1/payments/history-records?pageSize=200");
        var historyRow = Assert.Single(history.GetProperty("items").EnumerateArray(),
            value => value.GetProperty("recordReference").GetString() == reference);
        Assert.Equal(resolvedState ?? logStatus, historyRow.GetProperty("latestStatus").GetString());
    }

    [Fact]
    public async Task MerchantStatement_UsesLedgerRowsWithFriendlyBusinessReferences()
    {
        await _factory.ResetAsync();
        var seed = await _factory.SeedPrintableDocumentsAsync();
        using var client = _factory.CreateClient();
        client.AuthorizeAs(LenseeRoles.Admin, LenseePermissions.PaymentsRead, LenseePermissions.ReportsRead);

        var rows = await client.GetFromJsonAsync<JsonElement>($"/api/v1/payments/merchant-accounts/{seed.MerchantId}/statement?from=2026-08-01&to=2026-08-31");

        Assert.Equal(JsonValueKind.Array, rows.ValueKind);
        var sale = rows.EnumerateArray().Single(row => row.GetProperty("entryType").GetString() == "SaleCharge");
        Assert.Equal("Sale added", sale.GetProperty("eventLabel").GetString());
        Assert.Equal("OP-2026-000001", sale.GetProperty("sourceReference").GetString());
        Assert.False(sale.GetProperty("sourceReference").GetString()!.Contains(seed.OperationId.ToString("N"), StringComparison.OrdinalIgnoreCase));

        var collection = rows.EnumerateArray().Single(row => row.GetProperty("entryType").GetString() == "Collection");
        Assert.Equal("Money received", collection.GetProperty("eventLabel").GetString());
        Assert.Contains("OP-2026-000001", collection.GetProperty("sourceReference").GetString());
        Assert.Contains("PAY-", collection.GetProperty("sourceReference").GetString());
        Assert.Equal("Bank transfer", collection.GetProperty("methodLabel").GetString());

        using var arabicWorkbookResponse = await client.GetAsync($"/api/v1/documents/merchant-statement/{seed.MerchantId}?format=xlsx&language=ar");
        Assert.Equal(HttpStatusCode.OK, arabicWorkbookResponse.StatusCode);
        await using var workbookStream = await arabicWorkbookResponse.Content.ReadAsStreamAsync();
        using var workbook = new ZipArchive(workbookStream, ZipArchiveMode.Read);
        var workbookText = string.Join("\n", workbook.Entries
            .Where(entry => entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
            .Select(entry =>
            {
                using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
                return reader.ReadToEnd();
            }));
        Assert.Contains("التحصيلات", workbookText);
        Assert.DoesNotContain(">Collections<", workbookText, StringComparison.OrdinalIgnoreCase);
    }
}

public class ReportsEndpointFactory : WebApplicationFactory<Program>
{
    private readonly string _databaseName = $"reports-contracts-{Guid.NewGuid()}";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration(configuration =>
        {
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=lensee_reports_contract_tests;Username=test;Password=test",
                ["Jwt:Secret"] = "ReportsContractTestsNeedASecret123!",
                ["Jwt:Issuer"] = "Lensee",
                ["Jwt:Audience"] = "Lensee.App"
            });
        });

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DbContextOptions<CatalogDbContext>>();
            services.RemoveAll<DbContextOptions<CrmDbContext>>();
            services.RemoveAll<DbContextOptions<IdentityDbContext>>();
            services.RemoveAll<DbContextOptions<InventoryDbContext>>();
            services.RemoveAll<DbContextOptions<OperationsDbContext>>();
            services.RemoveAll<DbContextOptions<PaymentsDbContext>>();
            services.RemoveAll<DbContextOptions<ReportingDbContext>>();

            services.AddDbContext<CatalogDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<CrmDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<IdentityDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<InventoryDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<OperationsDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<PaymentsDbContext>(options => options.UseInMemoryDatabase(_databaseName));
            services.AddDbContext<ReportingDbContext>(options => options.UseInMemoryDatabase(_databaseName));

            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = TestAuthHandler.TestScheme;
                options.DefaultChallengeScheme = TestAuthHandler.TestScheme;
                options.DefaultForbidScheme = TestAuthHandler.TestScheme;
            }).AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.TestScheme, _ => { });
        });
    }

    public async Task ResetAsync()
    {
        using var scope = Services.CreateScope();
        var reporting = scope.ServiceProvider.GetRequiredService<ReportingDbContext>();
        reporting.ExportLogs.RemoveRange(reporting.ExportLogs);
        await reporting.SaveChangesAsync();
    }

    public async Task<int> CountExportLogsAsync()
    {
        using var scope = Services.CreateScope();
        var reporting = scope.ServiceProvider.GetRequiredService<ReportingDbContext>();
        return await reporting.ExportLogs.CountAsync();
    }

    public async Task<PrintableDocumentSeed> SeedPrintableDocumentsAsync()
    {
        using var scope = Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var crm = scope.ServiceProvider.GetRequiredService<CrmDbContext>();
        var identity = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var operations = scope.ServiceProvider.GetRequiredService<OperationsDbContext>();
        var payments = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var now = new DateTime(2026, 8, 4, 10, 30, 0, DateTimeKind.Utc);
        var userId = Guid.NewGuid();
        var merchantId = Guid.NewGuid();
        var locationId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var skuId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var paymentId = Guid.NewGuid();
        var cashPaymentId = Guid.NewGuid();
        var shipmentId = Guid.NewGuid();
        var stocktakeId = Guid.NewGuid();

        identity.Users.Add(new User
        {
            Id = userId,
            Username = "report.admin",
            PasswordHash = "test",
            FullName = "Report Admin",
            Role = LenseeRoles.Admin,
            IsActive = true,
            CreatedAt = now
        });
        crm.Merchants.Add(new Merchant
        {
            Id = merchantId,
            BusinessName = "Prototype Optical Center",
            ContactPersonName = "Mina Adel",
            PhoneNumbers = ["+20 100 555 0182"],
            Address = "Nasr City, Cairo",
            BusinessType = "Optical",
            Status = "Active",
            CreatedAt = now,
            UpdatedAt = now
        });
        inventory.Locations.Add(new Location
        {
            Id = locationId,
            Name = "Roxy Main Warehouse",
            LocationType = "Warehouse",
            IsActive = true
        });
        catalog.Products.Add(new Product
        {
            Id = productId,
            CategoryId = Guid.NewGuid(),
            BrandId = Guid.NewGuid(),
            Name = "Horizon Clear -0.75",
            ProductType = "Lens",
            IsActive = true,
            CreatedAt = now
        });
        catalog.Skus.Add(new Sku
        {
            Id = skuId,
            ProductId = productId,
            SkuCode = "CLR-HZ-075",
            IsActive = true
        });
        operations.OperationLogs.Add(new OperationLog
        {
            Id = operationId,
            OperationNumber = "OP-2026-000001",
            OperationType = "WholesaleSale",
            Status = "Completed",
            ClientId = merchantId,
            ClientName = "Prototype Optical Center",
            DestinationLocationId = locationId,
            PaymentMethod = "BankTransfer",
            CreatedBy = userId,
            ConfirmedBy = userId,
            CreatedAt = now,
            ConfirmedAt = now
        });
        operations.OperationLines.Add(new OperationLine
        {
            Id = Guid.NewGuid(),
            OperationId = operationId,
            SkuId = skuId,
            ProductNameSnapshot = "Horizon Clear -0.75",
            SkuCodeSnapshot = "CLR-HZ-075",
            RepresentativeNameSnapshot = "Mina Adel",
            Section = "Main",
            EntryMode = "Manual",
            Quantity = 6,
            BonusQuantity = 1,
            UnitPrice = 625m,
            LineTotal = 3750m
        });
        payments.MainPaymentLogs.AddRange(
            new MainPaymentLog
            {
                Id = paymentId,
                OperationId = operationId,
                MerchantId = null,
                Scope = "OtherPayments",
                TotalAmount = 3750m,
                AmountPaid = 2500m,
                PaymentMethod = "BankTransfer",
                Status = "Approved",
                InitializedBy = userId,
                InitializedAt = now,
                LastModifiedBy = userId,
                LastModifiedAt = now,
                Notes = "Bank transfer received."
            },
            new MainPaymentLog
            {
                Id = cashPaymentId,
                OperationId = operationId,
                MerchantId = null,
                Scope = "OtherPayments",
                TotalAmount = 3750m,
                AmountPaid = 1250m,
                PaymentMethod = "CashHandToHand",
                Status = "Approved",
                InitializedBy = userId,
                InitializedAt = now,
                LastModifiedBy = userId,
                LastModifiedAt = now,
                Notes = "Cash counted and received."
            });
        payments.CashRecords.Add(new CashRecord
        {
            Id = Guid.NewGuid(),
            OperationId = operationId,
            PaymentType = "CashReceived",
            Amount = 1250m,
            Status = "Approved",
            PaymentDate = now,
            CreatedBy = userId,
            Notes = "Cash handover"
        });
        var accountId = Guid.NewGuid();
        payments.MerchantReceivableAccounts.Add(new MerchantReceivableAccount
        {
            Id = accountId,
            MerchantId = merchantId,
            Status = "Open",
            NextSequence = 3,
            OpenedAt = now,
            UpdatedAt = now,
            OpenedBy = userId
        });
        payments.MerchantAccountEntries.AddRange(
            new MerchantAccountEntry
            {
                Id = Guid.NewGuid(),
                AccountId = accountId,
                Sequence = 1,
                EntryType = "SaleCharge",
                DebitAmount = 3750m,
                CreditAmount = 0m,
                SourceType = "OperationSale",
                SourceId = operationId,
                OperationId = operationId,
                Status = "Posted",
                PostedBy = userId,
                PostedAt = now,
                Notes = "Completed sale."
            },
            new MerchantAccountEntry
            {
                Id = Guid.NewGuid(),
                AccountId = accountId,
                Sequence = 2,
                EntryType = "Collection",
                DebitAmount = 0m,
                CreditAmount = 2500m,
                PaymentMethod = "BankTransfer",
                TransactionReference = "BANK-001",
                SourceType = "PaymentCollection",
                SourceId = paymentId,
                OperationId = operationId,
                PaymentId = paymentId,
                Status = "Posted",
                PostedBy = userId,
                PostedAt = now.AddMinutes(5),
                Notes = "Bank transfer received."
            });
        operations.SupplyShipments.Add(new SupplyShipment
        {
            Id = shipmentId,
            ShipmentNumber = "SUP-2026-000001",
            SupplierName = "VisionTech Manufacturing",
            InvoiceNumber = "VT-INV-1",
            ShipmentDate = now,
            DestinationLocationId = locationId,
            Status = "InventoryPosted",
            ProductSubtotal = 3750m,
            CostSubtotal = 250m,
            LandedTotal = 4000m,
            CreatedBy = userId,
            CreatedAt = now,
            ConfirmedBy = userId,
            ConfirmedAt = now,
            InventoryReceiptOperationId = operationId
        });
        operations.SupplyShipmentLines.Add(new SupplyShipmentLine
        {
            Id = Guid.NewGuid(),
            ShipmentId = shipmentId,
            SkuId = skuId,
            ProductNameSnapshot = "Horizon Clear -0.75",
            SkuCodeSnapshot = "CLR-HZ-075",
            Quantity = 6,
            UnitPrice = 625m,
            LineSubtotal = 3750m,
            AllocatedCost = 250m,
            LandedUnitCost = 666.67m,
            LotNumber = "HZ24071",
            ExpiryDate = new DateOnly(2029, 7, 1)
        });
        operations.SupplyShipmentCosts.Add(new SupplyShipmentCost
        {
            Id = Guid.NewGuid(),
            ShipmentId = shipmentId,
            CostType = "Freight",
            Description = "Freight charge",
            Amount = 250m
        });
        operations.SupplyShipmentHistoryLogs.Add(new SupplyShipmentHistory
        {
            Id = Guid.NewGuid(),
            ShipmentId = shipmentId,
            Action = "InventoryPosted",
            ActorUserId = userId,
            CreatedAt = now,
            Summary = "Inventory posted"
        });
        operations.StocktakeSessions.Add(new StocktakeSession
        {
            Id = stocktakeId,
            LocationId = locationId,
            SessionDate = now,
            PerformedBy = userId,
            ConfirmedBy = userId,
            ProductsCounted = 1,
            TotalDiscrepancyUnits = -1,
            Status = "Confirmed",
            CreatedAt = now,
            ConfirmedAt = now,
            Notes = "Count completed."
        });
        operations.StocktakeAdjustmentLines.Add(new StocktakeAdjustmentLine
        {
            Id = Guid.NewGuid(),
            SessionId = stocktakeId,
            SkuId = skuId,
            LotNumber = "HZ24071",
            ExpiryDate = new DateOnly(2029, 7, 1),
            SystemQtyBefore = 6,
            PhysicalCount = 5,
            Delta = -1,
            LineNote = "Recount confirmed."
        });

        await identity.SaveChangesAsync();
        await crm.SaveChangesAsync();
        await inventory.SaveChangesAsync();
        await catalog.SaveChangesAsync();
        await operations.SaveChangesAsync();
        await payments.SaveChangesAsync();

        return new PrintableDocumentSeed(operationId, paymentId, cashPaymentId, shipmentId, merchantId, stocktakeId, locationId);
    }

    public async Task SeedStockRowsAsync(int count)
    {
        using var scope = Services.CreateScope();
        var catalog = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var inventory = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        var now = new DateTime(2026, 8, 4, 10, 30, 0, DateTimeKind.Utc);
        var locationId = Guid.NewGuid();
        var productId = Guid.NewGuid();

        inventory.Locations.Add(new Location { Id = locationId, Name = "All rows export warehouse", LocationType = "Warehouse", IsActive = true });
        catalog.Products.Add(new Product
        {
            Id = productId,
            CategoryId = Guid.NewGuid(),
            BrandId = Guid.NewGuid(),
            Name = "All rows export lens",
            ProductType = "Lens",
            IsActive = true,
            CreatedAt = now
        });

        for (var index = 0; index < count; index++)
        {
            var skuId = Guid.NewGuid();
            catalog.Skus.Add(new Sku { Id = skuId, ProductId = productId, SkuCode = $"ALL-ROWS-{index:D3}", IsActive = true });
            inventory.StockBalances.Add(new StockBalance
            {
                Id = Guid.NewGuid(),
                LocationId = locationId,
                SkuId = skuId,
                AvailableQty = index + 1,
                TargetQty = index + 1,
                LastUpdated = now
            });
        }

        await catalog.SaveChangesAsync();
        await inventory.SaveChangesAsync();
    }
}

public sealed class LimitedReportsEndpointFactory : ReportsEndpointFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Reporting:MaxExportRows"] = "1" }));
    }
}

public sealed record PrintableDocumentSeed(Guid OperationId, Guid PaymentId, Guid CashPaymentId, Guid ShipmentId, Guid MerchantId, Guid StocktakeId, Guid LocationId);
