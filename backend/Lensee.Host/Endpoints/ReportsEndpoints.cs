using Lensee.Host.Infrastructure;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.CRM.Data;
using Lensee.Modules.Finance.Data;
using Lensee.Modules.Identity.Data;
using Lensee.Modules.Inventory.Data;
using Lensee.Modules.Operations.Data;
using Lensee.Modules.Payments.Data;
using Lensee.Modules.Reporting.Data;
using Lensee.Modules.Reporting.Application;
using Lensee.Modules.Reporting.Application.Abstractions;
using Lensee.Modules.Reporting.Application.Models;
using Lensee.Modules.Reporting.Infrastructure;
using Lensee.Modules.Reporting.Configuration;
using Lensee.SharedKernel.Abstractions;
using Lensee.SharedKernel.Primitives;
using Lensee.SharedKernel.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text.Json;

namespace Lensee.Host.Endpoints;

public static partial class ReportsEndpoints
{
    private const string Completed = "Completed";
    private const string WholesaleSale = "WholesaleSale";
    private const string RetailSale = "RetailSale";
    private const string Return = "Return";
    private const string Change = "Change";
    private const string ChangeOut = "ChangeOut";
    private const string ChangeIn = "ChangeIn";
    private const string CashReceived = "CashReceived";
    private static readonly HashSet<string> OperationTypes = new(StringComparer.Ordinal)
    {
        "InventoryReceipt", "WarehouseTransfer", "WholesaleSale", "RetailSale", "WriteOff", "StocktakeAdjustment", "Return"
    };
    private static readonly HashSet<string> SupplyStatuses = new(StringComparer.Ordinal)
    {
        "Draft", "Received", "Cancelled"
    };

    private static bool CanAccessReport(string? role, string key)
    {
        var normalizedRole = LenseeRoles.Normalize(role);
        var normalizedKey = key.ToLowerInvariant();

        if (normalizedKey == "financial-summary")
        {
            return normalizedRole is LenseeRoles.Admin or LenseeRoles.CLevel;
        }

        if (normalizedRole == LenseeRoles.WarehouseClerk)
        {
            return normalizedKey is "stock" or "operation-bill" or "payment-receipt" or "cash-receipt" or "stocktake-summary";
        }

        if (normalizedRole == LenseeRoles.Accountant)
        {
            return normalizedKey is not "supply" and not "supply-landed-cost";
        }

        return true;
    }

    private static bool CanViewAcquisitionCosts(string? role) =>
        LenseeRoles.Normalize(role) is LenseeRoles.Admin or LenseeRoles.ERPAdmin or LenseeRoles.CLevel or LenseeRoles.Accountant;

    private static decimal? ParseReportSize(string? size)
    {
        var match = System.Text.RegularExpressions.Regex.Match(size ?? "", @"(\d+(?:[.,]\d+)?)\s*(ml|kg|g|l)?", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!match.Success || !decimal.TryParse(match.Groups[1].Value.Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var value)) return null;
        return match.Groups[2].Value.ToLowerInvariant() is "l" or "kg" ? value * 1000 : value;
    }

    private static ReportItemDetail ToReportItemDetail(OperationLog operation, OperationLine line, string? role, Guid? productIdFallback = null)
    {
        var pieceMode = string.Equals(line.EntryMode, "Pieces", StringComparison.OrdinalIgnoreCase);
        var piecesPerPack = line.PiecesPerPackSnapshot;
        var physicalPiecesKnown = pieceMode || piecesPerPack is > 0;
        var physicalPieces = pieceMode
            ? line.Quantity + line.BonusQuantity
            : physicalPiecesKnown ? (line.Quantity + line.BonusQuantity) * piecesPerPack!.Value : 0;
        var boxes = pieceMode && piecesPerPack is > 0 ? line.Quantity / piecesPerPack.Value : pieceMode ? 0 : line.Quantity;
        var loosePieces = pieceMode && piecesPerPack is > 0 ? line.Quantity % piecesPerPack.Value : pieceMode ? line.Quantity : 0;
        var saleValue = line.LineTotal;
        if (operation.OperationType == Return || operation.OperationType == Change && string.Equals(line.Section, ChangeOut, StringComparison.OrdinalIgnoreCase))
            saleValue = -Math.Abs(saleValue);
        if (string.Equals(operation.RecordKind, "Reversal", StringComparison.OrdinalIgnoreCase)) saleValue = -saleValue;
        var variant = string.Join(" · ", new[]
        {
            line.ColorNameSnapshot,
            line.PowerSignSnapshot is not null || line.PowerValueSnapshot.HasValue
                ? $"{line.PowerSignSnapshot}{line.PowerValueSnapshot?.ToString(CultureInfo.InvariantCulture)}" : null,
            line.SizeSnapshot
        }.Where(value => !string.IsNullOrWhiteSpace(value)));
        var canViewCost = CanViewAcquisitionCosts(role);
        var lineNumber = operation.OperationLines.ToList().FindIndex(value => value.Id == line.Id) + 1;
        return new ReportItemDetail(
            line.ProductIdSnapshot ?? productIdFallback ?? line.SkuId,
            line.ProductNameSnapshot,
            line.SkuId,
            line.SkuCodeSnapshot,
            string.IsNullOrWhiteSpace(variant) ? null : variant,
            null,
            null,
            line.LotNumber,
            line.ExpiryDate,
            boxes,
            line.BonusQuantity,
            loosePieces,
            physicalPieces,
            null,
            null,
            physicalPiecesKnown,
            null,
            null,
            null,
            null,
            null,
            canViewCost && line.UnitCost.HasValue ? line.UnitCost.Value * (line.Quantity + line.BonusQuantity) : null,
            canViewCost ? line.UnitCost : null,
            saleValue,
            pieceMode ? "piece" : "pack",
            canViewCost && line.UnitCost.HasValue ? $"{operation.OperationNumber} / line {lineNumber}" : null,
            false,
            string.IsNullOrWhiteSpace(line.LotNumber) || !line.ExpiryDate.HasValue);
    }

    private static ReportItemDetail ToSupplyItemDetail(SupplyShipmentLine line, Guid? productId, string? sourceReference,
        string? colorName, string? powerSign, decimal? powerValue, string? size, bool hasCompleteCostData)
    {
        var variant = string.Join(" · ", new[]
        {
            colorName,
            powerSign is not null || powerValue.HasValue ? $"{powerSign}{powerValue?.ToString(CultureInfo.InvariantCulture)}" : null,
            size
        }.Where(value => !string.IsNullOrWhiteSpace(value)));
        return new ReportItemDetail(
            productId ?? line.SkuId,
            line.ProductNameSnapshot,
            line.SkuId,
            line.SkuCodeSnapshot,
            string.IsNullOrWhiteSpace(variant) ? null : variant,
            null,
            null,
            line.LotNumber,
            line.ExpiryDate,
            line.Quantity,
            0,
            0,
            0,
            null,
            null,
            false,
            null,
            null,
            null,
            line.UnitPrice.HasValue ? line.LineSubtotal : null,
            hasCompleteCostData ? line.AllocatedCost : null,
            line.UnitPrice.HasValue && hasCompleteCostData ? line.LineSubtotal + line.AllocatedCost : null,
            line.UnitPrice.HasValue && hasCompleteCostData ? line.LandedUnitCost : null,
            null,
            line.QuantityUnit.ToLowerInvariant(),
            sourceReference,
            false,
            string.IsNullOrWhiteSpace(line.LotNumber) || !line.ExpiryDate.HasValue);
    }

    private static readonly HashSet<string> ExportReportTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "stock.csv",
        "operations.csv",
        "payments.csv",
        "merchant-balances.csv",
        "operation-bill",
        "operation-bill.pdf",
        "payment-receipt",
        "payment-receipt.pdf",
        "cash-receipt",
        "cash-receipt.pdf",
        "cash-receive-receipt.pdf",
        "supply-landed-cost",
        "supply-landed-cost.csv",
        "supply-landed-cost.pdf",
        "merchant-statement",
        "merchant-statement.pdf",
        "stocktake-summary",
        "stocktake-summary.pdf"
    };

    // The shared PageRequest deliberately caps interactive lists at 100 rows.
    // Reports need a separate request shape so an authorised all-rows export
    // can use ReportingOptions.MaxExportRows without becoming a silent 100-row
    // document.
    private static ReportPageRequest NormalizeReportPage(int page, int pageSize, int maximumPageSize, bool forExport = false)
    {
        // Interactive report pages retain the shared 100-row ceiling. Only an
        // explicit all-rows export may use the report export limit.
        var pageLimit = forExport ? maximumPageSize : Math.Min(maximumPageSize, 100);
        return new ReportPageRequest(Math.Max(1, page), Math.Clamp(pageSize, 1, Math.Max(1, pageLimit)));
    }

    private static bool TryNormalizeSort(string? sortBy, string? sortDirection, IReadOnlySet<string> allowed, string defaultSort, out string normalizedSort, out bool descending)
    {
        normalizedSort = string.IsNullOrWhiteSpace(sortBy) ? defaultSort : sortBy.Trim();
        descending = string.Equals(sortDirection, "desc", StringComparison.OrdinalIgnoreCase);
        return allowed.Contains(normalizedSort);
    }

    private static object UnwrapReportPage(object value) => value switch
    {
        PagedResult<StockReportRow> page => page.Items,
        PagedResult<OperationReportRow> page => page.Items,
        PagedResult<PaymentReportRow> page => page.Items,
        PagedResult<SupplyLandedCostReportRow> page => page.Items,
        PagedResult<MerchantBalanceReportRow> page => page.Items,
        PagedResult<MerchantExpiryRecallReportRow> page => page.Items,
        _ => value
    };

    private readonly record struct ReportPageRequest(int Page, int PageSize)
    {
        public int Skip => (Page - 1) * PageSize;
    }

    public static RouteGroupBuilder MapReportsEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/v1/reports").WithTags("Reports");

        group.MapGet("/financial-summary", GetFinancialSummaryAsync).RequireAuthorization("reports.executive.read");
        group.MapGet("/executive-summary", GetExecutiveSummaryAsync).RequireAuthorization("reports.executive.read");
        group.MapGet("/catalog", GetReportCatalog).RequireAuthorization("reports.read");
        group.MapGet("/financial-summary/export", ExportReportAsync).RequireAuthorization("reports.executive.read");
        group.MapGet("/{key}/export", ExportReportAsync).RequireAuthorization("reports.read");
        group.MapGet("/stock", GetStockReportAsync).RequireAuthorization("reports.read");
        group.MapGet("/stock.csv", GetStockCsvAsync).RequireAuthorization("reports.read");
        group.MapGet("/operations", GetOperationsReportAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/operations.csv", GetOperationsCsvAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/operations/{id:guid}/bill.pdf", GetOperationBillPdfAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/payments", GetPaymentsReportAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/payments.csv", GetPaymentsCsvAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/payments/{id:guid}/receipt.pdf", GetPaymentReceiptPdfAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/payments/{id:guid}/cash-receipt.pdf", GetPaymentReceiptPdfAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/supply", GetSupplyLandedCostReportAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/supply.csv", GetSupplyLandedCostCsvAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/supply/{id:guid}/landed-cost.pdf", GetSupplyLandedCostPdfAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/merchant-balances", GetMerchantBalancesReportAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/merchant-balances.csv", GetMerchantBalancesCsvAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/merchant-expiry-recalls", GetMerchantExpiryRecallReportAsync).RequireAuthorization("reports.read");
        group.MapGet("/merchants/{merchantId:guid}/statement.pdf", GetMerchantStatementPdfAsync).RequireAuthorization("reports.financial.read");
        group.MapGet("/stocktakes/{id:guid}/summary.pdf", GetStocktakeSummaryPdfAsync).RequireAuthorization("reports.read");
        group.MapGet("/exports", ListExportLogsAsync).RequireAuthorization("reports.read");
        group.MapPost("/exports", CreateExportLogAsync).RequireAuthorization("reports.read");
        group.MapGet("/document-jobs/{id:guid}", GetDocumentExportJobAsync).RequireAuthorization("reports.read");
        group.MapGet("/document-jobs/{id:guid}/file", DownloadDocumentExportJobAsync).RequireAuthorization("reports.read");

        routes.MapGet("/api/v1/documents/{key}/{id:guid}", ExportDocumentAsync).RequireAuthorization("reports.read");

        return group;
    }

    private static IResult GetReportCatalog(IReportCatalog catalog, ICurrentUser currentUser) => Results.Ok(catalog.All
        .Where(descriptor => CanAccessReport(currentUser.Role, descriptor.Key))
        .Where(descriptor => descriptor.AuthorizationPolicy != "reports.executive.read" || currentUser.Principal.HasClaim("permission", LenseePermissions.ExecutiveSummaryRead))
        .Select(descriptor => new
        {
            descriptor.Key,
            template = descriptor.Template.ToString().ToLowerInvariant(),
            formats = descriptor.Formats.Select(FormatValue).OrderBy(value => value).ToArray(),
            languages = descriptor.Languages.Select(LanguageValue).OrderBy(value => value).ToArray(),
            descriptor.Filters,
            descriptor.AuthorizationPolicy,
            descriptor.LocationScoped,
            descriptor.IsDocument,
            groupingLevels = descriptor.GroupingLevels.Select(level => level.ToQueryValue()).OrderBy(value => value).ToArray()
        }));

    private static async Task<IResult> ExportReportAsync(
        string? key,
        string? format,
        string? language,
        string? groupingLevel,
        Guid? locationId,
        DateTime? from,
        DateTime? to,
        string? operationType,
        string? status,
        string? scope,
        int? page,
        int? pageSize,
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        FinanceDbContext financeDbContext,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        CrmDbContext crmDbContext,
        ReportingDbContext reportingDbContext,
        MerchantAccountService merchantAccountService,
        MerchantBatchHistoryService merchantBatchHistoryService,
        IReportCatalog reportCatalog,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        ICurrentUser currentUser,
        IClock clock,
        DocumentExportJobService documentJobs,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        if (string.Equals(httpRequest.Path.Value?.TrimEnd('/'), "/api/v1/reports/financial-summary/export", StringComparison.OrdinalIgnoreCase))
            key = "financial-summary";
        if (string.IsNullOrWhiteSpace(key) || !reportCatalog.TryGet(key, out var descriptor) || descriptor.IsDocument)
        {
            return Results.NotFound();
        }
        if (!CanAccessReport(currentUser.Role, key))
            return Results.Forbid();
        if (!ReportingServiceCollectionExtensions.TryParseFormat(format, out var exportFormat) || !descriptor.Formats.Contains(exportFormat))
        {
            return InvalidExportFormat();
        }
        if (!ReportingServiceCollectionExtensions.TryParseLanguage(language, out var documentLanguage) || !descriptor.Languages.Contains(documentLanguage))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["language"] = ["Language must be ar, en, or bi."] });
        }
        ReportItemGroupingLevel? selectedGrouping = null;
        if (descriptor.GroupingLevels.Count > 0 && string.IsNullOrWhiteSpace(groupingLevel))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["groupingLevel"] = ["Choose a product grouping level before exporting this item-level report."] });
        if (!string.IsNullOrWhiteSpace(groupingLevel))
        {
            if (!ReportItemHierarchy.TryParse(groupingLevel, out var parsedGrouping))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["groupingLevel"] = ["Grouping level must be product, productBatch, sku, or skuBatch."] });
            if (!descriptor.GroupingLevels.Contains(parsedGrouping))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["groupingLevel"] = ["This report does not contain supported item-level detail."] });
            selectedGrouping = parsedGrouping;
        }
        if (from.HasValue && to.HasValue && from.Value > to.Value)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["dateRange"] = ["From must be earlier than or equal to To."] });
        }

        var exportAllRows = string.IsNullOrWhiteSpace(scope) || string.Equals(scope, "all", StringComparison.OrdinalIgnoreCase);
        if (!exportAllRows && !string.Equals(scope, "page", StringComparison.OrdinalIgnoreCase))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["scope"] = ["Export scope must be all or page."] });
        }

        var requestedPage = exportAllRows ? 1 : page ?? 1;
        var requestedPageSize = exportAllRows
            ? reportingOptions.Value.MaxExportRows + 1
            : pageSize ?? reportingOptions.Value.MaxPageSize;

        var snapshot = await SharedDbTransaction.ExecuteRepeatableReadAsync(
            operationsDbContext,
            async () =>
            {
                IResult queryResult = key.ToLowerInvariant() switch
                {
                    "financial-summary" => await GetFinancialSummaryAsync(operationsDbContext, paymentsDbContext, financeDbContext, merchantAccountService, cancellationToken),
                    "stock" => await GetStockReportAsync(locationId, inventoryDbContext, catalogDbContext, currentUser, reportingOptions, cancellationToken, requestedPage, requestedPageSize, forExport: exportAllRows),
                    "operations" => await GetOperationsReportAsync(from, to, operationType, operationsDbContext, catalogDbContext, currentUser, reportingOptions, cancellationToken, requestedPage, requestedPageSize, forExport: exportAllRows),
                    "payments" => await GetPaymentsReportAsync(operationsDbContext, paymentsDbContext, merchantAccountService, reportingOptions, cancellationToken, requestedPage, requestedPageSize, forExport: exportAllRows),
                    "supply" => await GetSupplyLandedCostReportAsync(from, to, status, operationsDbContext, catalogDbContext, currentUser, reportingOptions, cancellationToken, requestedPage, requestedPageSize, forExport: exportAllRows),
                    "merchant-balances" => await GetMerchantBalancesReportAsync(crmDbContext, merchantAccountService, reportingOptions, cancellationToken, requestedPage, requestedPageSize, forExport: exportAllRows),
                    "merchant-expiry-recalls" => await GetMerchantExpiryRecallReportAsync(merchantBatchHistoryService, operationsDbContext, catalogDbContext, crmDbContext, reportingOptions, cancellationToken, requestedPage, requestedPageSize, forExport: exportAllRows),
                    _ => Results.NotFound()
                };

                if (queryResult is IValueHttpResult sourceResult && exportAllRows && GetReportSourceRowCount(sourceResult.Value) is { } sourceCount && sourceCount > reportingOptions.Value.MaxExportRows)
                {
                    return (Result: Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["rows"] = [$"This export contains more than {reportingOptions.Value.MaxExportRows} source rows. Narrow the selected filters."]
                    }), Document: (DocumentModel?)null);
                }

                return queryResult is IStatusCodeHttpResult { StatusCode: >= 400 }
                    ? (Result: queryResult, Document: (DocumentModel?)null)
                    : queryResult is IValueHttpResult valueResult && valueResult.Value is not null
                    ? (Result: queryResult, Document: BuildAnalyticalDocument(key, UnwrapReportPage(valueResult.Value), documentLanguage, currentUser.Role, clock.UtcNow, selectedGrouping))
                    : (Result: queryResult, Document: (DocumentModel?)null);
            },
            cancellationToken,
            paymentsDbContext,
            financeDbContext,
            inventoryDbContext,
            catalogDbContext,
            crmDbContext);

        if (snapshot.Document is null)
        {
            return snapshot.Result;
        }

        if (exportAllRows && snapshot.Document.Metadata.RowCount > reportingOptions.Value.MaxExportRows)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["rows"] = [$"This export contains more than {reportingOptions.Value.MaxExportRows} rows. Narrow the selected filters."]
            });
        }

        var document = snapshot.Document;
        var job = await documentJobs.CreateAsync(document, exportFormat, currentUser, httpRequest.Headers["Idempotency-Key"].FirstOrDefault(), cancellationToken);
        var reportType = $"{key}.{FormatValue(exportFormat)}";
        await LogExportAsync(reportingDbContext, currentUser, clock, reportType, $"download://reports/{key}/export", cancellationToken);
        if (job.Status != "Ready") return Results.Accepted($"/api/v1/reports/document-jobs/{job.Id}", job);
        var ready = await documentJobs.GetForRequesterAsync(job.Id, currentUser, cancellationToken);
        return ready?.Content is not null
            ? Results.File(ready.Content, ready.ContentType ?? "application/octet-stream", ready.FileName ?? $"{key}.{FormatValue(exportFormat)}")
            : Results.Problem("The report file is not available.");
    }

    private static int? GetReportSourceRowCount(object? value) => value switch
    {
        PagedResult<StockReportRow> page => page.TotalCount,
        PagedResult<OperationReportRow> page => page.TotalCount,
        PagedResult<PaymentReportRow> page => page.TotalCount,
        PagedResult<SupplyLandedCostReportRow> page => page.TotalCount,
        PagedResult<MerchantBalanceReportRow> page => page.TotalCount,
        PagedResult<MerchantExpiryRecallReportRow> page => page.TotalCount,
        _ => null
    };

    private static IResult TooManySourceRows(int maximum) => Results.ValidationProblem(new Dictionary<string, string[]>
    {
        ["rows"] = [$"This export contains more than {maximum} source rows. Narrow the selected filters."]
    });

    private static IResult? ValidateItemGrouping(string? value, string key, out ReportItemGroupingLevel level)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            level = default;
            return RequiredItemGrouping(key);
        }
        if (ReportItemHierarchy.TryParse(value, out level)) return null;
        return Results.ValidationProblem(new Dictionary<string, string[]>
        {
            ["groupingLevel"] = ["Grouping level must be product, productBatch, sku, or skuBatch."]
        });
    }

    private static async Task<IResult> GetDocumentExportJobAsync(Guid id, DocumentExportJobService documentJobs, ICurrentUser currentUser, CancellationToken cancellationToken)
    {
        var job = await documentJobs.GetForRequesterAsync(id, currentUser, cancellationToken);
        return job is null ? Results.NotFound() : Results.Ok(new DocumentExportJobResponse(job.Id, job.Status, job.RowCount, job.CreatedAt, job.ExpiresAt, job.FileName, job.Error));
    }

    private static async Task<IResult> DownloadDocumentExportJobAsync(Guid id, DocumentExportJobService documentJobs, ICurrentUser currentUser, CancellationToken cancellationToken)
    {
        var job = await documentJobs.GetForRequesterAsync(id, currentUser, cancellationToken);
        if (job is null) return Results.NotFound();
        if (job.Status != "Ready" || job.Content is null) return Results.Conflict(new { status = job.Status, detail = job.Error ?? "The document is still being prepared." });
        return Results.File(job.Content, job.ContentType ?? "application/octet-stream", job.FileName ?? "report");
    }

    private static async Task<IResult> CreateDocumentExportAsync(
        DocumentModel document,
        ExportFormat format,
        string reportType,
        string generatedUrl,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        DocumentExportJobService documentJobs,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        var job = await documentJobs.CreateAsync(document, format, currentUser, httpRequest.Headers["Idempotency-Key"].FirstOrDefault(), cancellationToken);
        await LogExportAsync(reportingDbContext, currentUser, clock, reportType, generatedUrl, cancellationToken);
        if (job.Status != "Ready") return Results.Accepted($"/api/v1/reports/document-jobs/{job.Id}", job);
        var ready = await documentJobs.GetForRequesterAsync(job.Id, currentUser, cancellationToken);
        return ready?.Content is not null
            ? Results.File(ready.Content, ready.ContentType ?? "application/octet-stream", ready.FileName ?? $"{document.Metadata.DocumentKey}.{FormatValue(format)}")
            : Results.Problem("The document file is not available.");
    }

    private static async Task<IResult> ExportDocumentAsync(
        string key,
        Guid id,
        string? format,
        string? language,
        string? groupingLevel,
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        CrmDbContext crmDbContext,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        IdentityDbContext identityDbContext,
        ReportingDbContext reportingDbContext,
        MerchantAccountService merchantAccountService,
        IReportCatalog reportCatalog,
        IDocumentExportService exportService,
        ICurrentUser currentUser,
        IClock clock,
        DocumentExportJobService documentJobs,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        if (!reportCatalog.TryGet(key, out var descriptor) || !descriptor.IsDocument)
        {
            return Results.NotFound();
        }
        if (!CanAccessReport(currentUser.Role, key))
        {
            return Results.Forbid();
        }
        if (!ReportingServiceCollectionExtensions.TryParseFormat(format, out var requestedFormat) || !descriptor.Formats.Contains(requestedFormat))
        {
            return InvalidExportFormat();
        }
        if (!ReportingServiceCollectionExtensions.TryParseLanguage(language, out var requestedLanguage) || !descriptor.Languages.Contains(requestedLanguage))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["language"] = ["Language must be ar, en, or bi."] });
        }
        ReportItemGroupingLevel? selectedGrouping = null;
        if (descriptor.GroupingLevels.Count > 0 && string.IsNullOrWhiteSpace(groupingLevel))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["groupingLevel"] = ["Choose a product grouping level before exporting this item-level document."] });
        if (!string.IsNullOrWhiteSpace(groupingLevel))
        {
            if (!ReportItemHierarchy.TryParse(groupingLevel, out var parsedGrouping))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["groupingLevel"] = ["Grouping level must be product, productBatch, sku, or skuBatch."] });
            if (!descriptor.GroupingLevels.Contains(parsedGrouping))
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["groupingLevel"] = ["This document does not contain supported item-level detail."] });
            selectedGrouping = parsedGrouping;
        }

        return key.ToLowerInvariant() switch
        {
            "operation-bill" => await GetOperationBillPdfAsync(id, language, format, selectedGrouping?.ToQueryValue(), operationsDbContext, paymentsDbContext, crmDbContext, inventoryDbContext, catalogDbContext, identityDbContext, reportingDbContext, merchantAccountService, currentUser, clock, exportService, documentJobs, httpRequest, cancellationToken),
            "payment-receipt" or "cash-receipt" => await GetPaymentReceiptPdfAsync(id, language, format, paymentsDbContext, operationsDbContext, crmDbContext, identityDbContext, reportingDbContext, merchantAccountService, currentUser, clock, exportService, documentJobs, httpRequest, cancellationToken),
            "supply-landed-cost" => await GetSupplyLandedCostPdfAsync(id, language, format, selectedGrouping?.ToQueryValue(), operationsDbContext, catalogDbContext, identityDbContext, reportingDbContext, currentUser, clock, exportService, documentJobs, httpRequest, cancellationToken),
            "merchant-statement" => await GetMerchantStatementPdfAsync(id, language, format, null, null, crmDbContext, operationsDbContext, paymentsDbContext, identityDbContext, reportingDbContext, merchantAccountService, currentUser, clock, exportService, documentJobs, httpRequest, cancellationToken),
            "stocktake-summary" => await GetStocktakeSummaryPdfAsync(id, language, format, selectedGrouping?.ToQueryValue(), operationsDbContext, catalogDbContext, inventoryDbContext, identityDbContext, reportingDbContext, currentUser, clock, exportService, documentJobs, httpRequest, cancellationToken),
            _ => Results.NotFound()
        };
    }

    private static async Task<IResult> GetFinancialSummaryAsync(
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        FinanceDbContext financeDbContext,
        MerchantAccountService merchantAccountService,
        CancellationToken cancellationToken)
    {
        var operationEffects = await operationsDbContext.OperationLogs.AsNoTracking()
            .Where(operation => !operation.IsDeleted &&
                ((operation.OperationType == "WholesaleSale" || operation.OperationType == "RetailSale") && operation.Status == Completed ||
                 operation.OperationType == "Return" && operation.Status == "Confirmed"))
            .Select(operation => new
            {
                operation.Id,
                Effect = (operation.RecordKind == "Reversal" ? -1m : 1m) *
                    (operation.OperationType == "Return"
                        ? -(operation.OperationLines.Sum(line => (decimal?)line.LineTotal) ?? 0m)
                        : operation.OperationLines.Sum(line => (decimal?)line.LineTotal) ?? 0m)
            })
            .ToListAsync(cancellationToken);
        var operationNet = operationEffects.Sum(value => value.Effect);

        // Treasury metrics are derived from the immutable Finance ledger rather
        // than mutable payment projections.
        var ledgerRows = await financeDbContext.FinanceLedgerEntries.AsNoTracking()
            .Include(value => value.FinanceAccount)
            .Where(value => value.Status == "Posted")
            .Select(value => new { value.Direction, value.Amount, value.SourceType, AccountType = value.FinanceAccount.Type })
            .ToListAsync(cancellationToken);
        var actualCollected = ledgerRows
            .Where(value => value.Direction == "Credit" && value.SourceType is "MerchantCollection" or "CashRecord" or "InstallmentSubLog")
            .Sum(value => value.Amount);
        var merchantIds = await paymentsDbContext.MerchantReceivableAccounts.AsNoTracking()
            .Select(value => value.MerchantId).ToArrayAsync(cancellationToken);
        var merchantProjections = await merchantAccountService.GetSettlementProjectionsAsync(merchantIds, cancellationToken);
        var openingRemaining = merchantProjections.Values.Sum(value => value.OpeningRemaining);
        var merchantRemaining = merchantProjections.Values.Sum(value => value.AmountDue);
        var cashExpected = ledgerRows.Where(value => value.AccountType == FinanceLedgerService.CashOnHand).Sum(value => value.Direction == "Credit" ? value.Amount : -value.Amount);
        var bankExpected = ledgerRows.Where(value => value.AccountType == FinanceLedgerService.BankAccount).Sum(value => value.Direction == "Credit" ? value.Amount : -value.Amount);
        var walletExpected = ledgerRows.Where(value => value.AccountType == FinanceLedgerService.Wallet).Sum(value => value.Direction == "Credit" ? value.Amount : -value.Amount);

        return Results.Ok(new FinancialSummaryResponse(operationNet, actualCollected, merchantRemaining, openingRemaining, merchantRemaining - openingRemaining, cashExpected, bankExpected, walletExpected));
    }
    private static async Task<IResult> GetStockReportAsync(
        Guid? locationId,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken,
        int page = 1,
        int pageSize = 50,
        string? sortBy = null,
        string? sortDirection = null,
        bool forExport = false)
    {
        if (string.Equals(currentUser.Role, LenseeRoles.Accountant, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Forbid();
        }

        if (string.Equals(currentUser.Role, LenseeRoles.WarehouseClerk, StringComparison.OrdinalIgnoreCase) &&
            (!currentUser.LocationId.HasValue || (locationId.HasValue && locationId != currentUser.LocationId)))
        {
            return Results.Forbid();
        }

        var effectiveLocationId = string.Equals(currentUser.Role, LenseeRoles.WarehouseClerk, StringComparison.OrdinalIgnoreCase)
            ? currentUser.LocationId
            : locationId;
        var query = inventoryDbContext.StockBalances
            .Include(balance => balance.Location)
            .AsNoTracking()
            .AsQueryable();

        if (effectiveLocationId.HasValue)
        {
            query = query.Where(balance => balance.LocationId == effectiveLocationId.Value);
        }

        var request = NormalizeReportPage(page, pageSize, forExport ? reportingOptions.Value.MaxExportRows + 1 : reportingOptions.Value.MaxPageSize, forExport);
        var total = await query.CountAsync(cancellationToken);
        var allBalances = await query.ToListAsync(cancellationToken);
        var sortSkuIds = allBalances.Select(balance => balance.SkuId).Distinct().ToArray();
        var sortSkus = await catalogDbContext.Skus.AsNoTracking()
            .Where(sku => sortSkuIds.Contains(sku.Id))
            .Select(sku => new { sku.Id, ProductName = sku.Product.Name, sku.ColorName, sku.PowerSign, sku.PowerValue, sku.Size, sku.SkuCode })
            .ToDictionaryAsync(sku => sku.Id, cancellationToken);
        var balances = allBalances
            .OrderBy(balance => balance.Location.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(balance => sortSkus.TryGetValue(balance.SkuId, out var sku) ? sku.ProductName : "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(balance => sortSkus.TryGetValue(balance.SkuId, out var sku) ? sku.ColorName : "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(balance => sortSkus.TryGetValue(balance.SkuId, out var sku) && (sku.PowerValue.HasValue || !string.IsNullOrWhiteSpace(sku.Size)) ? 0 : 1)
            .ThenBy(balance => sortSkus.TryGetValue(balance.SkuId, out var sku) && sku.PowerValue.HasValue
                ? (sku.PowerSign == "-" ? -Math.Abs(sku.PowerValue.Value) : Math.Abs(sku.PowerValue.Value)) : ParseReportSize(sku?.Size))
            .ThenBy(balance => sortSkus.TryGetValue(balance.SkuId, out var sku) ? sku.Size : "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(balance => sortSkus.TryGetValue(balance.SkuId, out var sku) ? sku.SkuCode : "", StringComparer.OrdinalIgnoreCase)
            .ThenBy(balance => balance.SkuId)
            .Skip(request.Skip)
            .Take(request.PageSize)
            .ToList();

        var skuIds = balances.Select(balance => balance.SkuId).Distinct().ToArray();
        var loosePieces = await inventoryDbContext.OpenedPieceLots
            .Where(lot => skuIds.Contains(lot.SkuId) && (!effectiveLocationId.HasValue || lot.LocationId == effectiveLocationId.Value))
            .GroupBy(lot => new { lot.LocationId, lot.SkuId })
            .Select(group => new { group.Key.LocationId, group.Key.SkuId, LoosePieces = group.Sum(lot => lot.LoosePieceQuantity) })
            .ToDictionaryAsync(value => (value.LocationId, value.SkuId), value => value.LoosePieces, cancellationToken);
        var batches = await inventoryDbContext.InventoryBatches
            .AsNoTracking()
            .Where(batch => skuIds.Contains(batch.SkuId) && (!effectiveLocationId.HasValue || batch.LocationId == effectiveLocationId.Value))
            .Select(batch => new { batch.Id, batch.LocationId, batch.SkuId, batch.LotNumber, batch.ExpiryDate, batch.Quantity, batch.IsQuarantined })
            .ToListAsync(cancellationToken);
        var batchPieces = await inventoryDbContext.OpenedPieceLots
            .AsNoTracking()
            .Where(lot => skuIds.Contains(lot.SkuId) && (!effectiveLocationId.HasValue || lot.LocationId == effectiveLocationId.Value))
            .GroupBy(lot => new { lot.LocationId, lot.SkuId, lot.SourceBatchId, lot.LotNumber, lot.BatchExpiryDate })
            .Select(group => new { group.Key.LocationId, group.Key.SkuId, group.Key.SourceBatchId, group.Key.LotNumber, group.Key.BatchExpiryDate, LoosePieces = group.Sum(lot => lot.LoosePieceQuantity) })
            .ToListAsync(cancellationToken);
        var activeLooseHolds = await (from allocation in inventoryDbContext.StockPieceReservationAllocations.AsNoTracking()
                                      join reservation in inventoryDbContext.StockPieceReservations.AsNoTracking() on allocation.ReservationId equals reservation.Id
                                      where reservation.Status == "Active" && allocation.SourceKind == "OpenedPieceLot" && skuIds.Contains(reservation.SkuId) &&
                                            (!effectiveLocationId.HasValue || reservation.LocationId == effectiveLocationId.Value)
                                      group allocation by new { reservation.LocationId, reservation.SkuId } into grouped
                                      select new { grouped.Key.LocationId, grouped.Key.SkuId, HeldPieces = grouped.Sum(value => value.PieceQuantity) })
            .ToDictionaryAsync(value => (value.LocationId, value.SkuId), value => value.HeldPieces, cancellationToken);
        var skus = await catalogDbContext.Skus
            .Include(sku => sku.Product)
            .Where(sku => skuIds.Contains(sku.Id))
            .ToDictionaryAsync(sku => sku.Id, cancellationToken);

        var rows = balances.Select(balance =>
        {
            skus.TryGetValue(balance.SkuId, out var sku);
            loosePieces.TryGetValue((balance.LocationId, balance.SkuId), out var loosePieceQuantity);
            activeLooseHolds.TryGetValue((balance.LocationId, balance.SkuId), out var heldLoosePieceQuantity);
            var missingSkuSuffix = balance.SkuId.ToString("N")[..8].ToUpperInvariant();
            var productId = sku?.Product.Id ?? balance.SkuId;
            var productName = sku?.Product.Name ?? $"Uncatalogued product [{missingSkuSuffix}]";
            var skuCode = sku?.SkuCode ?? $"Missing SKU [{missingSkuSuffix}]";
            var piecesPerPack = sku?.Product.PiecesPerPack;
            var skuBatches = batches.Where(item => item.LocationId == balance.LocationId && item.SkuId == balance.SkuId).ToArray();
            var skuBatchPieces = batchPieces.Where(item => item.LocationId == balance.LocationId && item.SkuId == balance.SkuId).ToArray();
            var normalBatchPacks = skuBatches.Where(item => !item.IsQuarantined).Sum(item => item.Quantity);
            var balancePackQuantity = balance.AvailableQty + balance.ReservedInWarehouseQty + balance.ReservedWithRepQty;
            var missingNormalPacks = Math.Max(0, balancePackQuantity - normalBatchPacks);
            var batchBalanceMismatch = normalBatchPacks > balancePackQuantity;
            var quarantinedPacks = skuBatches.Where(item => item.IsQuarantined).Sum(item => item.Quantity);
            var detailItems = new List<ReportItemDetail>();
            foreach (var batch in skuBatches)
            {
                var opened = skuBatchPieces.Where(item => item.SourceBatchId == batch.Id).Sum(item => item.LoosePieces);
                detailItems.Add(new ReportItemDetail(productId, productName, balance.SkuId, skuCode, string.Join(" · ", new[] { sku?.ColorName, sku?.PowerValue.HasValue == true ? $"{sku.PowerSign}{sku.PowerValue.Value.ToString(CultureInfo.InvariantCulture)}" : null, sku?.Size }.Where(value => !string.IsNullOrWhiteSpace(value))),
                    balance.LocationId, balance.Location.Name, batch.LotNumber, batch.ExpiryDate, batch.Quantity,
                    0, opened, piecesPerPack.HasValue ? batch.Quantity * piecesPerPack.Value + opened : opened,
                    null, null, piecesPerPack.HasValue || batch.Quantity == 0, null, null, null, null, null, null, null, null,
                    piecesPerPack.HasValue ? "pieces" : null, null, batch.IsQuarantined, string.IsNullOrWhiteSpace(batch.LotNumber), true));
            }
            foreach (var opened in skuBatchPieces.Where(item => skuBatches.All(batch => batch.Id != item.SourceBatchId) && item.LoosePieces > 0))
            {
                detailItems.Add(new ReportItemDetail(productId, productName, balance.SkuId, skuCode, string.Join(" · ", new[] { sku?.ColorName, sku?.PowerValue.HasValue == true ? $"{sku.PowerSign}{sku.PowerValue.Value.ToString(CultureInfo.InvariantCulture)}" : null, sku?.Size }.Where(value => !string.IsNullOrWhiteSpace(value))),
                    balance.LocationId, balance.Location.Name, opened.LotNumber, opened.BatchExpiryDate, 0, 0, opened.LoosePieces, opened.LoosePieces,
                    null, null, true, null, null, null, null, null, null, null, null, "piece", null, false, true, true));
            }
            if (missingNormalPacks > 0)
            {
                detailItems.Add(new ReportItemDetail(productId, productName, balance.SkuId, skuCode, string.Join(" · ", new[] { sku?.ColorName, sku?.PowerValue.HasValue == true ? $"{sku.PowerSign}{sku.PowerValue.Value.ToString(CultureInfo.InvariantCulture)}" : null, sku?.Size }.Where(value => !string.IsNullOrWhiteSpace(value))),
                    balance.LocationId, balance.Location.Name, null, null, missingNormalPacks, 0, 0,
                    piecesPerPack.HasValue ? missingNormalPacks * piecesPerPack.Value : 0,
                    null, null, piecesPerPack.HasValue, null, null, null, null, null, null, null, null,
                    piecesPerPack.HasValue ? "pieces" : null, null, false, true, true));
            }
            var totalPieces = detailItems.Sum(item => item.PhysicalPieces);
            var totalBoxes = detailItems.Sum(item => item.Boxes);
            var totalLoose = detailItems.Sum(item => item.LoosePieces);
            var totalPacks = totalBoxes;
            var conversionComplete = piecesPerPack.HasValue || totalPacks == 0;
            if (batchBalanceMismatch)
                detailItems = detailItems.Select(item => item with { HasBatchBalanceMismatch = true }).ToList();
            var summaryItem = new ReportItemDetail(productId, productName, balance.SkuId, skuCode, string.Join(" · ", new[] { sku?.ColorName, sku?.PowerValue.HasValue == true ? $"{sku.PowerSign}{sku.PowerValue.Value.ToString(CultureInfo.InvariantCulture)}" : null, sku?.Size }.Where(value => !string.IsNullOrWhiteSpace(value))),
                balance.LocationId, balance.Location.Name, null, null, totalBoxes, 0, totalLoose, totalPieces,
                piecesPerPack.HasValue ? (balance.ReservedInWarehouseQty + balance.ReservedWithRepQty) * piecesPerPack.Value + heldLoosePieceQuantity : null,
                piecesPerPack.HasValue ? balance.AvailableQty * piecesPerPack.Value + Math.Max(0, loosePieceQuantity - heldLoosePieceQuantity) : null,
                conversionComplete, null, null, null, null, null, null, null, null,
                piecesPerPack.HasValue ? "pieces" : null, null, false, false, false,
                piecesPerPack.HasValue ? quarantinedPacks * piecesPerPack.Value : (int?)null,
                batchBalanceMismatch);
            var items = new[] { summaryItem }.Concat(detailItems).ToArray();
            return new StockReportRow(
                balance.LocationId,
                balance.Location.Name,
                balance.Location.LocationType,
                balance.SkuId,
                skuCode,
                productName,
                balance.AvailableQty,
                balance.ReservedInWarehouseQty,
                balance.ReservedWithRepQty,
                balance.TargetQty,
                balance.LastUpdated,
                sku?.ColorName,
                sku?.Product.PiecesPerPack,
                loosePieceQuantity,
                sku?.Product.ProductType,
                items);
        }).ToList();

        return Results.Ok(new PagedResult<StockReportRow>(rows, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> GetStockCsvAsync(
        Guid? locationId,
        string? language,
        string? groupingLevel,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken)
    {
        if (ValidateItemGrouping(groupingLevel, "stock", out var selectedGrouping) is { } groupingError) return groupingError;
        var result = await GetStockReportAsync(locationId, inventoryDbContext, catalogDbContext, currentUser, reportingOptions, cancellationToken, 1, reportingOptions.Value.MaxExportRows + 1, forExport: true);
        if (result is IValueHttpResult { Value: PagedResult<StockReportRow> rows })
        {
            if (rows.TotalCount > reportingOptions.Value.MaxExportRows) return TooManySourceRows(reportingOptions.Value.MaxExportRows);
            return await ExportLegacyCsvAsync("stock", rows.Items.ToList(), language, reportingDbContext, currentUser, clock, exportService, reportingOptions, cancellationToken, selectedGrouping);
        }

        return result;
    }
    private static async Task<IResult> GetOperationsReportAsync(
        DateTime? from,
        DateTime? to,
        string? operationType,
        OperationsDbContext operationsDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken,
        int page = 1,
        int pageSize = 50,
        string? sortBy = null,
        string? sortDirection = null,
        bool forExport = false)
    {
        if (from.HasValue && to.HasValue && from.Value > to.Value)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["dateRange"] = ["From must be earlier than or equal to To."] });
        }
        if (!string.IsNullOrWhiteSpace(operationType) && !OperationTypes.Contains(operationType.Trim()))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["operationType"] = ["Operation type is not valid."] });
        }
        var allowedSorts = new HashSet<string>(StringComparer.Ordinal) { "createdAt", "operationNumber", "total", "quantity" };
        if (!TryNormalizeSort(sortBy, sortDirection, allowedSorts, "createdAt", out var normalizedSort, out var descending))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["sortBy"] = ["Sort field is not valid."] });
        }
        var query = operationsDbContext.OperationLogs
            .AsNoTracking()
            .Include(operation => operation.OperationLines)
            .Where(operation => !operation.IsDeleted && operation.OperationType != "Change" && operation.OperationType != "Reserve")
            .AsQueryable();

        if (from.HasValue)
        {
            query = query.Where(operation => operation.CreatedAt >= from.Value);
        }
        if (to.HasValue)
        {
            query = query.Where(operation => operation.CreatedAt <= to.Value);
        }
        if (!string.IsNullOrWhiteSpace(operationType))
        {
            query = query.Where(operation => operation.OperationType == operationType.Trim());
        }

        var request = NormalizeReportPage(page, pageSize, forExport ? reportingOptions.Value.MaxExportRows + 1 : reportingOptions.Value.MaxPageSize, forExport);
        var total = await query.CountAsync(cancellationToken);
        var ordered = normalizedSort switch
        {
            "operationNumber" => descending ? query.OrderByDescending(operation => operation.OperationNumber) : query.OrderBy(operation => operation.OperationNumber),
            "total" => descending ? query.OrderByDescending(operation => operation.OperationLines.Sum(line => line.LineTotal)) : query.OrderBy(operation => operation.OperationLines.Sum(line => line.LineTotal)),
            "quantity" => descending ? query.OrderByDescending(operation => operation.OperationLines.Sum(line => line.Quantity)) : query.OrderBy(operation => operation.OperationLines.Sum(line => line.Quantity)),
            _ => descending ? query.OrderByDescending(operation => operation.CreatedAt) : query.OrderBy(operation => operation.CreatedAt)
        };
        var operations = await ordered
            .Skip(request.Skip)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);

        var operationSkuIds = operations.SelectMany(operation => operation.OperationLines).Select(line => line.SkuId).Distinct().ToArray();
        var productBySku = await catalogDbContext.Skus.AsNoTracking()
            .Where(sku => operationSkuIds.Contains(sku.Id))
            .Select(sku => new { sku.Id, sku.ProductId })
            .ToDictionaryAsync(sku => sku.Id, cancellationToken);

        var rows = operations.Select(operation => new OperationReportRow(
            operation.Id,
            operation.OperationNumber,
            operation.ExternalReference,
            operation.OperationType,
            operation.Status,
            operation.ClientId,
            operation.ClientName,
            operation.PaymentMethod,
            operation.OperationLines.Sum(line => line.Quantity),
            operation.OperationLines.Sum(line => line.BonusQuantity),
            operation.OperationLines.Sum(line => line.LineTotal),
            operation.CreatedAt,
            operation.ConfirmedAt)
        {
            Items = operation.OperationLines.Select(line => ToReportItemDetail(operation, line, currentUser.Role, productBySku.GetValueOrDefault(line.SkuId)?.ProductId)).ToArray()
        }).ToList();

        return Results.Ok(new PagedResult<OperationReportRow>(rows, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> GetOperationsCsvAsync(
        DateTime? from,
        DateTime? to,
        string? operationType,
        string? language,
        string? groupingLevel,
        OperationsDbContext operationsDbContext,
        CatalogDbContext catalogDbContext,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken)
    {
        if (ValidateItemGrouping(groupingLevel, "operations", out var selectedGrouping) is { } groupingError) return groupingError;
        var result = await GetOperationsReportAsync(from, to, operationType, operationsDbContext, catalogDbContext, currentUser, reportingOptions, cancellationToken, 1, reportingOptions.Value.MaxExportRows + 1, forExport: true);
        if (result is IValueHttpResult { Value: PagedResult<OperationReportRow> rows })
        {
            if (rows.TotalCount > reportingOptions.Value.MaxExportRows) return TooManySourceRows(reportingOptions.Value.MaxExportRows);
            return await ExportLegacyCsvAsync("operations", rows.Items.ToList(), language, reportingDbContext, currentUser, clock, exportService, reportingOptions, cancellationToken, selectedGrouping);
        }

        return result;
    }
    private static async Task<IResult> GetPaymentsReportAsync(
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        MerchantAccountService merchantAccountService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken,
        int page = 1,
        int pageSize = 50,
        string? sortBy = null,
        string? sortDirection = null,
        bool forExport = false,
        string? search = null)
    {
        var allowedSorts = new HashSet<string>(StringComparer.Ordinal) { "lastModifiedAt", "totalAmount" };
        if (!TryNormalizeSort(sortBy, sortDirection, allowedSorts, "lastModifiedAt", out var normalizedSort, out var descending))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["sortBy"] = ["Sort field is not valid."] });
        }
        var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var lower = term?.ToLowerInvariant();
        var resolved = term is null ? null : await PaymentReferenceService.ResolveRecordAsync(paymentsDbContext, term, cancellationToken);
        Guid[] opFilter = [];
        if (lower is not null)
        {
            var matchedOpIds = await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(op => !op.IsDeleted && op.OperationNumber.ToLower().Contains(lower))
                .Select(op => op.Id)
                .ToListAsync(cancellationToken);
            matchedOpIds.AddRange(await paymentsDbContext.CashRecords.AsNoTracking()
                .Where(c => c.OperationId.HasValue && (c.Reference.ToLower().Contains(lower) || (c.TransactionReference != null && c.TransactionReference.ToLower().Contains(lower))))
                .Select(c => c.OperationId!.Value)
                .ToListAsync(cancellationToken));
            if (resolved is not null)
            {
                matchedOpIds.AddRange(await PaymentReferenceService.GetLinkedOperationIdsAsync(paymentsDbContext, resolved, cancellationToken));
            }
            opFilter = matchedOpIds.Distinct().ToArray();
        }

        // Model A: Unified real payment activity = OtherPayments (MainPaymentLogs where MerchantId == null)
        // + Merchant Collections (MerchantAccountCollectionDrafts, COL-*).
        // If searching an explicit legacy PAY-* reference, allow matching that legacy row read-only.
        var explicitLegacyPayId = resolved is { Kind: "PAY" } ? resolved.Id : (Guid?)null;
        var query = paymentsDbContext.MainPaymentLogs
            .Include(log => log.InstallmentSubLogs)
            .Where(log => !log.IsDeleted && (log.MerchantId == null || (explicitLegacyPayId.HasValue && log.Id == explicitLegacyPayId.Value)))
            .AsQueryable();
        var draftQuery = paymentsDbContext.MerchantAccountCollectionDrafts.AsNoTracking()
            .Include(draft => draft.Account)
            .AsQueryable();

        if (lower is not null)
        {
            var resolvedId = resolved?.Id;
            query = query.Where(log =>
                (resolvedId.HasValue && log.Id == resolvedId.Value) ||
                log.Reference.ToLower().Contains(lower) ||
                opFilter.Contains(log.OperationId) ||
                log.InstallmentSubLogs.Any(sub =>
                    sub.Reference.ToLower().Contains(lower) ||
                    (sub.TransactionReference != null && sub.TransactionReference.ToLower().Contains(lower))));
            draftQuery = draftQuery.Where(draft =>
                (resolvedId.HasValue && draft.Id == resolvedId.Value) ||
                draft.Reference.ToLower().Contains(lower) ||
                (draft.TransactionReference != null && draft.TransactionReference.ToLower().Contains(lower)) ||
                (draft.SourceOperationId.HasValue && opFilter.Contains(draft.SourceOperationId.Value)));
        }

        var request = NormalizeReportPage(page, pageSize, forExport ? reportingOptions.Value.MaxExportRows + 1 : reportingOptions.Value.MaxPageSize, forExport);
        var logs = await query.ToListAsync(cancellationToken);
        var drafts = await draftQuery.ToListAsync(cancellationToken);

        var operationIds = logs.Select(log => log.OperationId)
            .Concat(drafts.Where(draft => draft.SourceOperationId.HasValue).Select(draft => draft.SourceOperationId!.Value))
            .Distinct()
            .ToArray();
        var operationContexts = operationIds.Length == 0
            ? new Dictionary<Guid, (string OperationNumber, Guid? ClientId, string Status, string OperationType, decimal DeliveryFee, decimal CodCharge)>()
            : await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(operation => operationIds.Contains(operation.Id))
                .ToDictionaryAsync(operation => operation.Id, operation => (
                    operation.OperationNumber, operation.ClientId, operation.Status, operation.OperationType,
                    operation.DeliveryFee, operation.CodCharge), cancellationToken);
        var logIds = logs.Select(log => log.Id).ToArray();
        var entitlements = operationIds.Length == 0 ? [] : await PaymentReadState.LoadEntitlementsAsync(paymentsDbContext, operationIds, cancellationToken);
        var cashByOperation = operationIds.Length == 0
            ? new Dictionary<Guid, IReadOnlyList<CashRecord>>()
            : (await paymentsDbContext.CashRecords
                .Where(record => record.OperationId.HasValue && operationIds.Contains(record.OperationId.Value))
                .ToListAsync(cancellationToken))
                .GroupBy(record => record.OperationId!.Value)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<CashRecord>)group.ToList());
        var adjustmentsByLog = logIds.Length == 0
            ? new Dictionary<Guid, IReadOnlyList<FinancialAdjustment>>()
            : (await paymentsDbContext.FinancialAdjustments
                .Where(adjustment => adjustment.PaymentLogId.HasValue && logIds.Contains(adjustment.PaymentLogId.Value))
                .ToListAsync(cancellationToken))
                .GroupBy(adjustment => adjustment.PaymentLogId!.Value)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<FinancialAdjustment>)group.ToList());
        var merchantIds = logs
            .Select(log => log.MerchantId ?? (operationContexts.TryGetValue(log.OperationId, out var opCtx) ? opCtx.ClientId : null))
            .Where(value => value.HasValue).Select(value => value!.Value).Distinct().ToArray();
        IReadOnlyDictionary<Guid, MerchantAccountSettlementProjection> merchantProjections = merchantIds.Length == 0
            ? new Dictionary<Guid, MerchantAccountSettlementProjection>()
            : await merchantAccountService.GetSettlementProjectionsAsync(merchantIds, cancellationToken);

        var combined = new List<PaymentReportRow>(logs.Count + drafts.Count);
        combined.AddRange(logs.Select(log =>
        {
            var balance = PaymentBalanceCalculator.Calculate(
                log,
                adjustmentsByLog.GetValueOrDefault(log.Id, []),
                cashByOperation.GetValueOrDefault(log.OperationId, []));
            var hasOperation = operationContexts.TryGetValue(log.OperationId, out var operation);
            var entitlement = entitlements.GetValueOrDefault(log.OperationId);
            var resolvedState = PaymentReadState.Resolve(log.Status, hasOperation ? operation.Status : null, entitlement);
            var merchantId = log.MerchantId ?? (hasOperation ? operation.ClientId : null);
            if (merchantId.HasValue && merchantProjections.TryGetValue(merchantId.Value, out var projection) &&
                projection.SettlementLiabilityByOperation.TryGetValue(log.OperationId, out var liability) &&
                projection.RemainingByOperation.TryGetValue(log.OperationId, out var remaining))
            {
                balance = balance with
                {
                    AdjustedAmount = liability,
                    ConfirmedCollections = Math.Max(liability - remaining, 0m),
                    RemainingAmount = remaining
                };
            }
            if ((hasOperation && operation.OperationType == "Return") ||
                (hasOperation && operation.Status == "FailedDelivery" && entitlement is { Status: not "Cancelled" }))
            {
                balance = balance with { RemainingAmount = 0m };
                resolvedState ??= "ReviewPending";
            }
            else if (resolvedState == "FailedDelivery")
                balance = balance with { RemainingAmount = 0m };
            else if (resolvedState is "Settled" or "RefundSettled" or "Cancelled")
                balance = balance with { RemainingAmount = 0m, RefundDue = 0m };
            var externalReferences = log.InstallmentSubLogs
                .Select(sub => PaymentReferenceService.FormatExternalTransactionReference(sub.PaymentMethod ?? log.PaymentMethod, sub.TransactionReference))
                .Concat(cashByOperation.GetValueOrDefault(log.OperationId, [])
                    .Select(record => PaymentReferenceService.FormatExternalTransactionReference(record.SubType, record.TransactionReference)))
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            return new PaymentReportRow(
                log.Id,
                log.OperationId,
                hasOperation ? operation.OperationNumber : null,
                merchantId,
                log.PaymentMethod,
                log.TotalAmount,
                balance.ConfirmedCollections,
                balance.RemainingAmount,
                log.Status,
                resolvedState ?? PaymentSettlementStatus(balance),
                log.AssignedTo,
                log.LastModifiedAt,
                balance.RefundDue)
            {
                Reference = log.Reference,
                RecordKind = "OtherPayment",
                ExternalTransactionReference = externalReferences.Length == 0 ? null : string.Join(", ", externalReferences),
                ReturnSettlementRemaining = entitlement?.Remaining,
                QuotedDeliveryFee = hasOperation && operation.DeliveryFee > 0m ? operation.DeliveryFee : null,
                QuotedCodCharge = hasOperation && operation.CodCharge > 0m ? operation.CodCharge : null
            };
        }));

        combined.AddRange(drafts.Select(draft =>
        {
            string? opNumber = draft.SourceOperationId.HasValue && operationContexts.TryGetValue(draft.SourceOperationId.Value, out var operation)
                ? operation.OperationNumber
                : null;
            var isConfirmed = string.Equals(draft.Status, "Confirmed", StringComparison.OrdinalIgnoreCase);
            var settlementStatus = isConfirmed ? "Settled" : (string.Equals(draft.Status, "Rejected", StringComparison.OrdinalIgnoreCase) ? "Cancelled" : "ReviewPending");
            return new PaymentReportRow(
                draft.Id,
                draft.SourceOperationId ?? Guid.Empty,
                opNumber,
                draft.Account.MerchantId,
                draft.PaymentMethod,
                draft.Amount,
                isConfirmed ? draft.Amount : 0m,
                0m,
                draft.Status,
                settlementStatus,
                draft.AssignedTo,
                draft.ConfirmedAt ?? draft.DraftedAt,
                0m)
            {
                Reference = draft.Reference,
                RecordKind = "MerchantCollection",
                ExternalTransactionReference = PaymentReferenceService.FormatExternalTransactionReference(draft.PaymentMethod, draft.TransactionReference)
            };
        }));

        var orderedRows = normalizedSort == "totalAmount"
            ? (descending ? combined.OrderByDescending(row => row.TotalAmount).ThenByDescending(row => row.LastModifiedAt) : combined.OrderBy(row => row.TotalAmount).ThenBy(row => row.LastModifiedAt))
            : (descending ? combined.OrderByDescending(row => row.LastModifiedAt).ThenByDescending(row => row.Id) : combined.OrderBy(row => row.LastModifiedAt).ThenBy(row => row.Id));
        var total = combined.Count;
        var rows = orderedRows.Skip(request.Skip).Take(request.PageSize).ToList();

        return Results.Ok(new PagedResult<PaymentReportRow>(rows, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> GetPaymentsCsvAsync(
        string? language,
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        MerchantAccountService merchantAccountService,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken)
    {
        var result = await GetPaymentsReportAsync(operationsDbContext, paymentsDbContext, merchantAccountService, reportingOptions, cancellationToken, 1, reportingOptions.Value.MaxExportRows + 1, forExport: true);
        if (result is IValueHttpResult { Value: PagedResult<PaymentReportRow> rows })
        {
            return await ExportLegacyCsvAsync("payments", rows.Items.ToList(), language, reportingDbContext, currentUser, clock, exportService, reportingOptions, cancellationToken);
        }

        return result;
    }
    private static async Task<IResult> GetSupplyLandedCostReportAsync(
        DateTime? from,
        DateTime? to,
        string? status,
        OperationsDbContext operationsDbContext,
        CatalogDbContext catalogDbContext,
        ICurrentUser currentUser,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken,
        int page = 1,
        int pageSize = 50,
        string? sortBy = null,
        string? sortDirection = null,
        bool forExport = false)
    {
        if (from.HasValue && to.HasValue && from.Value > to.Value)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["dateRange"] = ["From must be earlier than or equal to To."] });
        }
        if (!string.IsNullOrWhiteSpace(status) && !SupplyStatuses.Contains(status.Trim()))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["Supply status is not valid."] });
        }
        var query = operationsDbContext.SupplyShipments
            .Include(shipment => shipment.Lines)
            .Include(shipment => shipment.Costs)
            .Include(shipment => shipment.InventoryReceiptOperation)
            .AsNoTracking()
            .AsQueryable();

        if (from.HasValue)
        {
            query = query.Where(shipment => shipment.ShipmentDate >= from.Value);
        }

        if (to.HasValue)
        {
            query = query.Where(shipment => shipment.ShipmentDate <= to.Value);
        }

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(shipment => shipment.Status == status.Trim());
        }

        var allowedSorts = new HashSet<string>(StringComparer.Ordinal) { "shipmentDate", "shipmentNumber", "landedTotal" };
        if (!TryNormalizeSort(sortBy, sortDirection, allowedSorts, "shipmentDate", out var normalizedSort, out var descending))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["sortBy"] = ["Sort field is not valid."] });
        }

        var request = NormalizeReportPage(page, pageSize, forExport ? reportingOptions.Value.MaxExportRows + 1 : reportingOptions.Value.MaxPageSize, forExport);
        var total = await query.CountAsync(cancellationToken);
        var ordered = normalizedSort switch
        {
            "shipmentNumber" => descending ? query.OrderByDescending(shipment => shipment.ShipmentNumber) : query.OrderBy(shipment => shipment.ShipmentNumber),
            "landedTotal" => descending ? query.OrderByDescending(shipment => shipment.LandedTotal) : query.OrderBy(shipment => shipment.LandedTotal),
            _ => descending ? query.OrderByDescending(shipment => shipment.ShipmentDate) : query.OrderBy(shipment => shipment.ShipmentDate)
        };
        var shipments = await ordered
            .Skip(request.Skip)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);

        var skuIds = shipments.SelectMany(shipment => shipment.Lines).Select(line => line.SkuId).Distinct().ToArray();
        var skuProducts = await catalogDbContext.Skus.AsNoTracking()
            .Where(sku => skuIds.Contains(sku.Id))
            .Select(sku => new { sku.Id, sku.ProductId, sku.Product.PiecesPerPack, sku.ColorName, sku.PowerSign, sku.PowerValue, sku.Size })
            .ToDictionaryAsync(sku => sku.Id, cancellationToken);
        var rows = shipments.Select(shipment => new SupplyLandedCostReportRow(
            shipment.Id,
            shipment.ShipmentNumber,
            shipment.SupplierName,
            shipment.InvoiceNumber,
            shipment.ShipmentDate,
            shipment.Status,
            shipment.Lines.Sum(line => line.Quantity),
            shipment.ProductSubtotal,
            shipment.CostSubtotal,
            shipment.LandedTotal,
            shipment.InventoryReceiptOperationId,
            shipment.InventoryReceiptOperation?.OperationNumber)
        {
            HasImportCosts = shipment.Costs.Count > 0,
            Items = shipment.Lines.Select((line, index) =>
            {
                skuProducts.TryGetValue(line.SkuId, out var sku);
                var hasCompleteCostData = shipment.Costs.Count > 0 && shipment.Lines.Count > 0 && shipment.Lines.All(item => item.UnitPrice.HasValue);
                return ToSupplyItemDetail(line, sku?.ProductId, $"{shipment.ShipmentNumber} / line {index + 1}", sku?.ColorName, sku?.PowerSign, sku?.PowerValue, sku?.Size, hasCompleteCostData);
            }).ToArray()
        }).ToList();

        return Results.Ok(new PagedResult<SupplyLandedCostReportRow>(rows, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> GetSupplyLandedCostCsvAsync(
        DateTime? from,
        DateTime? to,
        string? status,
        string? language,
        string? groupingLevel,
        OperationsDbContext operationsDbContext,
        CatalogDbContext catalogDbContext,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken)
    {
        if (ValidateItemGrouping(groupingLevel, "supply", out var selectedGrouping) is { } groupingError) return groupingError;
        var result = await GetSupplyLandedCostReportAsync(from, to, status, operationsDbContext, catalogDbContext, currentUser, reportingOptions, cancellationToken, 1, reportingOptions.Value.MaxExportRows + 1, forExport: true);
        if (result is IValueHttpResult { Value: PagedResult<SupplyLandedCostReportRow> rows })
        {
            if (rows.TotalCount > reportingOptions.Value.MaxExportRows) return TooManySourceRows(reportingOptions.Value.MaxExportRows);
            return await ExportLegacyCsvAsync("supply", rows.Items.ToList(), language, reportingDbContext, currentUser, clock, exportService, reportingOptions, cancellationToken, selectedGrouping);
        }

        return result;
    }
    private static async Task<IResult> GetSupplyLandedCostPdfAsync(
        Guid id,
        string? language,
        string? format,
        string? groupingLevel,
        OperationsDbContext operationsDbContext,
        CatalogDbContext catalogDbContext,
        IdentityDbContext identityDbContext,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        DocumentExportJobService documentJobs,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        if (!TryResolveExportFormat(format, [ExportFormat.Pdf, ExportFormat.Excel], out var exportFormat)) return InvalidExportFormat();
        if (!ReportingServiceCollectionExtensions.TryParseLanguage(language, out var documentLanguage)) return InvalidDocumentLanguage();
        if (ValidateItemGrouping(groupingLevel, "supply-landed-cost", out var selectedGrouping) is { } groupingError) return groupingError;

        var shipment = await operationsDbContext.SupplyShipments
            .Include(value => value.Lines)
            .Include(value => value.Costs)
            .Include(value => value.HistoryLogs)
            .FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (shipment is null)
        {
            return Results.NotFound();
        }

        var receiptOperationNumber = shipment.InventoryReceiptOperationId.HasValue
            ? await operationsDbContext.OperationLogs
                .Where(operation => operation.Id == shipment.InventoryReceiptOperationId.Value && !operation.IsDeleted)
                .Select(operation => operation.OperationNumber)
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        var userLookup = await LoadUserLookupAsync(identityDbContext, shipment, cancellationToken);

        var summary = new List<PdfFact>
        {
            new("Shipment", shipment.ShipmentNumber),
            new("Supplier", shipment.SupplierName),
            new("Invoice", shipment.InvoiceNumber ?? "-"),
            new("Status", shipment.Status),
            new("Supplier product subtotal", shipment.Lines.Count > 0 && shipment.Lines.All(line => line.UnitPrice.HasValue)
                ? FormatMoney(shipment.ProductSubtotal) : Localized("Cost unavailable", documentLanguage)),
            new("Import cost total", shipment.Costs.Count > 0
                ? FormatMoney(shipment.CostSubtotal) : Localized("Cost unavailable", documentLanguage)),
            new("Landed cost total", shipment.Lines.Count > 0 && shipment.Lines.All(line => line.UnitPrice.HasValue) && shipment.Costs.Count > 0
                ? FormatMoney(shipment.LandedTotal) : Localized("Cost unavailable", documentLanguage)),
            new("Receipt operation", receiptOperationNumber ?? "-")
        };

        var sections = new List<PdfSection>
        {
            new(
                "Shipment data",
                [
                    new PdfFact("Shipment date", FormatDateTime(shipment.ShipmentDate)),
                    new PdfFact("Created by", GetUserDisplayName(shipment.CreatedBy, userLookup)),
                    new PdfFact("Created at", FormatDateTime(shipment.CreatedAt)),
                    new PdfFact("Confirmed by", GetUserDisplayName(shipment.ConfirmedBy, userLookup)),
                    new PdfFact("Confirmed at", FormatDateTime(shipment.ConfirmedAt)),
                    new PdfFact("Notes", shipment.Notes ?? "-")
                ]),
            new(
                "Lines",
                Tables:
                [
                    new PdfTableSection(
                        "SKU landed costs",
                        ["SKU", "Product", "Qty", "Unit price", "Line", "Allocated", "Landed unit", "Expiry"],
                        shipment.Lines.Select(line => (IReadOnlyList<string>)new[]
                        {
                            line.SkuCodeSnapshot,
                            line.ProductNameSnapshot,
                            line.Quantity.ToString(),
                            line.UnitPrice?.ToString("0.####") ?? Localized("Cost unavailable", documentLanguage),
                            line.UnitPrice.HasValue ? FormatMoney(line.LineSubtotal) : Localized("Cost unavailable", documentLanguage),
                            shipment.Costs.Count > 0 && shipment.Lines.Count > 0 && shipment.Lines.All(item => item.UnitPrice.HasValue) ? FormatMoney(line.AllocatedCost) : Localized("Cost unavailable", documentLanguage),
                            line.UnitPrice.HasValue && shipment.Costs.Count > 0 && shipment.Lines.Count > 0 && shipment.Lines.All(item => item.UnitPrice.HasValue) ? FormatMoney(line.LandedUnitCost) : Localized("Cost unavailable", documentLanguage),
                            FormatDate(line.ExpiryDate)
                        }).ToList(),
                        "No supply lines were recorded.")
                ]),
            new(
                "Cost breakdown",
                Tables:
                [
                    new PdfTableSection(
                        "Import costs",
                        ["Type", "Description", "Amount"],
                        shipment.Costs.Select(cost => (IReadOnlyList<string>)new[]
                        {
                            cost.CostType,
                            cost.Description ?? "-",
                            FormatMoney(cost.Amount)
                        }).ToList(),
                        "No import costs were recorded.")
                ]),
            new(
                "History",
                Tables:
                [
                    new PdfTableSection(
                        "Supply history",
                        ["Action", "Time", "Summary"],
                        shipment.HistoryLogs.OrderByDescending(item => item.CreatedAt).Select(item => (IReadOnlyList<string>)new[]
                        {
                            item.Action,
                            FormatDateTime(item.CreatedAt),
                            item.Summary ?? "-"
                        }).ToList(),
                        "No history was recorded.")
                ])
        };

        var document = BuildEnterpriseDocument(
            "Supply landed cost",
            "Imported shipment, cost allocation, and inventory receipt",
            shipment.ShipmentNumber,
            summary,
            sections,
            language,
            GetUserDisplayName(currentUser.UserId, userLookup),
            clock.UtcNow);
        if (!string.IsNullOrWhiteSpace(groupingLevel))
        {
            var skuIds = shipment.Lines.Select(line => line.SkuId).Distinct().ToArray();
            var skuProducts = await catalogDbContext.Skus.AsNoTracking()
                .Where(sku => skuIds.Contains(sku.Id))
                .Select(sku => new { sku.Id, sku.ProductId, sku.Product.PiecesPerPack, sku.ColorName, sku.PowerSign, sku.PowerValue, sku.Size })
                .ToDictionaryAsync(sku => sku.Id, cancellationToken);
            var details = shipment.Lines.Select((line, index) =>
            {
                skuProducts.TryGetValue(line.SkuId, out var sku);
                var hasCompleteCostData = shipment.Costs.Count > 0 && shipment.Lines.Count > 0 && shipment.Lines.All(item => item.UnitPrice.HasValue);
                return ToSupplyItemDetail(line, sku?.ProductId, $"{shipment.ShipmentNumber} / line {index + 1}", sku?.ColorName, sku?.PowerSign, sku?.PowerValue, sku?.Size, hasCompleteCostData);
            }).ToArray();
            var groupedTable = BuildSupplyItemHierarchyTable(details, selectedGrouping, documentLanguage);
            var tables = exportFormat == ExportFormat.Excel ? new List<TableSection> { groupedTable } : document.Tables.ToList();
            var lineTableIndex = tables.FindIndex(value => string.Equals(value.Title, Localized("SKU landed costs", documentLanguage), StringComparison.Ordinal));
            if (lineTableIndex >= 0) tables[lineTableIndex] = groupedTable;
            document = document with
            {
                Tables = tables,
                Metadata = document.Metadata with { Landscape = true, RowCount = tables.Sum(value => value.Rows.Count) }
            };
        }
        var exportExtension = exportFormat == ExportFormat.Excel ? "xlsx" : "pdf";
        return await CreateDocumentExportAsync(document, exportFormat, $"supply-landed-cost.{exportExtension}", $"download://reports/supply/{id}/landed-cost.{exportExtension}", reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
    }

    private static async Task<IResult> GetMerchantBalancesReportAsync(
        CrmDbContext crmDbContext,
        MerchantAccountService merchantAccountService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken,
        int page = 1,
        int pageSize = 50,
        bool forExport = false)
    {
        var query = crmDbContext.Merchants
            .AsNoTracking()
            .Where(merchant => !merchant.IsDeleted)
            .AsQueryable();
        var request = NormalizeReportPage(page, pageSize, forExport ? reportingOptions.Value.MaxExportRows + 1 : reportingOptions.Value.MaxPageSize, forExport);
        var total = await query.CountAsync(cancellationToken);
        var merchants = await query.OrderBy(merchant => merchant.BusinessName)
            .Skip(request.Skip)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);
        var breakdowns = await merchantAccountService.GetFinancialBreakdownsAsync(merchants.Select(merchant => merchant.Id).ToArray(), cancellationToken);
        var rows = new List<MerchantBalanceReportRow>(merchants.Count);
        foreach (var merchant in merchants)
        {
            breakdowns.TryGetValue(merchant.Id, out var accountBreakdown);
            rows.Add(new MerchantBalanceReportRow(
                merchant.Id,
                merchant.BusinessName,
                merchant.Status,
                accountBreakdown?.TotalSales ?? 0m,
                accountBreakdown?.NetCollected ?? 0m,
                accountBreakdown?.RemainingOwed ?? 0m,
                accountBreakdown?.Refunds ?? 0m,
                accountBreakdown?.AcceptedReturnValue ?? 0m,
                accountBreakdown?.AdditionalCharges ?? 0m,
                accountBreakdown?.AmountReductions ?? 0m));
        }

        return Results.Ok(new PagedResult<MerchantBalanceReportRow>(rows, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> GetMerchantExpiryRecallReportAsync(
        MerchantBatchHistoryService historyService,
        OperationsDbContext operationsDbContext,
        CatalogDbContext catalogDbContext,
        CrmDbContext crmDbContext,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken,
        int page = 1,
        int pageSize = 50,
        bool forExport = false)
    {
        var recalls = await operationsDbContext.MerchantExpiryRecalls.AsNoTracking().ToListAsync(cancellationToken);
        var history = await historyService.LoadMerchantHistoryAsync(cancellationToken: cancellationToken);
        var skuIds = recalls.Select(row => row.SkuId).Concat(history.Select(row => row.SkuId)).Distinct().ToArray();
        var skus = await catalogDbContext.Skus.AsNoTracking().Include(sku => sku.Product)
            .Where(sku => skuIds.Contains(sku.Id)).ToDictionaryAsync(sku => sku.Id, cancellationToken);
        var merchantIds = recalls.Select(row => row.MerchantId).Distinct().ToArray();
        var merchants = await crmDbContext.Merchants.AsNoTracking().Where(merchant => merchantIds.Contains(merchant.Id) && !merchant.IsDeleted)
            .ToDictionaryAsync(merchant => merchant.Id, cancellationToken);
        var historyBySkuExpiry = history.ToDictionary(row => (row.MerchantId, row.SkuId, row.ExpiryDate));
        var grouped = recalls.Where(row => skus.ContainsKey(row.SkuId) && merchants.ContainsKey(row.MerchantId))
            .GroupBy(row => (row.MerchantId, ProductId: skus[row.SkuId].ProductId, row.ExpiryDate))
            .Select(group =>
            {
                var members = group.ToArray();
                var siblingSkuIds = history.Where(row => row.MerchantId == group.Key.MerchantId && row.ExpiryDate == group.Key.ExpiryDate &&
                        skus.TryGetValue(row.SkuId, out var sku) && sku.ProductId == group.Key.ProductId)
                    .Select(row => row.SkuId);
                var skuRows = members.Select(row => row.SkuId).Concat(siblingSkuIds).Distinct().Select(skuId =>
                {
                    historyBySkuExpiry.TryGetValue((group.Key.MerchantId, skuId, group.Key.ExpiryDate), out var facts);
                    return new MerchantExpiryRecallSkuRow(skuId, skus[skuId].SkuCode,
                        facts?.SoldPhysicalPieces ?? 0, facts?.ReturnedPhysicalPieces ?? 0, facts?.RemainingPhysicalPieces ?? 0,
                        facts?.HasLegacyUnitUnknown ?? false, facts?.Sources ?? []);
                }).OrderBy(row => row.SkuCode).ToArray();
                return new MerchantExpiryRecallReportRow(
                    group.Key.MerchantId, merchants[group.Key.MerchantId].BusinessName, group.Key.ProductId,
                    skus[members[0].SkuId].Product.Name, group.Key.ExpiryDate,
                    skuRows.Sum(row => row.SoldPhysicalPieces), skuRows.Sum(row => row.ReturnedPhysicalPieces),
                    Math.Max(skuRows.Sum(row => row.SoldPhysicalPieces) - skuRows.Sum(row => row.ReturnedPhysicalPieces), 0),
                    skuRows.Any(row => row.HasLegacyUnitUnknown), skuRows,
                    members.Any(row => row.Status == MerchantExpiryRecallService.Active) ? MerchantExpiryRecallService.Active :
                        members.Any(row => row.Status == MerchantExpiryRecallService.NoStock) ? MerchantExpiryRecallService.NoStock : MerchantExpiryRecallService.Completed,
                    members.Min(row => row.CreatedAt), members.Max(row => row.UpdatedAt), members.Max(row => row.ResolvedAt),
                    string.Join("\n", members.Select(row => row.ResolutionNote).Where(note => !string.IsNullOrWhiteSpace(note)).Distinct(StringComparer.Ordinal)),
                    string.Join("\n", members.Select(row => row.NoStockApprovalNote).Where(note => !string.IsNullOrWhiteSpace(note)).Distinct(StringComparer.Ordinal)));
            })
            .OrderBy(row => row.MerchantName).ThenBy(row => row.ProductName).ThenBy(row => row.ExpiryDate)
            .ToList();
        var request = NormalizeReportPage(page, pageSize, forExport ? reportingOptions.Value.MaxExportRows + 1 : reportingOptions.Value.MaxPageSize, forExport);
        var rows = grouped.Skip(request.Skip).Take(request.PageSize).ToArray();
        return Results.Ok(new PagedResult<MerchantExpiryRecallReportRow>(rows, request.Page, request.PageSize, grouped.Count));
    }
    private static async Task<IResult> GetMerchantBalancesCsvAsync(
        string? language,
        CrmDbContext crmDbContext,
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        ReportingDbContext reportingDbContext,
        MerchantAccountService merchantAccountService,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken)
    {
        var result = await GetMerchantBalancesReportAsync(crmDbContext, merchantAccountService, reportingOptions, cancellationToken, 1, reportingOptions.Value.MaxExportRows + 1, forExport: true);
        if (result is IValueHttpResult { Value: PagedResult<MerchantBalanceReportRow> rows })
        {
            return await ExportLegacyCsvAsync("merchant-balances", rows.Items.ToList(), language, reportingDbContext, currentUser, clock, exportService, reportingOptions, cancellationToken);
        }

        return result;
    }
    private static async Task<IResult> GetOperationBillPdfAsync(
        Guid id,
        string? language,
        string? format,
        string? groupingLevel,
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        CrmDbContext crmDbContext,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        IdentityDbContext identityDbContext,
        ReportingDbContext reportingDbContext,
        MerchantAccountService merchantAccountService,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        DocumentExportJobService documentJobs,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        if (!TryResolveExportFormat(format, [ExportFormat.Pdf, ExportFormat.Excel], out var exportFormat)) return InvalidExportFormat();
        if (!ReportingServiceCollectionExtensions.TryParseLanguage(language, out var documentLanguage)) return InvalidDocumentLanguage();
        if (ValidateItemGrouping(groupingLevel, "operation-bill", out var selectedGrouping) is { } groupingError) return groupingError;

        var operation = await operationsDbContext.OperationLogs
            .Include(value => value.OperationLines)
            .Include(value => value.OperationVersions)
            .Include(value => value.InventoryReceiptHeader)
            .FirstOrDefaultAsync(value => value.Id == id && !value.IsDeleted, cancellationToken);
        if (operation is null)
        {
            return Results.NotFound();
        }

        var merchant = operation.ClientId.HasValue
            ? await crmDbContext.Merchants.FirstOrDefaultAsync(value => value.Id == operation.ClientId.Value && !value.IsDeleted, cancellationToken)
            : null;
        var returnEntitlement = operation.OperationType == Return
            ? await paymentsDbContext.ReturnEntitlements.AsNoTracking().FirstOrDefaultAsync(value => value.ReturnOperationId == operation.Id, cancellationToken)
            : null;
        var originalSale = returnEntitlement?.OriginalSaleOperationId is { } originalSaleId
            ? await operationsDbContext.OperationLogs.AsNoTracking().FirstOrDefaultAsync(value => value.Id == originalSaleId && !value.IsDeleted, cancellationToken)
            : null;
        var paymentLog = await paymentsDbContext.MainPaymentLogs
            .Include(value => value.InstallmentSubLogs)
            .FirstOrDefaultAsync(value => value.OperationId == operation.Id && !value.IsDeleted, cancellationToken);
        var cashRecords = await paymentsDbContext.CashRecords
            .Where(value => value.OperationId == operation.Id || (returnEntitlement != null && value.ReturnEntitlementId == returnEntitlement.Id))
            .OrderByDescending(value => value.PaymentDate)
            .ToListAsync(cancellationToken);
        var adjustments = await paymentsDbContext.FinancialAdjustments
            .Where(value => value.OperationId == operation.Id)
            .OrderByDescending(value => value.CreatedAt)
            .ToListAsync(cancellationToken);
        var locations = await inventoryDbContext.Locations
            .Where(value =>
                (operation.SourceLocationId.HasValue && value.Id == operation.SourceLocationId.Value) ||
                (operation.DestinationLocationId.HasValue && value.Id == operation.DestinationLocationId.Value))
            .ToDictionaryAsync(value => value.Id, cancellationToken);
        var userLookup = await LoadUserLookupAsync(
            identityDbContext,
            operation,
            paymentLog,
            cashRecords,
            adjustments,
            cancellationToken);
        var balance = merchant is not null
            ? await merchantAccountService.GetSnapshotAsync(merchant.Id, cancellationToken)
            : null;
        var paymentBalance = paymentLog is null
            ? null
            : PaymentBalanceCalculator.Calculate(paymentLog, adjustments, cashRecords);
        var totalQty = operation.OperationLines.Sum(line => line.Quantity);
        var totalValue = operation.OperationLines.Sum(line => line.LineTotal);
        var isSale = operation.OperationType is WholesaleSale or RetailSale;
        var isMerchantAccountSale = isSale && operation.ClientId.HasValue && (merchant is not null || string.Equals(operation.PaymentMethod, "MerchantAccount", StringComparison.OrdinalIgnoreCase));
        var isReturn = operation.OperationType == Return;
        var isChangeOperation = string.Equals(operation.OperationType, Change, StringComparison.OrdinalIgnoreCase);
        var onlineCodCharge = operation.OperationType == RetailSale && operation.SalesChannel is ("Online" or "Shopify") ? operation.CodCharge : 0m;
        var onlineDeliveryFee = operation.OperationType == RetailSale && operation.SalesChannel is ("Online" or "Shopify") ? operation.DeliveryFee : 0m;
        var returnLineIds = isReturn ? operation.OperationLines.Select(line => line.Id).ToArray() : [];
        var operationSkuIds = operation.OperationLines.Select(line => line.SkuId).Distinct().ToArray();
        var skuProducts = await catalogDbContext.Skus.AsNoTracking()
            .Where(sku => operationSkuIds.Contains(sku.Id))
            .Select(sku => new { sku.Id, sku.ProductId })
            .ToDictionaryAsync(sku => sku.Id, cancellationToken);
        var returnSourceTrace = returnLineIds.Length == 0
            ? new Dictionary<Guid, string>()
            : (await (from allocation in operationsDbContext.OperationLineSourceAllocations.AsNoTracking()
                      join sourceLine in operationsDbContext.OperationLines.AsNoTracking() on allocation.SourceOperationLineId equals sourceLine.Id
                      where returnLineIds.Contains(allocation.TargetOperationLineId)
                      select new { allocation.TargetOperationLineId, allocation.Quantity, allocation.EntryMode, SourcePiecesPerPack = sourceLine.PiecesPerPackSnapshot, allocation.ExpiryDate })
                .ToListAsync(cancellationToken))
                .GroupBy(value => value.TargetOperationLineId)
                .ToDictionary(group => group.Key, group => string.Join(", ", group.Select(value =>
                {
                    var quantity = value.EntryMode == "Pieces"
                        ? $"{value.Quantity} {Localized("pieces", documentLanguage)}"
                        : value.SourcePiecesPerPack is > 0
                            ? $"{value.Quantity} {Localized("packs", documentLanguage)} / {value.Quantity * value.SourcePiecesPerPack.Value} {Localized("pieces", documentLanguage)}"
                            : $"{value.Quantity} {Localized("packs", documentLanguage)}";
                    return $"{quantity}{(value.ExpiryDate.HasValue ? $" ({value.ExpiryDate:dd/MM/yyyy})" : string.Empty)}";
                })));
        var lineHeaders = isReturn
            ? new[] { "SKU", "Product", "Original allocation and expiry", "Qty", "Disposition", "Normal qty/value", "Exception qty/value" }
            : isSale
                ? new[] { "SKU", "Product", "Qty", "Bonus", "Pricing mode", "Unit price", "Total" }
                : isChangeOperation
            ? new[] { "SKU", "Product", "Side", "Qty", "Bonus", "Unit price", "Total" }
            : ["SKU", "Product", "Qty", "Bonus", "Unit price", "Total"];
        var sortedLines = await OperationLineOrdering.SortAsync(operation.OperationLines, catalogDbContext, cancellationToken);
        var lineRows = sortedLines
            .Select(line => (IReadOnlyList<string>)(isReturn
                ? [
                    line.SkuCodeSnapshot,
                    line.ProductNameSnapshot,
                    returnSourceTrace.GetValueOrDefault(line.Id, "Unmatched / exception"),
                    line.Quantity.ToString(),
                    line.ReturnDisposition ?? "Sellable",
                    $"{line.NormalQuantity} / {FormatMoney(line.NormalValue)}",
                    $"{line.ExceptionQuantity} / {FormatMoney(line.ExceptionValue)}"
                ]
                : isSale
                ? [
                    line.SkuCodeSnapshot,
                    line.ProductNameSnapshot,
                    line.Quantity.ToString(),
                    line.BonusQuantity.ToString(),
                    SaleLineType(line.LineType, line.PricingMode, line.BonusQuantity),
                    FormatMoney(line.UnitPrice),
                    FormatMoney(line.LineTotal)
                ]
                : isChangeOperation
                ? [
                    line.SkuCodeSnapshot,
                    line.ProductNameSnapshot,
                    FormatOperationLineSection(line.Section),
                    line.Quantity.ToString(),
                    line.BonusQuantity.ToString(),
                    FormatMoney(line.UnitPrice),
                    FormatMoney(line.LineTotal)
                ]
                : [
                    line.SkuCodeSnapshot,
                    line.ProductNameSnapshot,
                    line.Quantity.ToString(),
                    line.BonusQuantity.ToString(),
                    FormatMoney(line.UnitPrice),
                    FormatMoney(line.LineTotal)
                ]))
            .ToList();

        var summary = new List<PdfFact>
        {
            new("Operation no.", operation.OperationNumber),
            new("Operation reference", operation.ExternalReference ?? "-"),
            new("Date", FormatDateTime(operation.ConfirmedAt ?? operation.CreatedAt)),
            new("Type", operation.OperationType),
            new("Status", operation.Status),
            new("Customer", operation.ClientName ?? merchant?.BusinessName ?? "-"),
            new("Total quantity", totalQty.ToString()),
            new("Document total", FormatMoney(totalValue + onlineDeliveryFee + onlineCodCharge))
        };

        if (isMerchantAccountSale)
        {
            summary.Add(new PdfFact("Merchant account", "Settled through merchant account"));
        }
        else if (isSale)
        {
            summary.Add(new PdfFact("Sales channel", operation.SalesChannel));
            if (operation.SalesChannel is "Online" or "Shopify")
            {
                summary.Add(new PdfFact("Buyer phone", operation.BuyerPhone ?? "-"));
                summary.Add(new PdfFact("Delivery address", operation.ShippingAddress ?? "-"));
                summary.Add(new PdfFact("Delivery fee (pass-through)", FormatMoney(onlineDeliveryFee)));
                summary.Add(new PdfFact("COD charge", FormatMoney(onlineCodCharge)));
                summary.Add(new PdfFact("Customer payable total", FormatMoney(totalValue + onlineDeliveryFee + onlineCodCharge)));
                summary.Add(new PdfFact("Contact verified", operation.BuyerContactVerified ? "Yes" : "No"));
                summary.Add(new PdfFact("Payment status", paymentLog?.Status ?? operation.PaymentStatus ?? "-"));
                summary.Add(new PdfFact("Payment reference", operation.ExternalPaymentReference ?? "-"));
            }
        }
        if (isReturn)
        {
            summary.Add(new PdfFact("Original sale", originalSale?.OperationNumber ?? "Unlinked"));
            summary.Add(new PdfFact("Buyer", operation.ClientName ?? merchant?.BusinessName ?? "-"));
            summary.Add(new PdfFact("Return disposition", string.Join(", ", operation.OperationLines.Select(line => line.ReturnDisposition ?? "Sellable").Distinct())));
            summary.Add(new PdfFact("Normal return value", FormatMoney(returnEntitlement?.NormalAmount ?? operation.ReturnNormalValue)));
            summary.Add(new PdfFact("Exception value (held)", FormatMoney(returnEntitlement?.ExceptionAmount ?? operation.ReturnExceptionValue)));
            summary.Add(new PdfFact("Entitlement status", returnEntitlement?.Status ?? "Not created"));
            summary.Add(new PdfFact("Settled / reserved", returnEntitlement is null ? "-" : $"{FormatMoney(returnEntitlement.SettledAmount)} / {FormatMoney(returnEntitlement.ReservedAmount)}"));
            summary.Add(new PdfFact("Normal amount still payable", returnEntitlement is null ? "-" : FormatMoney(Math.Max(0m, returnEntitlement.NormalAmount - returnEntitlement.SettledAmount - returnEntitlement.ReservedAmount))));
            summary.Add(new PdfFact("Exception reason", operation.ReturnExceptionReason ?? "-"));
            summary.Add(new PdfFact("Verbal authorizer", operation.ReturnVerbalAuthorizer ?? "-"));
        }

        if (operation.InventoryReceiptHeader is not null)
        {
            summary.Add(new("Supplier", operation.InventoryReceiptHeader.SupplierName ?? "-"));
            summary.Add(new("Invoice", operation.InventoryReceiptHeader.InvoiceNumber ?? "-"));
        }

        var sections = new List<PdfSection>
        {
            new(
                "Parties",
                [
                    new PdfFact("Merchant", merchant?.BusinessName ?? operation.ClientName ?? "-"),
                    new PdfFact("Representative", operation.OperationLines.Select(line => line.RepresentativeNameSnapshot).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "-"),
                    new PdfFact("Source", GetLocationName(operation.SourceLocationId, locations)),
                    new PdfFact("Destination", GetLocationName(operation.DestinationLocationId, locations))
                ]),
            isMerchantAccountSale
                ? new PdfSection("Merchant account", [new PdfFact("Merchant", merchant!.BusinessName), new PdfFact("Settlement", "Settled through merchant account")])
                : new PdfSection(
                    "Payment Summary",
                    [
                        new PdfFact("Operation total", FormatMoney(totalValue + onlineCodCharge)),
                        new PdfFact("Payment method", paymentLog is null ? DescribePaymentMethod(operation.PaymentMethod) : DescribePaymentMethod(paymentLog.PaymentMethod)),
                        new PdfFact("Paid to date", paymentBalance is null ? FormatMoney(cashRecords.Where(value => value.PaymentType == CashReceived).Sum(value => value.Amount)) : FormatMoney(paymentBalance.ConfirmedCollections)),
                        new PdfFact("Remaining", paymentBalance is null ? "-" : FormatMoney(paymentBalance.RemainingAmount)),
                        new PdfFact("Refund due", paymentBalance is null ? "-" : FormatMoney(paymentBalance.RefundDue)),
                        new PdfFact("Merchant balance", balance is null ? "-" : FormatMoney(balance.AmountDue))
                    ]),
            new(
                "Lines",
                Tables:
                [
                    new PdfTableSection(
                        "Operation lines",
                        lineHeaders,
                        lineRows,
                        "No operation lines were recorded.")
                ]),
            new(
                "Timeline",
                Tables:
                [
                    new PdfTableSection(
                        "Actor timeline",
                        ["Step", "Actor", "At"],
                        BuildOperationActorTimeline(operation, userLookup),
                        "No workflow timeline is available.")
                ])
        };

        var document = BuildEnterpriseDocument(
            isReturn ? "Return note" : operation.OperationType == RetailSale && operation.SalesChannel is ("Online" or "Shopify")
                ? "Online sale receipt" : operation.OperationType == RetailSale ? "Retail sale receipt" : "Operation bill",
            isReturn ? "Return valuation and physical receipt evidence" : isSale ? "Sale and payment status receipt" : "Official operation document",
            operation.OperationNumber,
            summary,
            sections,
            language,
            GetUserDisplayName(currentUser.UserId, userLookup),
            clock.UtcNow);
        if (!string.IsNullOrWhiteSpace(groupingLevel))
        {
            var itemDetails = sortedLines.Select(line => ToReportItemDetail(operation, line, currentUser.Role,
                skuProducts.GetValueOrDefault(line.SkuId)?.ProductId)).ToArray();
            var table = BuildOperationBillItemTable(sortedLines, itemDetails, selectedGrouping, documentLanguage, operation.OperationType, returnSourceTrace);
            var tables = exportFormat == ExportFormat.Excel ? new List<TableSection> { table } : document.Tables.ToList();
            var lineTableIndex = tables.FindIndex(value => string.Equals(value.Title, Localized("Operation lines", document.Metadata.Language), StringComparison.Ordinal));
            if (lineTableIndex >= 0) tables[lineTableIndex] = table;
            document = document with
            {
                Tables = tables,
                Metadata = document.Metadata with { Landscape = true, RowCount = tables.Sum(value => value.Rows.Count) }
            };
        }
        var documentExtension = exportFormat == ExportFormat.Excel ? "xlsx" : "pdf";
        return await CreateDocumentExportAsync(document, exportFormat, $"operation-bill.{documentExtension}", $"download://reports/operations/{id}/bill.{documentExtension}", reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
    }

    private static TableSection BuildOperationBillItemTable(
        IReadOnlyList<OperationLine> lines,
        IReadOnlyList<ReportItemDetail> details,
        ReportItemGroupingLevel level,
        DocumentLanguage language,
        string operationType,
        IReadOnlyDictionary<Guid, string> returnSourceTrace)
    {
        var groups = ReportItemHierarchy.Group(details, level);
        var isReturn = string.Equals(operationType, Return, StringComparison.OrdinalIgnoreCase);
        var isChange = string.Equals(operationType, Change, StringComparison.OrdinalIgnoreCase);
        var columns = new List<TableColumn>
        {
            Column("Product"), Column("SKU", ColumnDataType.Code), Column("Variant"),
            Column("Expiry"), Column("Quantity", ColumnDataType.Integer), Column("Bonus", ColumnDataType.Integer)
        };
        if (isReturn) columns.AddRange([Column("Original allocation / expiry"), Column("Disposition"), Column("Normal qty/value"), Column("Exception qty/value")]);
        else if (isChange) columns.AddRange([Column("Side"), Column("Unit price", ColumnDataType.Money), Column("Amount", ColumnDataType.Money)]);
        else columns.AddRange([Column("Pricing mode"), Column("Unit price", ColumnDataType.Money), Column("Amount", ColumnDataType.Money)]);
        var rows = new List<TableRow>();
        foreach (var group in groups.GroupBy(group => new
        {
            group.ProductId,
            group.SkuId,
            group.LotNumber,
            group.ExpiryDate,
            group.IsBatchUnknown,
            group.IsQuarantined
        }).Select(group => group.First()))
        {
            var matching = details.Select((detail, index) => (detail, line: lines[index]))
                .Where(pair => pair.detail.ProductId == group.ProductId &&
                    (level is not (ReportItemGroupingLevel.Sku or ReportItemGroupingLevel.SkuBatch) || pair.detail.SkuId == group.SkuId) &&
                    (level is not (ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch) ||
                        (pair.detail.LotNumber == group.LotNumber && pair.detail.ExpiryDate == group.ExpiryDate && pair.detail.IsBatchUnknown == group.IsBatchUnknown)) &&
                    (level is not (ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch) || pair.detail.IsQuarantined == group.IsQuarantined)).ToArray();
            var matchingSets = isChange
                ? matching.GroupBy(pair => pair.line.Section, StringComparer.OrdinalIgnoreCase).Select(section => section.ToArray()).ToArray()
                : new[] { matching };
            foreach (var matchingSet in matchingSets)
            {
                var prices = matchingSet.Select(pair => pair.line.UnitPrice).Distinct().ToArray();
                var pricingModes = matchingSet.Select(pair => pair.line.PricingMode ?? pair.line.LineType ?? "Full price").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                var quantity = matchingSet.Sum(pair => pair.line.Quantity);
                var bonus = matchingSet.Sum(pair => pair.line.BonusQuantity);
                var amount = matchingSet.Sum(pair => pair.line.LineTotal);
                var cells = new List<DocumentCell>
            {
                Text(group.ProductName), group.SkuCode is null ? Text(string.Empty) : new DocumentCell.Code(group.SkuCode), Text(group.Variant),
                Text(group.ExpiryDate?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty),
                new DocumentCell.Integer(quantity), new DocumentCell.Integer(bonus)
            };
                if (isReturn)
                {
                    var sources = matchingSet.Select(pair => returnSourceTrace.GetValueOrDefault(pair.line.Id, "Unmatched / exception")).Distinct(StringComparer.Ordinal).ToArray();
                    var dispositions = matchingSet.Select(pair => pair.line.ReturnDisposition ?? "Sellable").Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    cells.Add(Text(string.Join("; ", sources)));
                    cells.Add(Text(dispositions.Length == 1 ? Localized(dispositions[0], language) : Localized("Varies", language)));
                    cells.Add(Text($"{matchingSet.Sum(pair => pair.line.NormalQuantity)} / {FormatMoney(matchingSet.Sum(pair => pair.line.NormalValue))}"));
                    cells.Add(Text($"{matchingSet.Sum(pair => pair.line.ExceptionQuantity)} / {FormatMoney(matchingSet.Sum(pair => pair.line.ExceptionValue))}"));
                }
                else if (isChange)
                {
                    var sides = matchingSet.Select(pair => FormatOperationLineSection(pair.line.Section)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                    cells.Add(Text(sides.Length == 1 ? Localized(sides[0], language) : Localized("Varies", language)));
                    cells.Add(prices.Length == 1 ? new DocumentCell.Money(prices[0]) : Text(Localized("Varies", language)));
                    cells.Add(new DocumentCell.Money(amount));
                }
                else
                {
                    cells.Add(Text(pricingModes.Length == 1 ? Localized(pricingModes[0], language) : Localized("Varies", language)));
                    cells.Add(prices.Length == 1 ? new DocumentCell.Money(prices[0]) : Text(Localized("Varies", language)));
                    cells.Add(new DocumentCell.Money(amount));
                }
                rows.Add(new TableRow(cells));
            }
        }
        return new TableSection(Localized("Operation lines", language), columns.Select(column => column with { Header = Localized(column.Header, language) }).ToArray(), rows, Localized("No operation lines were recorded.", language));
    }

    private static async Task<IResult> GetPaymentReceiptPdfAsync(
        Guid id,
        string? language,
        string? format,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        CrmDbContext crmDbContext,
        IdentityDbContext identityDbContext,
        ReportingDbContext reportingDbContext,
        MerchantAccountService merchantAccountService,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        DocumentExportJobService documentJobs,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        if (!TryResolveExportFormat(format, [ExportFormat.Pdf], out var exportFormat)) return InvalidExportFormat();
        if (!ReportingServiceCollectionExtensions.TryParseLanguage(language, out _)) return InvalidDocumentLanguage();

        var log = await paymentsDbContext.MainPaymentLogs
            .Include(value => value.InstallmentSubLogs)
            .FirstOrDefaultAsync(value => value.Id == id && !value.IsDeleted, cancellationToken);
        if (log is null)
        {
            return await BuildNonMainPaymentReceiptPdfAsync(id, language, exportFormat, paymentsDbContext, operationsDbContext, crmDbContext, identityDbContext, reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
        }

        var operation = await operationsDbContext.OperationLogs
            .Include(value => value.OperationLines)
            .FirstOrDefaultAsync(value => value.Id == log.OperationId && !value.IsDeleted, cancellationToken);
        var merchant = log.MerchantId.HasValue
            ? await crmDbContext.Merchants.FirstOrDefaultAsync(value => value.Id == log.MerchantId.Value && !value.IsDeleted, cancellationToken)
            : null;
        var cashRecords = await paymentsDbContext.CashRecords
            .Where(value => value.OperationId == log.OperationId)
            .OrderByDescending(value => value.PaymentDate)
            .ToListAsync(cancellationToken);
        var adjustments = await paymentsDbContext.FinancialAdjustments
            .Where(value => (log.MerchantId.HasValue && value.MerchantId == log.MerchantId.Value) || value.OperationId == log.OperationId)
            .OrderByDescending(value => value.CreatedAt)
            .ToListAsync(cancellationToken);
        var userLookup = await LoadUserLookupAsync(
            identityDbContext,
            operation,
            log,
            cashRecords,
            adjustments,
            cancellationToken);
        var balance = log.MerchantId.HasValue
            ? await merchantAccountService.GetSnapshotAsync(log.MerchantId.Value, cancellationToken)
            : null;
        var paymentBalance = PaymentBalanceCalculator.Calculate(log, adjustments, cashRecords);

        var summary = new List<PdfFact>
        {
            new("Receipt no.", log.Reference),
            new("Date", FormatDateTime(log.LastModifiedAt)),
            new("Merchant", merchant?.BusinessName ?? operation?.ClientName ?? "Anonymous buyer"),
            new("Method", DescribePaymentMethod(log.PaymentMethod)),
            new("Status", log.Status),
            new("Total", FormatMoney(log.TotalAmount)),
            new("Paid", FormatMoney(paymentBalance.ConfirmedCollections)),
            new("Remaining", FormatMoney(paymentBalance.RemainingAmount)),
            new("Refund due", FormatMoney(paymentBalance.RefundDue))
        };

        var paymentRows = log.InstallmentSubLogs
            .OrderBy(value => value.DraftedAt)
            .Select(sub => (IReadOnlyList<string>)new[]
            {
                sub.Reference,
                FormatDate(sub.DateReceived),
                DescribePaymentMethod(sub.PaymentMethod),
                PaymentReferenceService.FormatExternalTransactionReference(sub.PaymentMethod ?? log.PaymentMethod, sub.TransactionReference) ?? "-",
                FormatMoney(sub.Amount),
                sub.SubLogStatus
            })
            .Concat(cashRecords.Select(record => (IReadOnlyList<string>)new[]
            {
                record.Reference,
                FormatDateTime(record.PaymentDate),
                record.PaymentType,
                PaymentReferenceService.FormatExternalTransactionReference(record.SubType, record.TransactionReference) ?? "-",
                FormatMoney(record.Amount),
                record.Status
            }))
            .ToList();

        var sections = new List<PdfSection>
        {
            new(
                "Merchant",
                [
                    new PdfFact("Merchant / buyer", merchant?.BusinessName ?? operation?.ClientName ?? "Anonymous buyer"),
                    new PdfFact("Contact person", merchant?.ContactPersonName ?? operation?.ClientName ?? "-"),
                    new PdfFact("Phone", merchant is null ? "-" : JoinValues(merchant.PhoneNumbers))
                ]),
            new(
                "Operation",
                [
                    new PdfFact("Operation", operation?.OperationNumber ?? "Unavailable"),
                    new PdfFact("Type", operation?.OperationType ?? "-"),
                    new PdfFact("Date", operation is null ? "-" : FormatDateTime(operation.CreatedAt))
                ]),
            new(
                "Payment",
                [
                    new PdfFact("Method", DescribePaymentMethod(log.PaymentMethod)),
                    new PdfFact("Total amount", FormatMoney(log.TotalAmount)),
                    new PdfFact("Adjusted amount", FormatMoney(paymentBalance.AdjustedAmount)),
                    new PdfFact("Paid amount", FormatMoney(paymentBalance.ConfirmedCollections)),
                    new PdfFact("Remaining amount", FormatMoney(paymentBalance.RemainingAmount)),
                    new PdfFact("Refund due", FormatMoney(paymentBalance.RefundDue)),
                    new PdfFact("Merchant balance", balance is null ? "-" : FormatMoney(balance.AmountDue))
                ]),
            new(
                "Payment entries",
                Tables:
                [
                    new PdfTableSection(
                        "Payments",
                        ["Reference", "Date", "Method", "External reference", "Amount", "Status"],
                        paymentRows,
                        "No payment entries were recorded.")
                ],
                Note: log.Notes is null ? null : $"Notes: {log.Notes}")
        };

        var isCashReceipt = string.Equals(log.PaymentMethod, "CashHandToHand", StringComparison.OrdinalIgnoreCase);
        var document = BuildEnterpriseDocument(
            isCashReceipt ? "Cash collection receipt" : "Payment receipt",
            isCashReceipt ? "Cash collection and accountant approval detail" : "Financial collection and review detail",
            log.Reference,
            summary,
            sections,
            language,
            GetUserDisplayName(currentUser.UserId, userLookup),
            clock.UtcNow);
        var documentName = isCashReceipt ? "cash-receipt.pdf" : "payment-receipt.pdf";
        var documentPath = isCashReceipt ? $"download://reports/payments/{id}/cash-receipt.pdf" : $"download://reports/payments/{id}/receipt.pdf";
        return await CreateDocumentExportAsync(document, exportFormat, documentName, documentPath, reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
    }

    private static async Task<IResult> BuildNonMainPaymentReceiptPdfAsync(
        Guid id,
        string? language,
        ExportFormat exportFormat,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        CrmDbContext crmDbContext,
        IdentityDbContext identityDbContext,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        DocumentExportJobService documentJobs,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        var draft = await paymentsDbContext.MerchantAccountCollectionDrafts
            .Include(value => value.Account)
            .FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (draft is not null)
        {
            var merchant = await crmDbContext.Merchants.AsNoTracking()
                .FirstOrDefaultAsync(value => value.Id == draft.Account.MerchantId && !value.IsDeleted, cancellationToken);
            var operation = draft.SourceOperationId is { } opId
                ? await operationsDbContext.OperationLogs.AsNoTracking().FirstOrDefaultAsync(value => value.Id == opId && !value.IsDeleted, cancellationToken)
                : null;
            var actorIds = new[] { draft.DraftedBy, draft.ConfirmedBy ?? Guid.Empty, currentUser.UserId ?? Guid.Empty }
                .Where(value => value != Guid.Empty).Distinct().ToArray();
            var users = actorIds.Length == 0 ? new Dictionary<Guid, User>() : await identityDbContext.Users.AsNoTracking()
                .Where(value => actorIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, cancellationToken);
            var externalRef = PaymentReferenceService.FormatExternalTransactionReference(draft.PaymentMethod, draft.TransactionReference);
            var isCash = string.Equals(draft.PaymentMethod, "CashHandToHand", StringComparison.OrdinalIgnoreCase);
            var summary = new List<PdfFact>
            {
                new("Receipt no.", draft.Reference),
                new("Date", FormatDateTime(draft.ConfirmedAt ?? draft.DraftedAt)),
                new("Merchant", merchant?.BusinessName ?? "-"),
                new("Method", DescribePaymentMethod(draft.PaymentMethod)),
                new("Total paid", FormatMoney(draft.Amount)),
                new("Status", draft.Status),
                new("External reference", externalRef ?? "-")
            };
            var sections = new List<PdfSection>
            {
                new("Merchant", [
                    new PdfFact("Merchant / buyer", merchant?.BusinessName ?? "-"),
                    new PdfFact("Contact person", merchant?.ContactPersonName ?? "-"),
                    new PdfFact("Phone", merchant is null ? "-" : JoinValues(merchant.PhoneNumbers))
                ]),
                new("Operation", [
                    new PdfFact("Operation", operation?.OperationNumber ?? "-"),
                    new PdfFact("External reference", externalRef ?? "-"),
                    new PdfFact("Drafted by", GetUserDisplayName(draft.DraftedBy, users)),
                    new PdfFact("Confirmed by", draft.ConfirmedBy.HasValue ? GetUserDisplayName(draft.ConfirmedBy, users) : "-")
                ], Note: draft.Notes is null ? null : $"Notes: {draft.Notes}")
            };
            if (!string.IsNullOrWhiteSpace(draft.ApprovalFifoEffectJson))
            {
                var approvedEffect = JsonSerializer.Deserialize<List<MerchantAllocationPreview>>(draft.ApprovalFifoEffectJson) ?? [];
                var saleIds = approvedEffect.Where(value => value.OperationId.HasValue)
                    .Select(value => value.OperationId!.Value).Distinct().ToArray();
                var saleNumbers = await operationsDbContext.OperationLogs.AsNoTracking()
                    .Where(value => saleIds.Contains(value.Id))
                    .ToDictionaryAsync(value => value.Id, value => value.OperationNumber, cancellationToken);
                var effectFacts = approvedEffect.Select(value => new PdfFact(
                    value.Kind == "AccountOnlyDue" ? "Other account due" : value.OperationId.HasValue
                        ? saleNumbers.GetValueOrDefault(value.OperationId.Value) ?? value.OperationId.Value.ToString()
                        : "Opening receivable",
                    FormatMoney(value.Amount))).ToList();
                var applied = approvedEffect.Sum(value => value.Amount);
                if (draft.Amount > applied)
                    effectFacts.Add(new PdfFact("Excess account credit", FormatMoney(draft.Amount - applied)));
                sections.Add(new PdfSection("Account allocation at approval", effectFacts));
            }
            var doc = BuildEnterpriseDocument(
                isCash ? "Cash collection receipt" : "Collection receipt",
                isCash ? "Cash collection and accountant approval detail" : "Collection and allocation detail",
                draft.Reference,
                summary,
                sections,
                language,
                GetUserDisplayName(currentUser.UserId, users),
                clock.UtcNow);
            var name = isCash ? "cash-receipt.pdf" : "payment-receipt.pdf";
            return await CreateDocumentExportAsync(doc, exportFormat, name, $"download://reports/payments/{id}/{name}", reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
        }

        var sub = await paymentsDbContext.InstallmentSubLogs
            .Include(value => value.MainLog)
            .FirstOrDefaultAsync(value => value.Id == id && !value.MainLog.IsDeleted, cancellationToken);
        if (sub is not null)
        {
            var operation = await operationsDbContext.OperationLogs.AsNoTracking()
                .FirstOrDefaultAsync(value => value.Id == sub.MainLog.OperationId && !value.IsDeleted, cancellationToken);
            var merchant = sub.MainLog.MerchantId.HasValue
                ? await crmDbContext.Merchants.AsNoTracking().FirstOrDefaultAsync(value => value.Id == sub.MainLog.MerchantId.Value && !value.IsDeleted, cancellationToken)
                : null;
            var actorIds = new[] { sub.DraftedBy, sub.ConfirmedBy ?? Guid.Empty, currentUser.UserId ?? Guid.Empty }
                .Where(value => value != Guid.Empty).Distinct().ToArray();
            var users = actorIds.Length == 0 ? new Dictionary<Guid, User>() : await identityDbContext.Users.AsNoTracking()
                .Where(value => actorIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, cancellationToken);
            var method = sub.PaymentMethod ?? sub.MainLog.PaymentMethod;
            var externalRef = PaymentReferenceService.FormatExternalTransactionReference(method, sub.TransactionReference);
            var isCash = string.Equals(method, "CashHandToHand", StringComparison.OrdinalIgnoreCase);
            var summary = new List<PdfFact>
            {
                new("Receipt no.", sub.Reference),
                new("Payment reference", sub.MainLog.Reference),
                new("Date", FormatDate(sub.DateReceived)),
                new("Method", DescribePaymentMethod(method)),
                new("Status", sub.SubLogStatus),
                new("Amount", FormatMoney(sub.Amount)),
                new("External reference", externalRef ?? "-")
            };
            var sections = new List<PdfSection>
            {
                new("Merchant", [
                    new PdfFact("Merchant / buyer", merchant?.BusinessName ?? operation?.ClientName ?? "Anonymous buyer"),
                    new PdfFact("Operation", operation?.OperationNumber ?? "Unavailable"),
                    new PdfFact("Payment reference", sub.MainLog.Reference),
                    new PdfFact("External reference", externalRef ?? "-")
                ], Note: sub.Notes is null ? null : $"Notes: {sub.Notes}")
            };
            var doc = BuildEnterpriseDocument(
                isCash ? "Cash collection receipt" : "Payment receipt",
                isCash ? "Cash collection and accountant approval detail" : "Financial collection and review detail",
                sub.Reference,
                summary,
                sections,
                language,
                GetUserDisplayName(currentUser.UserId, users),
                clock.UtcNow);
            var name = isCash ? "cash-receipt.pdf" : "payment-receipt.pdf";
            return await CreateDocumentExportAsync(doc, exportFormat, name, $"download://reports/payments/{id}/{name}", reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
        }

        var cash = await paymentsDbContext.CashRecords
            .FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (cash is not null)
        {
            var operation = cash.OperationId is { } opId
                ? await operationsDbContext.OperationLogs.AsNoTracking().FirstOrDefaultAsync(value => value.Id == opId && !value.IsDeleted, cancellationToken)
                : null;
            var effectiveMerchantId = cash.MerchantId ?? operation?.ClientId;
            var merchant = effectiveMerchantId is { } mId
                ? await crmDbContext.Merchants.AsNoTracking().FirstOrDefaultAsync(value => value.Id == mId && !value.IsDeleted, cancellationToken)
                : null;
            var actorIds = new[] { cash.CreatedBy, cash.ConfirmedBy ?? Guid.Empty, currentUser.UserId ?? Guid.Empty }
                .Where(value => value != Guid.Empty).Distinct().ToArray();
            var users = actorIds.Length == 0 ? new Dictionary<Guid, User>() : await identityDbContext.Users.AsNoTracking()
                .Where(value => actorIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, cancellationToken);
            var isRefund = string.Equals(cash.PaymentType, "CashRefund", StringComparison.OrdinalIgnoreCase);
            var externalRef = PaymentReferenceService.FormatExternalTransactionReference(cash.SubType, cash.TransactionReference);
            var summary = new List<PdfFact>
            {
                new("Receipt no.", cash.Reference),
                new("Date", FormatDateTime(cash.PaymentDate)),
                new("Merchant", merchant?.BusinessName ?? operation?.ClientName ?? "Anonymous buyer"),
                new("Method", DescribePaymentMethod(cash.SubType ?? cash.PaymentType)),
                new("Status", cash.Status),
                new("Amount", FormatMoney(cash.Amount)),
                new("External reference", externalRef ?? "-")
            };
            var sections = new List<PdfSection>
            {
                new("Operation", [
                    new PdfFact("Operation", operation?.OperationNumber ?? "-"),
                    new PdfFact("Type", DescribeCashRecordType(cash.PaymentType)),
                    new PdfFact("External reference", externalRef ?? "-"),
                    new PdfFact("Created by", GetUserDisplayName(cash.CreatedBy, users)),
                    new PdfFact("Confirmed by", cash.ConfirmedBy.HasValue ? GetUserDisplayName(cash.ConfirmedBy, users) : "-")
                ], Note: cash.Notes is null ? null : $"Notes: {cash.Notes}")
            };
            var doc = BuildEnterpriseDocument(
                isRefund ? "Refund receipt" : "Cash collection receipt",
                isRefund ? "Refund payout and settlement detail" : "Cash collection and accountant approval detail",
                cash.Reference,
                summary,
                sections,
                language,
                GetUserDisplayName(currentUser.UserId, users),
                clock.UtcNow);
            var name = isRefund ? "refund-receipt.pdf" : "cash-receipt.pdf";
            return await CreateDocumentExportAsync(doc, exportFormat, name, $"download://reports/payments/{id}/{name}", reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
        }

        var adjustment = await paymentsDbContext.FinancialAdjustments
            .FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (adjustment is not null)
        {
            var merchant = await crmDbContext.Merchants.AsNoTracking()
                .FirstOrDefaultAsync(value => value.Id == adjustment.MerchantId && !value.IsDeleted, cancellationToken);
            var operation = adjustment.OperationId is { } opId
                ? await operationsDbContext.OperationLogs.AsNoTracking().FirstOrDefaultAsync(value => value.Id == opId && !value.IsDeleted, cancellationToken)
                : null;
            var actorIds = new[] { adjustment.CreatedBy, adjustment.ReviewedBy ?? Guid.Empty, currentUser.UserId ?? Guid.Empty }
                .Where(value => value != Guid.Empty).Distinct().ToArray();
            var users = actorIds.Length == 0 ? new Dictionary<Guid, User>() : await identityDbContext.Users.AsNoTracking()
                .Where(value => actorIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, cancellationToken);
            var isRefund = string.Equals(adjustment.AdjustmentType, "CashRefund", StringComparison.OrdinalIgnoreCase);
            var externalRef = PaymentReferenceService.FormatExternalTransactionReference(adjustment.RefundPaymentMethod, adjustment.RefundTransactionReference);
            var summary = new List<PdfFact>
            {
                new("Receipt no.", adjustment.Reference),
                new("Date", FormatDateTime(adjustment.CreatedAt)),
                new("Merchant", merchant?.BusinessName ?? "-"),
                new("Type", adjustment.AdjustmentType),
                new("Status", adjustment.Status),
                new("Amount", FormatMoney(adjustment.Amount)),
                new("External reference", externalRef ?? "-")
            };
            var sections = new List<PdfSection>
            {
                new("Operation", [
                    new PdfFact("Operation", operation?.OperationNumber ?? "-"),
                    new PdfFact("Method", DescribePaymentMethod(adjustment.RefundPaymentMethod)),
                    new PdfFact("External reference", externalRef ?? "-"),
                    new PdfFact("Created by", GetUserDisplayName(adjustment.CreatedBy, users)),
                    new PdfFact("Reviewed by", adjustment.ReviewedBy.HasValue ? GetUserDisplayName(adjustment.ReviewedBy, users) : "-")
                ], Note: adjustment.Notes is null ? null : $"Notes: {adjustment.Notes}")
            };
            var doc = BuildEnterpriseDocument(
                isRefund ? "Refund receipt" : "Adjustment voucher",
                isRefund ? "Refund payout and settlement detail" : "Financial adjustment detail",
                adjustment.Reference,
                summary,
                sections,
                language,
                GetUserDisplayName(currentUser.UserId, users),
                clock.UtcNow);
            var name = isRefund ? "refund-receipt.pdf" : "adjustment-voucher.pdf";
            return await CreateDocumentExportAsync(doc, exportFormat, name, $"download://reports/payments/{id}/{name}", reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
        }

        return Results.NotFound();
    }

    private static async Task<IResult> GetMerchantStatementPdfAsync(
        Guid merchantId,
        string? language,
        string? format,
        DateTime? from,
        DateTime? to,
        CrmDbContext crmDbContext,
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        IdentityDbContext identityDbContext,
        ReportingDbContext reportingDbContext,
        MerchantAccountService merchantAccountService,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        DocumentExportJobService documentJobs,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        if (!TryResolveExportFormat(format, [ExportFormat.Pdf, ExportFormat.Excel], out var exportFormat)) return InvalidExportFormat();
        if (!ReportingServiceCollectionExtensions.TryParseLanguage(language, out _)) return InvalidDocumentLanguage();

        var merchant = await crmDbContext.Merchants.FirstOrDefaultAsync(value => value.Id == merchantId && !value.IsDeleted, cancellationToken);
        if (merchant is null)
        {
            return Results.NotFound();
        }

        if (!from.HasValue && !to.HasValue)
        {
            var today = clock.EgyptNow.Date;
            from = new DateTime(today.Year, today.Month, 1);
            to = from.Value.AddMonths(1).AddDays(-1);
        }

        var statement = await merchantAccountService.GetStatementAsync(merchantId, int.MaxValue, cancellationToken, from, to);
        var openingBalance = await merchantAccountService.GetOpeningBalanceAsync(merchantId, from, cancellationToken);
        var operations = await operationsDbContext.OperationLogs
            .Include(value => value.OperationLines)
            .Include(value => value.OperationVersions)
            .Where(value => value.ClientId == merchantId && !value.IsDeleted &&
                (!from.HasValue || value.CreatedAt >= from.Value.Date) &&
                (!to.HasValue || value.CreatedAt < to.Value.Date.AddDays(1)))
            .OrderByDescending(value => value.CreatedAt)
            .ToListAsync(cancellationToken);
        var merchantOperationIds = operations.Select(value => value.Id).ToArray();
        var notes = await crmDbContext.MerchantNotes
            .Where(value => value.MerchantId == merchantId &&
                (!from.HasValue || value.CreatedAt >= from.Value.Date) &&
                (!to.HasValue || value.CreatedAt < to.Value.Date.AddDays(1)))
            .OrderByDescending(value => value.CreatedAt)
            .ToListAsync(cancellationToken);
        var collectionDrafts = await paymentsDbContext.MerchantAccountCollectionDrafts.AsNoTracking()
            .Include(value => value.Account)
            .Where(value => value.Account.MerchantId == merchantId &&
                (!from.HasValue || (value.ConfirmedAt ?? value.DraftedAt) >= from.Value.Date) &&
                (!to.HasValue || (value.ConfirmedAt ?? value.DraftedAt) < to.Value.Date.AddDays(1)))
            .OrderByDescending(value => value.ConfirmedAt ?? value.DraftedAt)
            .ToListAsync(cancellationToken);
        var paymentLogs = await paymentsDbContext.MainPaymentLogs
            .Include(value => value.InstallmentSubLogs)
            .Where(value => !value.IsDeleted &&
                (value.MerchantId == merchantId ||
                 (value.MerchantId == null && merchantOperationIds.Contains(value.OperationId))) &&
                (!from.HasValue || value.InitializedAt >= from.Value.Date) &&
                (!to.HasValue || value.InitializedAt < to.Value.Date.AddDays(1)))
            .OrderByDescending(value => value.LastModifiedAt)
            .ToListAsync(cancellationToken);
        var adjustments = await paymentsDbContext.FinancialAdjustments
            .Where(value => value.MerchantId == merchantId &&
                (!from.HasValue || value.CreatedAt >= from.Value.Date) &&
                (!to.HasValue || value.CreatedAt < to.Value.Date.AddDays(1)))
            .OrderByDescending(value => value.CreatedAt)
            .ToListAsync(cancellationToken);
        var operationIds = operations.Select(value => value.Id)
            .Concat(paymentLogs.Select(value => value.OperationId))
            .Distinct()
            .ToArray();
        var cashRecords = await paymentsDbContext.CashRecords
            .Where(value => value.OperationId.HasValue && operationIds.Contains(value.OperationId.Value) &&
                (!from.HasValue || value.PaymentDate >= from.Value.Date) &&
                (!to.HasValue || value.PaymentDate < to.Value.Date.AddDays(1)))
            .OrderByDescending(value => value.PaymentDate)
            .ToListAsync(cancellationToken);
        var cashByOperation = cashRecords
            .GroupBy(value => value.OperationId!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<CashRecord>)group.ToList());
        var adjustmentsByLog = adjustments
            .Where(value => value.PaymentLogId.HasValue)
            .GroupBy(value => value.PaymentLogId!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<FinancialAdjustment>)group.ToList());
        var paymentBalances = paymentLogs.ToDictionary(
            log => log.Id,
            log => PaymentBalanceCalculator.Calculate(log, adjustmentsByLog.GetValueOrDefault(log.Id, []), cashByOperation.GetValueOrDefault(log.OperationId, [])));
        var userLookup = await LoadUserLookupAsync(identityDbContext, operations, paymentLogs, cashRecords, adjustments, notes, cancellationToken);
        var entryActorIds = statement.Select(value => value.PostedBy)
            .Concat(collectionDrafts.SelectMany(value => new[] { value.DraftedBy, value.ConfirmedBy ?? Guid.Empty }))
            .Where(value => value != Guid.Empty && !userLookup.ContainsKey(value)).Distinct().ToArray();
        if (entryActorIds.Length > 0)
        {
            foreach (var user in await identityDbContext.Users.Where(value => entryActorIds.Contains(value.Id)).ToListAsync(cancellationToken))
            {
                userLookup[user.Id] = user;
            }
        }

        var statementRefLookup = await PaymentReferenceService.GetReferencesByRecordIdsAsync(
            paymentsDbContext,
            statement.Select(value => value.SourceId)
                .Concat(statement.Where(value => value.PaymentId.HasValue).Select(value => value.PaymentId!.Value)),
            cancellationToken);

        // The statement table is the authoritative period ledger. Every summary
        // value is derived from these same posted rows so the visible
        // reconciliation cannot omit a movement that affected the balance.
        var periodSales = statement.Where(value => value.EntryType == "SaleCharge").Sum(value => value.DebitAmount);
        var periodCollections = statement.Where(value => value.EntryType == "Collection").Sum(value => value.CreditAmount);
        var periodRefunds = statement.Where(value => value.EntryType == "RefundPayout").Sum(value => value.DebitAmount);
        var periodReturnCredits = statement.Where(value => value.EntryType is "ReturnCredit" or "ExchangeCredit").Sum(value => value.CreditAmount);
        var periodAdditionalCharges = statement.Where(value => value.EntryType is "AdditionalCharge" or "ExchangeSurcharge").Sum(value => value.DebitAmount);
        var periodReductions = statement.Where(value => value.EntryType is "BalanceReduction" or "OpeningBalanceReversal").Sum(value => value.CreditAmount);
        var periodOpeningCharges = statement.Where(value => value.EntryType == "OpeningBalanceCharge").Sum(value => value.DebitAmount);
        var summarizedTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "SaleCharge", "Collection", "RefundPayout", "ReturnCredit", "ExchangeCredit", "AdditionalCharge", "ExchangeSurcharge", "BalanceReduction", "OpeningBalanceCharge", "OpeningBalanceReversal"
        };
        var periodOtherMovements = statement.Where(value => !summarizedTypes.Contains(value.EntryType)).Sum(value => value.DebitAmount - value.CreditAmount);
        var periodNetMovement = statement.Sum(value => value.DebitAmount - value.CreditAmount);
        var closingBalance = openingBalance + periodNetMovement;

        var summary = new List<PdfFact>
        {
            new("Merchant", merchant.BusinessName),
            new("Status", merchant.Status),
            new("Contact person", merchant.ContactPersonName),
            new("Phone", JoinValues(merchant.PhoneNumbers)),
            new("Statement period", from.HasValue || to.HasValue ? $"{from:dd/MM/yyyy} to {to:dd/MM/yyyy}" : "Current month"),
            new("Opening balance", FormatMoney(openingBalance)),
            new("Period sales", FormatMoney(periodSales)),
            new("Collections", FormatMoney(periodCollections)),
            new("Refunds/paybacks", FormatMoney(periodRefunds)),
            new("Closing balance", FormatMoney(closingBalance))
        };

        var sections = new List<PdfSection>
        {
            new(
                "Account summary",
                [
                    new PdfFact("Opening balance", FormatMoney(openingBalance)),
                    new PdfFact("Sales", FormatMoney(periodSales)),
                    new PdfFact("Collections", FormatMoney(periodCollections)),
                    new PdfFact("Refunds/paybacks", FormatMoney(periodRefunds)),
                    new PdfFact("Return and exchange credits", FormatMoney(periodReturnCredits)),
                    new PdfFact("Additional charges", FormatMoney(periodAdditionalCharges)),
                    new PdfFact("Amount reductions", FormatMoney(periodReductions)),
                    new PdfFact("Opening balance movements", FormatMoney(periodOpeningCharges)),
                    new PdfFact("Other posted movements", FormatMoney(periodOtherMovements)),
                    new PdfFact("Net period movement", FormatMoney(periodNetMovement)),
                    new PdfFact("Outstanding balance", FormatMoney(Math.Max(0m, closingBalance))),
                    new PdfFact("Closing balance", FormatMoney(closingBalance))
                ]),
            new(
                "Account activity",
                Tables:
                [
                    new PdfTableSection(
                        "Confirmed account activity",
                        ["When", "What happened", "Related record", "How", "External reference", "Added", "Reduced", "Balance", "Recorded by"],
                        statement.Select(entry =>
                        {
                            var references = new List<string>(2);
                            if (entry.OperationId is { } operationId)
                            {
                                var operationNumber = operations.FirstOrDefault(operation => operation.Id == operationId)?.OperationNumber;
                                if (!string.IsNullOrWhiteSpace(operationNumber)) references.Add(operationNumber);
                            }
                            if (statementRefLookup.TryGetValue(entry.SourceId, out var sourceCanonicalRef))
                            {
                                references.Add(sourceCanonicalRef);
                            }
                            else if (entry.PaymentId is { } paymentId && statementRefLookup.TryGetValue(paymentId, out var paymentReference))
                            {
                                references.Add(paymentReference);
                            }

                            return (IReadOnlyList<string>)new[]
                            {
                                FormatDateTime(entry.PostedAt),
                                DescribeMerchantAccountEntry(entry.EntryType),
                                references.Count > 0 ? string.Join(" · ", references) : entry.EntryType == "Collection" ? "Account collection" : "Related account activity",
                                DescribePaymentMethod(entry.PaymentMethod),
                                PaymentReferenceService.FormatExternalTransactionReference(entry.PaymentMethod, entry.TransactionReference) ?? "-",
                                FormatMoney(entry.DebitAmount),
                                FormatMoney(entry.CreditAmount),
                                FormatMoney(entry.RunningBalance),
                                GetUserDisplayName(entry.PostedBy, userLookup)
                            };
                        }).ToList(),
                        "No confirmed account activity was recorded.")
                ]),
            new(
                "Operations history",
                Tables:
                [
                    new PdfTableSection(
                        "Operations",
                        ["Operation", "Type", "Status", "Payment", "Total", "Created", "Confirmed", "Selling clerk"],
                        operations.Select(operation => (IReadOnlyList<string>)new[]
                        {
                            operation.OperationNumber,
                            DescribeOperationType(operation.OperationType),
                            operation.Status,
                            DescribePaymentMethod(operation.PaymentMethod),
                            FormatMoney(operation.OperationLines.Sum(line => line.LineTotal)),
                            FormatDateTime(operation.CreatedAt),
                            FormatDateTime(operation.ConfirmedAt),
                            GetUserDisplayName(operation.CreatedBy, userLookup)
                        }).ToList(),
                        "No operations were recorded for this merchant.")
                ]),
            new(
                "Payment history",
                Tables:
                [
                    new PdfTableSection(
                        "Collections",
                        ["Collection", "Date", "Source operation", "Method", "External reference", "Status", "Amount", "Recorded by"],
                        collectionDrafts.Select(draft => (IReadOnlyList<string>)new[]
                        {
                            draft.Reference,
                            FormatDateTime(draft.ConfirmedAt ?? draft.DraftedAt),
                            draft.SourceOperationId.HasValue
                                ? (operations.FirstOrDefault(operation => operation.Id == draft.SourceOperationId.Value)?.OperationNumber ?? "Merchant account")
                                : "Merchant account",
                            DescribePaymentMethod(draft.PaymentMethod),
                            PaymentReferenceService.FormatExternalTransactionReference(draft.PaymentMethod, draft.TransactionReference) ?? "-",
                            draft.Status,
                            FormatMoney(draft.Amount),
                            GetUserDisplayName(draft.ConfirmedBy ?? draft.DraftedBy, userLookup)
                        }).ToList(),
                        "No collections were recorded."),
                    new(
                        "Refund payouts",
                        ["Reference", "Date", "Operation", "Method", "External reference", "Amount", "Created by", "Notes"],
                        cashRecords.Where(record => string.Equals(record.PaymentType, "CashRefund", StringComparison.OrdinalIgnoreCase))
                            .Select(record => (IReadOnlyList<string>)new[]
                            {
                                record.Reference,
                                FormatDateTime(record.PaymentDate),
                                operations.FirstOrDefault(operation => operation.Id == record.OperationId)?.OperationNumber ?? "Related operation",
                                DescribePaymentMethod(record.SubType),
                                PaymentReferenceService.FormatExternalTransactionReference(record.SubType, record.TransactionReference) ?? "-",
                                FormatMoney(record.Amount),
                                GetUserDisplayName(record.CreatedBy, userLookup),
                                record.Notes ?? "-"
                            }).ToList(),
                        "No refund payouts were recorded."),
                    new(
                        "Adjustments",
                        ["Reference", "Date", "Type", "External reference", "Amount", "Status", "Created by", "Notes"],
                        adjustments.Select(adjustment => (IReadOnlyList<string>)new[]
                        {
                            adjustment.Reference,
                            FormatDateTime(adjustment.CreatedAt),
                            adjustment.AdjustmentType,
                            PaymentReferenceService.FormatExternalTransactionReference(adjustment.RefundPaymentMethod, adjustment.RefundTransactionReference) ?? "-",
                            FormatMoney(adjustment.Amount),
                            adjustment.Status,
                            GetUserDisplayName(adjustment.CreatedBy, userLookup),
                            adjustment.Notes ?? "-"
                        }).ToList(),
                        "No adjustments were recorded.")
                ]),
            new(
                "Notes",
                Tables:
                [
                    new PdfTableSection(
                        "Merchant notes",
                        ["Created", "Added by", "Note"],
                        notes.Select(note => (IReadOnlyList<string>)new[]
                        {
                            FormatDateTime(note.CreatedAt),
                            GetUserDisplayName(note.AddedBy, userLookup),
                            note.Note
                        }).ToList(),
                        "No notes were recorded.")
                ])
        };

        var document = BuildEnterpriseDocument(
            "Merchant statement",
            "Commercial relationship and financial position",
            merchant.Reference,
            summary,
            sections,
            language,
            GetUserDisplayName(currentUser.UserId, userLookup),
            clock.EgyptNow);
        var exportExtension = exportFormat == ExportFormat.Excel ? "xlsx" : "pdf";
        return await CreateDocumentExportAsync(document, exportFormat, $"merchant-statement.{exportExtension}", $"download://reports/merchants/{merchantId}/statement.{exportExtension}", reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
    }

    private static async Task<IResult> GetStocktakeSummaryPdfAsync(
        Guid id,
        string? language,
        string? format,
        string? groupingLevel,
        OperationsDbContext operationsDbContext,
        CatalogDbContext catalogDbContext,
        InventoryDbContext inventoryDbContext,
        IdentityDbContext identityDbContext,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        DocumentExportJobService documentJobs,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        if (!TryResolveExportFormat(format, [ExportFormat.Pdf, ExportFormat.Excel], out var exportFormat)) return InvalidExportFormat();
        if (!ReportingServiceCollectionExtensions.TryParseLanguage(language, out var documentLanguage)) return InvalidDocumentLanguage();
        if (ValidateItemGrouping(groupingLevel, "stocktake-summary", out var selectedGrouping) is { } groupingError) return groupingError;

        var session = await operationsDbContext.StocktakeSessions
            .Include(value => value.StocktakeAdjustmentLines)
            .FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (session is null)
        {
            return Results.NotFound();
        }

        var location = await inventoryDbContext.Locations.FirstOrDefaultAsync(value => value.Id == session.LocationId, cancellationToken);
        var skuIds = session.StocktakeAdjustmentLines.Select(value => value.SkuId).Distinct().ToArray();
        var skus = await catalogDbContext.Skus
            .Include(value => value.Product)
            .Where(value => skuIds.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, cancellationToken);
        var userLookup = await LoadUserLookupAsync(identityDbContext, session, cancellationToken);
        var stocktakeSessionLabel = BuildStocktakeSessionLabel(location?.Name, session.SessionDate, language);
        var summary = new List<PdfFact>
        {
            new("Session", stocktakeSessionLabel),
            new("Location", location?.Name ?? "Unavailable"),
            new("Status", session.Status),
            new("Performed by", GetUserDisplayName(session.PerformedBy, userLookup)),
            new("Confirmed by", GetUserDisplayName(session.ConfirmedBy, userLookup)),
            new("Created at", FormatDateTime(session.CreatedAt)),
            new("Confirmed at", FormatDateTime(session.ConfirmedAt)),
            new("Counted lines", (session.ProductsCounted ?? 0).ToString()),
            new("Total discrepancy", (session.TotalDiscrepancyUnits ?? 0).ToString())
        };

        var sections = new List<PdfSection>
        {
            new(
                "Actors",
                [
                    new PdfFact("Performed by", GetUserDisplayName(session.PerformedBy, userLookup)),
                    new PdfFact("Confirmed by", GetUserDisplayName(session.ConfirmedBy, userLookup)),
                    new PdfFact("Session date", FormatDateTime(session.SessionDate)),
                    new PdfFact("Confirmed at", FormatDateTime(session.ConfirmedAt))
                ]),
            new(
                "Summary",
                [
                    new PdfFact("Total counted", (session.ProductsCounted ?? 0).ToString()),
                    new PdfFact("Discrepancies", (session.TotalDiscrepancyUnits ?? 0).ToString()),
                    new PdfFact("Adjustment count", session.StocktakeAdjustmentLines.Count.ToString())
                ]),
            new(
                "Notes",
                [
                    new PdfFact("Notes", session.Notes ?? "-")
                ]),
            new(
                "Adjustment Lines",
                Tables:
                [
                    new PdfTableSection(
                        "Stocktake lines",
                        ["SKU", "Product", "Batch expiry", "System", "Physical", "Delta", "Note"],
                        session.StocktakeAdjustmentLines.Select(line =>
                        {
                            skus.TryGetValue(line.SkuId, out var sku);
                            return (IReadOnlyList<string>)new[]
                            {
                                sku?.SkuCode ?? "Unavailable",
                                sku?.Product.Name ?? "-",
                                FormatDate(line.ExpiryDate),
                                line.SystemQtyBefore.ToString(),
                                line.PhysicalCount.ToString(),
                                line.Delta.ToString(),
                                line.LineNote ?? "-"
                            };
                        }).ToList(),
                        "No stocktake lines were recorded.")
                ])
        };

        var document = BuildEnterpriseDocument(
            "Stocktake summary",
            "Physical count and discrepancy review",
            string.Empty,
            summary,
            sections,
            language,
            GetUserDisplayName(currentUser.UserId, userLookup),
            clock.UtcNow);
        if (!string.IsNullOrWhiteSpace(groupingLevel))
        {
            var details = session.StocktakeAdjustmentLines.Select(line =>
            {
                skus.TryGetValue(line.SkuId, out var sku);
                var piecesPerPack = line.PiecesPerPackSnapshot;
                var conversionKnown = piecesPerPack is > 0 || line.SystemPackCount == 0 && line.PhysicalPackCount == 0;
                var systemPieces = conversionKnown ? line.SystemPieceCount + line.SystemPackCount * (piecesPerPack ?? 0) : 0;
                var countedPieces = conversionKnown ? line.PhysicalPieceCount + line.PhysicalPackCount * (piecesPerPack ?? 0) : 0;
                var variancePieces = line.DeltaPhysicalPieces ?? (line.SystemPackCount == 0 && line.PhysicalPackCount == 0
                    ? line.PhysicalPieceCount - line.SystemPieceCount : (int?)null);
                var variant = string.Join(" · ", new[]
                {
                    sku?.ColorName,
                    sku?.PowerSign is not null || sku?.PowerValue.HasValue == true ? $"{sku?.PowerSign}{sku?.PowerValue?.ToString(CultureInfo.InvariantCulture)}" : null,
                    sku?.Size
                }.Where(value => !string.IsNullOrWhiteSpace(value)));
                return new ReportItemDetail(
                    sku?.ProductId ?? line.SkuId,
                    sku?.Product.Name ?? "-",
                    line.SkuId,
                    sku?.SkuCode ?? "Unavailable",
                    string.IsNullOrWhiteSpace(variant) ? null : variant,
                    session.LocationId,
                    location?.Name,
                    line.LotNumber,
                    line.ExpiryDate,
                    line.PhysicalPackCount,
                    0,
                    line.PhysicalPieceCount,
                    countedPieces,
                    0,
                    0,
                    conversionKnown,
                    conversionKnown ? systemPieces : null,
                    conversionKnown ? countedPieces : null,
                    variancePieces,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    null,
                    false,
                    string.IsNullOrWhiteSpace(line.LotNumber) || !line.ExpiryDate.HasValue);
            }).ToArray();
            var groupedTable = BuildStocktakeItemHierarchyTable(details, selectedGrouping, documentLanguage);
            var tables = exportFormat == ExportFormat.Excel ? new List<TableSection> { groupedTable } : document.Tables.ToList();
            var lineTableIndex = tables.FindIndex(value => string.Equals(value.Title, Localized("Stocktake lines", documentLanguage), StringComparison.Ordinal));
            if (lineTableIndex >= 0) tables[lineTableIndex] = groupedTable;
            document = document with
            {
                Tables = tables,
                Metadata = document.Metadata with { Landscape = true, RowCount = tables.Sum(value => value.Rows.Count) }
            };
        }
        var exportExtension = exportFormat == ExportFormat.Excel ? "xlsx" : "pdf";
        return await CreateDocumentExportAsync(document, exportFormat, $"stocktake-summary.{exportExtension}", $"download://reports/stocktakes/{id}/summary.{exportExtension}", reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
    }

    private static async Task<IResult> ListExportLogsAsync(
        int? page,
        int? pageSize,
        ReportingDbContext reportingDbContext,
        IdentityDbContext identityDbContext,
        CancellationToken cancellationToken)
    {
        var request = new PageRequest(page ?? 1, pageSize ?? 25);
        var query = reportingDbContext.ExportLogs.OrderByDescending(log => log.CreatedAt);
        var total = await query.CountAsync(cancellationToken);
        var logs = await query
            .Skip(request.Skip)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);

        var userIds = logs
            .Where(log => log.RequestedBy.HasValue)
            .Select(log => log.RequestedBy!.Value)
            .Distinct()
            .ToArray();
        var roles = await identityDbContext.Users
            .Where(user => userIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, user => user.Role, cancellationToken);

        var rows = logs.Select(log =>
        {
            var role = log.RequestedBy.HasValue && roles.TryGetValue(log.RequestedBy.Value, out var value)
                ? value
                : null;
            return new ExportLogResponse(log.Id, log.ReportType, log.RequestedBy, role, log.GeneratedUrl, log.CreatedAt);
        }).ToList();

        return Results.Ok(new PagedResult<ExportLogResponse>(rows, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> CreateExportLogAsync(
        CreateExportLogRequest request,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IAuditLogWriter auditLogWriter,
        CancellationToken cancellationToken)
    {
        var reportType = NormalizeExportReportType(request.ReportType);
        if (reportType is null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.ReportType)] = ["Report type must be a supported report export."] });
        }

        var export = new ExportLog
        {
            Id = Guid.NewGuid(),
            ReportType = reportType,
            RequestedBy = currentUser.UserId,
            GeneratedUrl = request.GeneratedUrl ?? $"demo://reports/{reportType}",
            CreatedAt = clock.EgyptNow
        };

        reportingDbContext.ExportLogs.Add(export);
        await reportingDbContext.SaveChangesAsync(cancellationToken);
        await auditLogWriter.WriteAsync("Export", export.Id, "Exported", new
        {
            Summary = $"Exported {reportType}.",
            RecordName = reportType,
            Changes = new[] { new { Field = "Report Type", Before = (string?)null, After = reportType } }
        }, cancellationToken: cancellationToken);
        return Results.Created($"/api/v1/reports/exports/{export.Id}", new ExportLogResponse(export.Id, export.ReportType, export.RequestedBy, currentUser.Role, export.GeneratedUrl, export.CreatedAt));
    }

    private static string? NormalizeExportReportType(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return ExportReportTypes.FirstOrDefault(type => string.Equals(type, trimmed, StringComparison.OrdinalIgnoreCase));
    }
    private static IReadOnlyList<IReadOnlyList<string>> BuildOperationActorTimeline(
        OperationLog operation,
        IReadOnlyDictionary<Guid, User> userLookup)
    {
        var rows = new List<IReadOnlyList<string>>
        {
            new[]
            {
                "Created",
                GetUserDisplayName(operation.CreatedBy, userLookup),
                FormatDateTime(operation.CreatedAt)
            }
        };

        if (operation.ConfirmedBy.HasValue || operation.ConfirmedAt.HasValue)
        {
            rows.Add(new[]
            {
                "Confirmed / last action",
                GetUserDisplayName(operation.ConfirmedBy, userLookup),
                FormatDateTime(operation.ConfirmedAt)
            });
        }

        foreach (var version in operation.OperationVersions.OrderBy(value => value.VersionNumber))
        {
            rows.Add(new[]
            {
                $"Version {version.VersionNumber}",
                GetUserDisplayName(version.EditedBy, userLookup),
                FormatDateTime(version.EditedAt)
            });
        }

        return rows;
    }

    private static string PaymentSettlementStatus(PaymentBalanceSnapshot balance) =>
        balance.RefundDue > 0m ? "RefundDue" :
        balance.PendingCollections > 0m ? "ReviewPending" :
        balance.RemainingAmount <= 0m ? "Settled" : "Outstanding";

    private static string DescribePaymentMethod(string? value)
    {
        return value switch
        {
            null or "" => "-",
            "CashHandToHand" => "Cash hand to hand",
            "CashTransaction" => "Bank transfer",
            "BankTransfer" => "Bank transfer",
            "Wallet" => "Wallet",
            "MerchantAccount" => "Merchant account",
            "Installment" or "Installlaugment" => "Merchant account",
            _ => value
        };
    }

    private static string DescribeOperationType(string? value) => value switch
    {
        "WholesaleSale" => "Wholesale sale",
        "RetailSale" => "Retail sale",
        "Return" => "Return",
        "Change" => "Exchange",
        "InventoryReceipt" => "Inventory receipt",
        "WarehouseTransfer" => "Warehouse transfer",
        "Reserve" => "Representative reserve",
        "WriteOff" => "Write-off",
        _ => string.IsNullOrWhiteSpace(value) ? "-" : value
    };

    private static string DescribeCashRecordType(string? value) => value switch
    {
        "CashReceived" => "Money received",
        "CashRefund" => "Money refunded",
        _ => string.IsNullOrWhiteSpace(value) ? "-" : value
    };

    private static string DescribeMerchantAccountEntry(string entryType) => entryType switch
    {
        "SaleCharge" => "Sale added",
        "ReturnCredit" => "Return accepted",
        "ExchangeSurcharge" => "Exchange amount added",
        "ExchangeCredit" => "Exchange credit added",
        "Collection" => "Money received",
        "RefundPayout" => "Money refunded",
        "AdditionalCharge" => "Additional charge added",
        "BalanceReduction" => "Amount reduced",
        _ => "Account activity"
    };

    private static string FormatOperationLineSection(string? value)
    {
        return value switch
        {
            ChangeOut => "Returned",
            ChangeIn => "Replacement",
            null or "" => "-",
            _ => value
        };
    }

    private static string FormatMoney(decimal value) => value.ToString("0.####");

    private static string SaleLineType(string? lineType, string? pricingMode, int bonusQuantity) => lineType ??
        (string.Equals(pricingMode, "PromotionFree", StringComparison.OrdinalIgnoreCase) || bonusQuantity > 0 ? "Bonus" :
         string.Equals(pricingMode, "Promotion50", StringComparison.OrdinalIgnoreCase) ? "Offer" : "Paid");

    private static string FormatDate(DateOnly? value) => value?.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture) ?? "-";

    private static string FormatDate(DateOnly value) => value.ToString("dd/MM/yyyy", System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatDateTime(DateTime? value) => value?.ToString("dd/MM/yyyy HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) ?? "-";

    private static string BuildStocktakeSessionLabel(string? locationName, DateTime sessionDate, string? language)
    {
        var languageTag = language?.Trim().ToLowerInvariant();
        var location = string.IsNullOrWhiteSpace(locationName)
            ? languageTag == "ar" ? "موقع غير متاح" : languageTag == "bi" ? "موقع غير متاح / Location unavailable" : "Location unavailable"
            : locationName;
        var label = languageTag == "ar" ? "جلسة جرد" : languageTag == "bi" ? "جلسة جرد / Stocktake session" : "Stocktake session";
        return $"{label} · {location} · {FormatDateTime(sessionDate)}";
    }

    private static string JoinValues(IEnumerable<string>? values)
    {
        var items = values?.Where(value => !string.IsNullOrWhiteSpace(value)).ToArray() ?? [];
        return items.Length == 0 ? "-" : string.Join(", ", items);
    }

    private static string GetLocationName(Guid? locationId, IReadOnlyDictionary<Guid, Location> locations)
    {
        if (!locationId.HasValue)
        {
            return "-";
        }

        return locations.TryGetValue(locationId.Value, out var location)
            ? location.Name
            : "Unavailable";
    }

    private static string GetUserDisplayName(Guid? userId, IReadOnlyDictionary<Guid, User> users)
    {
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return "-";
        }

        return users.TryGetValue(userId.Value, out var user)
            ? (string.IsNullOrWhiteSpace(user.FullName) ? user.Username : user.FullName)
            : "Unavailable";
    }

    private static async Task LogExportAsync(
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        string reportType,
        string generatedUrl,
        CancellationToken cancellationToken)
    {
        reportingDbContext.ExportLogs.Add(new ExportLog
        {
            Id = Guid.NewGuid(),
            ReportType = reportType,
            RequestedBy = currentUser.UserId,
            GeneratedUrl = generatedUrl,
            CreatedAt = clock.EgyptNow
        });
        await reportingDbContext.SaveChangesAsync(cancellationToken);
    }

    private static async Task<Dictionary<Guid, User>> LoadUserLookupAsync(
        IdentityDbContext identityDbContext,
        OperationLog? operation,
        MainPaymentLog? paymentLog,
        IEnumerable<CashRecord> cashRecords,
        IEnumerable<FinancialAdjustment> adjustments,
        CancellationToken cancellationToken)
    {
        var ids = new List<Guid>();

        if (operation is not null)
        {
            ids.Add(operation.CreatedBy);
            if (operation.ConfirmedBy.HasValue) ids.Add(operation.ConfirmedBy.Value);
            ids.AddRange(operation.OperationVersions.Select(version => version.EditedBy));
        }

        if (paymentLog is not null)
        {
            ids.Add(paymentLog.InitializedBy);
            if (paymentLog.AssignedTo.HasValue) ids.Add(paymentLog.AssignedTo.Value);
            if (paymentLog.LastModifiedBy.HasValue) ids.Add(paymentLog.LastModifiedBy.Value);
            ids.AddRange(paymentLog.InstallmentSubLogs.Select(value => value.DraftedBy));
            ids.AddRange(paymentLog.InstallmentSubLogs.Where(value => value.ConfirmedBy.HasValue).Select(value => value.ConfirmedBy!.Value));
        }

        ids.AddRange(cashRecords.Select(value => value.CreatedBy));
        ids.AddRange(adjustments.Select(value => value.CreatedBy));

        var distinctIds = ids.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            return [];
        }

        return await identityDbContext.Users
            .Where(user => distinctIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, cancellationToken);
    }

    private static async Task<Dictionary<Guid, User>> LoadUserLookupAsync(
        IdentityDbContext identityDbContext,
        IEnumerable<OperationLog> operations,
        IEnumerable<MainPaymentLog> paymentLogs,
        IEnumerable<CashRecord> cashRecords,
        IEnumerable<FinancialAdjustment> adjustments,
        IEnumerable<MerchantNote> notes,
        CancellationToken cancellationToken)
    {
        var ids = operations.Select(value => value.CreatedBy)
            .Concat(operations.Where(value => value.ConfirmedBy.HasValue).Select(value => value.ConfirmedBy!.Value))
            .Concat(operations.SelectMany(value => value.OperationVersions.Select(version => version.EditedBy)))
            .Concat(paymentLogs.Select(value => value.InitializedBy))
            .Concat(paymentLogs.Where(value => value.AssignedTo.HasValue).Select(value => value.AssignedTo!.Value))
            .Concat(paymentLogs.Where(value => value.LastModifiedBy.HasValue).Select(value => value.LastModifiedBy!.Value))
            .Concat(paymentLogs.SelectMany(value => value.InstallmentSubLogs.Select(sub => sub.DraftedBy)))
            .Concat(paymentLogs.SelectMany(value => value.InstallmentSubLogs.Where(sub => sub.ConfirmedBy.HasValue).Select(sub => sub.ConfirmedBy!.Value)))
            .Concat(cashRecords.Select(value => value.CreatedBy))
            .Concat(adjustments.Select(value => value.CreatedBy))
            .Concat(notes.Select(value => value.AddedBy))
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();

        if (ids.Length == 0)
        {
            return [];
        }

        return await identityDbContext.Users
            .Where(user => ids.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, cancellationToken);
    }

    private static async Task<Dictionary<Guid, User>> LoadUserLookupAsync(
        IdentityDbContext identityDbContext,
        StocktakeSession session,
        CancellationToken cancellationToken)
    {
        var ids = new[] { session.PerformedBy, session.ConfirmedBy ?? Guid.Empty }
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();

        if (ids.Length == 0)
        {
            return [];
        }

        return await identityDbContext.Users
            .Where(user => ids.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, cancellationToken);
    }

    private static async Task<Dictionary<Guid, User>> LoadUserLookupAsync(
        IdentityDbContext identityDbContext,
        SupplyShipment shipment,
        CancellationToken cancellationToken)
    {
        var ids = new[]
        {
            shipment.CreatedBy,
            shipment.UpdatedBy ?? Guid.Empty,
            shipment.ConfirmedBy ?? Guid.Empty,
            shipment.CancelledBy ?? Guid.Empty
        }
        .Concat(shipment.HistoryLogs.Select(history => history.ActorUserId))
        .Where(id => id != Guid.Empty)
        .Distinct()
        .ToArray();

        if (ids.Length == 0)
        {
            return [];
        }

        return await identityDbContext.Users
            .Where(user => ids.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, cancellationToken);
    }

}

public sealed record StockReportRow(Guid LocationId, string LocationName, string LocationType, Guid SkuId, string? SkuCode, string? ProductName, int AvailableQty, int ReservedInWarehouseQty, int ReservedWithRepQty, int? TargetQty, DateTime LastUpdated, string? ColorName = null, int? PiecesPerPack = null, int LoosePieceQuantity = 0, string? ProductType = null, IReadOnlyList<ReportItemDetail>? Items = null);

public sealed record FinancialSummaryResponse(
    decimal TotalSales,
    decimal ActualCollected,
    decimal RemainingReceivable,
    decimal OpeningReceivable,
    decimal MerchantObligationRemaining,
    decimal ExpectedCashOnHand,
    decimal ExpectedBankBalance,
    decimal ExpectedWalletBalance)
{
    public decimal TotalExpectedLiquidFunds => ExpectedCashOnHand + ExpectedBankBalance + ExpectedWalletBalance;
}

public sealed record OperationReportRow(Guid Id, string OperationNumber, string? ExternalReference, string OperationType, string Status, Guid? MerchantId, string? ClientName, string? PaymentMethod, int Quantity, int BonusQuantity, decimal Total, DateTime CreatedAt, DateTime? ConfirmedAt)
{
    public IReadOnlyList<ReportItemDetail> Items { get; init; } = [];
}

public sealed record PaymentReportRow(Guid Id, Guid OperationId, string? OperationNumber, Guid? MerchantId, string PaymentMethod, decimal TotalAmount, decimal AmountPaid, decimal RemainingAmount, string Status, string SettlementStatus, Guid? AssignedTo, DateTime LastModifiedAt, decimal RefundDue)
{
    public string Reference { get; init; } = "";
    public string RecordKind { get; init; } = "OtherPayment";
    public string? ExternalTransactionReference { get; init; }
    public decimal? ReturnSettlementRemaining { get; init; }
    public decimal? QuotedDeliveryFee { get; init; }
    public decimal? QuotedCodCharge { get; init; }
}

public sealed record SupplyLandedCostReportRow(Guid Id, string ShipmentNumber, string SupplierName, string? InvoiceNumber, DateTime ShipmentDate, string Status, int Quantity, decimal ProductSubtotal, decimal CostSubtotal, decimal LandedTotal, Guid? InventoryReceiptOperationId, string? InventoryReceiptOperationNumber)
{
    public bool HasImportCosts { get; init; }
    public IReadOnlyList<ReportItemDetail> Items { get; init; } = [];
}

public sealed record MerchantBalanceReportRow(Guid MerchantId, string BusinessName, string Status, decimal TotalSales, decimal NetCollected, decimal RemainingOwed, decimal Refunds, decimal AcceptedReturnValue, decimal AdditionalCharges, decimal AmountReductions);
public sealed record MerchantExpiryRecallReportRow(Guid MerchantId, string MerchantName, Guid ProductId, string ProductName, DateOnly ExpiryDate, int SoldPhysicalPieces, int ReturnedPhysicalPieces, int RemainingPhysicalPieces, bool HasLegacyUnitUnknown, IReadOnlyList<MerchantExpiryRecallSkuRow> Skus, string Status, DateTime CreatedAt, DateTime UpdatedAt, DateTime? ResolvedAt, string? ResolutionNote, string? NoStockApprovalNote);
public sealed record MerchantExpiryRecallSkuRow(Guid SkuId, string SkuCode, int SoldPhysicalPieces, int ReturnedPhysicalPieces, int RemainingPhysicalPieces, bool HasLegacyUnitUnknown, IReadOnlyList<MerchantHistorySource> Sources);

public sealed record CreateExportLogRequest(string ReportType, string? GeneratedUrl);

public sealed record ExportLogResponse(Guid Id, string ReportType, Guid? RequestedBy, string? RequestedByRole, string? GeneratedUrl, DateTime CreatedAt);

internal sealed record PdfFact(string Label, string Value);

internal sealed record PdfTableSection(string Title, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows, string EmptyMessage);

internal sealed record PdfSection(
    string Title,
    IReadOnlyList<PdfFact>? Facts = null,
    IReadOnlyList<PdfTableSection>? Tables = null,
    string? Note = null);
