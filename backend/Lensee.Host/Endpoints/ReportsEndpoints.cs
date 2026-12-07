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
        .Select(descriptor => new
        {
            descriptor.Key,
            template = descriptor.Template.ToString().ToLowerInvariant(),
            formats = descriptor.Formats.Select(FormatValue).OrderBy(value => value).ToArray(),
            languages = descriptor.Languages.Select(LanguageValue).OrderBy(value => value).ToArray(),
            descriptor.Filters,
            descriptor.AuthorizationPolicy,
            descriptor.LocationScoped,
            descriptor.IsDocument
        }));

    private static async Task<IResult> ExportReportAsync(
        string key,
        string? format,
        string? language,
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
        IReportCatalog reportCatalog,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        ICurrentUser currentUser,
        IClock clock,
        DocumentExportJobService documentJobs,
        HttpRequest httpRequest,
        CancellationToken cancellationToken)
    {
        if (!reportCatalog.TryGet(key, out var descriptor) || descriptor.IsDocument)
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
                    "financial-summary" => await GetFinancialSummaryAsync(operationsDbContext, paymentsDbContext, financeDbContext, cancellationToken),
                    "stock" => await GetStockReportAsync(locationId, inventoryDbContext, catalogDbContext, currentUser, reportingOptions, cancellationToken, requestedPage, requestedPageSize, forExport: exportAllRows),
                    "operations" => await GetOperationsReportAsync(from, to, operationType, operationsDbContext, reportingOptions, cancellationToken, requestedPage, requestedPageSize, forExport: exportAllRows),
                    "payments" => await GetPaymentsReportAsync(operationsDbContext, paymentsDbContext, reportingOptions, cancellationToken, requestedPage, requestedPageSize, forExport: exportAllRows),
                    "supply" => await GetSupplyLandedCostReportAsync(from, to, status, operationsDbContext, reportingOptions, cancellationToken, requestedPage, requestedPageSize, forExport: exportAllRows),
                    "merchant-balances" => await GetMerchantBalancesReportAsync(crmDbContext, merchantAccountService, reportingOptions, cancellationToken, requestedPage, requestedPageSize, forExport: exportAllRows),
                    _ => Results.NotFound()
                };

                return queryResult is IStatusCodeHttpResult { StatusCode: >= 400 }
                    ? (Result: queryResult, Document: (DocumentModel?)null)
                    : queryResult is IValueHttpResult valueResult && valueResult.Value is not null
                    ? (Result: queryResult, Document: BuildAnalyticalDocument(key, UnwrapReportPage(valueResult.Value), documentLanguage, currentUser.Role, clock.UtcNow))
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

        return key.ToLowerInvariant() switch
        {
            "operation-bill" => await GetOperationBillPdfAsync(id, language, format, operationsDbContext, paymentsDbContext, crmDbContext, inventoryDbContext, identityDbContext, reportingDbContext, merchantAccountService, currentUser, clock, exportService, documentJobs, httpRequest, cancellationToken),
            "payment-receipt" or "cash-receipt" => await GetPaymentReceiptPdfAsync(id, language, format, paymentsDbContext, operationsDbContext, crmDbContext, identityDbContext, reportingDbContext, merchantAccountService, currentUser, clock, exportService, documentJobs, httpRequest, cancellationToken),
            "supply-landed-cost" => await GetSupplyLandedCostPdfAsync(id, language, format, operationsDbContext, identityDbContext, reportingDbContext, currentUser, clock, exportService, documentJobs, httpRequest, cancellationToken),
            "merchant-statement" => await GetMerchantStatementPdfAsync(id, language, format, null, null, crmDbContext, operationsDbContext, paymentsDbContext, identityDbContext, reportingDbContext, merchantAccountService, currentUser, clock, exportService, documentJobs, httpRequest, cancellationToken),
            "stocktake-summary" => await GetStocktakeSummaryPdfAsync(id, language, format, operationsDbContext, catalogDbContext, inventoryDbContext, identityDbContext, reportingDbContext, currentUser, clock, exportService, documentJobs, httpRequest, cancellationToken),
            _ => Results.NotFound()
        };
    }

    private static async Task<IResult> GetFinancialSummaryAsync(
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        FinanceDbContext financeDbContext,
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
        var effectiveOperationIds = operationEffects.Where(value => value.Effect != 0m).Select(value => value.Id).ToArray();
        var operationNet = operationEffects.Sum(value => value.Effect);

        var confirmedSubLogs = await paymentsDbContext.InstallmentSubLogs.AsNoTracking()
            .Where(value => !value.MainLog.IsDeleted && value.SubLogStatus == "Confirmed" && effectiveOperationIds.Contains(value.MainLog.OperationId))
            .SumAsync(value => (decimal?)value.Amount, cancellationToken) ?? 0m;
        var cashTotals = await paymentsDbContext.CashRecords.AsNoTracking()
            .Where(value => value.Status == Completed && value.OperationId.HasValue && effectiveOperationIds.Contains(value.OperationId.Value))
            .GroupBy(value => value.PaymentType)
            .Select(group => new { PaymentType = group.Key, Amount = group.Sum(value => value.Amount) })
            .ToDictionaryAsync(value => value.PaymentType, value => value.Amount, cancellationToken);
        var adjustmentTotals = await paymentsDbContext.FinancialAdjustments.AsNoTracking()
            .Where(value => value.Status == Completed)
            .GroupBy(value => value.AdjustmentType)
            .Select(group => new { AdjustmentType = group.Key, Amount = group.Sum(value => value.Amount) })
            .ToDictionaryAsync(value => value.AdjustmentType, value => value.Amount, cancellationToken);

        // Treasury metrics are derived from the immutable Finance ledger rather
        // than mutable payment projections. Legacy rows above are retained only
        // for backwards-compatible operation-scope discovery.
        var ledgerRows = await financeDbContext.FinanceLedgerEntries.AsNoTracking()
            .Include(value => value.FinanceAccount)
            .Where(value => value.Status == "Posted")
            .Select(value => new { value.Direction, value.Amount, value.SourceType, AccountType = value.FinanceAccount.Type })
            .ToListAsync(cancellationToken);
        var actualCollected = ledgerRows
            .Where(value => value.Direction == "Credit" && value.SourceType is "MerchantCollection" or "CashRecord" or "InstallmentSubLog")
            .Sum(value => value.Amount);
        var openObligations = paymentsDbContext.MerchantOperationObligations.AsNoTracking()
            .Where(value => value.Status != "Settled" && value.Status != "Reversed")
            .Select(value => new
            {
                value.SourceType,
                Remaining = value.OriginalAmount - (paymentsDbContext.EffectiveAllocations()
                    .Where(allocation => allocation.ObligationId == value.Id)
                    .Sum(allocation => (decimal?)allocation.Amount) ?? 0m)
            });
        var obligationRows = await openObligations.ToListAsync(cancellationToken);
        var openingRemaining = obligationRows.Where(value => value.SourceType == "OpeningBalanceCharge").Sum(value => value.Remaining);
        var merchantRemaining = obligationRows.Sum(value => value.Remaining);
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
        var balances = await query
            .OrderBy(balance => balance.Location.Name)
            .ThenBy(balance => balance.SkuId)
            .Skip(request.Skip)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);

        var skuIds = balances.Select(balance => balance.SkuId).Distinct().ToArray();
        var loosePieces = await inventoryDbContext.OpenedPieceLots
            .Where(lot => skuIds.Contains(lot.SkuId) && (!effectiveLocationId.HasValue || lot.LocationId == effectiveLocationId.Value))
            .GroupBy(lot => new { lot.LocationId, lot.SkuId })
            .Select(group => new { group.Key.LocationId, group.Key.SkuId, LoosePieces = group.Sum(lot => lot.LoosePieceQuantity) })
            .ToDictionaryAsync(value => (value.LocationId, value.SkuId), value => value.LoosePieces, cancellationToken);
        var skus = await catalogDbContext.Skus
            .Include(sku => sku.Product)
            .Where(sku => skuIds.Contains(sku.Id))
            .ToDictionaryAsync(sku => sku.Id, cancellationToken);

        var rows = balances.Select(balance =>
        {
            skus.TryGetValue(balance.SkuId, out var sku);
            loosePieces.TryGetValue((balance.LocationId, balance.SkuId), out var loosePieceQuantity);
            return new StockReportRow(
                balance.LocationId,
                balance.Location.Name,
                balance.Location.LocationType,
                balance.SkuId,
                sku?.SkuCode,
                sku?.Product.Name,
                balance.AvailableQty,
                balance.ReservedInWarehouseQty,
                balance.ReservedWithRepQty,
                balance.TargetQty,
                balance.LastUpdated,
                sku?.ColorName,
                sku?.Product.PiecesPerPack,
                loosePieceQuantity,
                sku?.Product.ProductType);
        }).ToList();

        return Results.Ok(new PagedResult<StockReportRow>(rows, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> GetStockCsvAsync(
        Guid? locationId,
        string? language,
        InventoryDbContext inventoryDbContext,
        CatalogDbContext catalogDbContext,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken)
    {
        var result = await GetStockReportAsync(locationId, inventoryDbContext, catalogDbContext, currentUser, reportingOptions, cancellationToken, 1, reportingOptions.Value.MaxExportRows + 1, forExport: true);
        if (result is IValueHttpResult { Value: PagedResult<StockReportRow> rows })
        {
            return await ExportLegacyCsvAsync("stock", rows.Items.ToList(), language, reportingDbContext, currentUser, clock, exportService, reportingOptions, cancellationToken);
        }

        return result;
    }
    private static async Task<IResult> GetOperationsReportAsync(
        DateTime? from,
        DateTime? to,
        string? operationType,
        OperationsDbContext operationsDbContext,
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
            operation.ConfirmedAt)).ToList();

        return Results.Ok(new PagedResult<OperationReportRow>(rows, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> GetOperationsCsvAsync(
        DateTime? from,
        DateTime? to,
        string? operationType,
        string? language,
        OperationsDbContext operationsDbContext,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken)
    {
        var result = await GetOperationsReportAsync(from, to, operationType, operationsDbContext, reportingOptions, cancellationToken, 1, reportingOptions.Value.MaxExportRows + 1, forExport: true);
        if (result is IValueHttpResult { Value: PagedResult<OperationReportRow> rows })
        {
            return await ExportLegacyCsvAsync("operations", rows.Items.ToList(), language, reportingDbContext, currentUser, clock, exportService, reportingOptions, cancellationToken);
        }

        return result;
    }
    private static async Task<IResult> GetPaymentsReportAsync(
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken,
        int page = 1,
        int pageSize = 50,
        string? sortBy = null,
        string? sortDirection = null,
        bool forExport = false)
    {
        var allowedSorts = new HashSet<string>(StringComparer.Ordinal) { "lastModifiedAt", "totalAmount" };
        if (!TryNormalizeSort(sortBy, sortDirection, allowedSorts, "lastModifiedAt", out var normalizedSort, out var descending))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["sortBy"] = ["Sort field is not valid."] });
        }
        var query = paymentsDbContext.MainPaymentLogs
            .Include(log => log.InstallmentSubLogs)
            .Where(log => !log.IsDeleted)
            .AsQueryable();
        var request = NormalizeReportPage(page, pageSize, forExport ? reportingOptions.Value.MaxExportRows + 1 : reportingOptions.Value.MaxPageSize, forExport);
        var total = await query.CountAsync(cancellationToken);
        var ordered = normalizedSort == "totalAmount"
            ? (descending ? query.OrderByDescending(log => log.TotalAmount) : query.OrderBy(log => log.TotalAmount))
            : (descending ? query.OrderByDescending(log => log.LastModifiedAt) : query.OrderBy(log => log.LastModifiedAt));
        var logs = await ordered
            .Skip(request.Skip)
            .Take(request.PageSize)
            .ToListAsync(cancellationToken);
        var operationIds = logs.Select(log => log.OperationId).Distinct().ToArray();
        var operationContexts = await operationsDbContext.OperationLogs
            .Where(operation => operationIds.Contains(operation.Id))
            .ToDictionaryAsync(operation => operation.Id, operation => new { operation.OperationNumber, operation.ClientId }, cancellationToken);
        var logIds = logs.Select(log => log.Id).ToArray();
        var cashByOperation = (await paymentsDbContext.CashRecords
            .Where(record => record.OperationId.HasValue && operationIds.Contains(record.OperationId.Value))
            .ToListAsync(cancellationToken))
            .GroupBy(record => record.OperationId!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<CashRecord>)group.ToList());
        var adjustmentsByLog = (await paymentsDbContext.FinancialAdjustments
            .Where(adjustment => adjustment.PaymentLogId.HasValue && logIds.Contains(adjustment.PaymentLogId.Value))
            .ToListAsync(cancellationToken))
            .GroupBy(adjustment => adjustment.PaymentLogId!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<FinancialAdjustment>)group.ToList());
        var rows = logs.Select(log =>
        {
            var balance = PaymentBalanceCalculator.Calculate(
                log,
                adjustmentsByLog.GetValueOrDefault(log.Id, []),
                cashByOperation.GetValueOrDefault(log.OperationId, []));
            return new PaymentReportRow(
                log.Id,
                log.OperationId,
                null,
                log.MerchantId ?? operationContexts.GetValueOrDefault(log.OperationId)?.ClientId,
                log.PaymentMethod,
                log.TotalAmount,
                balance.ConfirmedCollections,
                balance.RemainingAmount,
                log.Status,
                PaymentSettlementStatus(balance),
                log.AssignedTo,
                log.LastModifiedAt,
                balance.RefundDue);
        }).ToList();

        rows = rows.Select(row => row with
        {
            OperationNumber = operationContexts.TryGetValue(row.OperationId, out var operation) ? operation.OperationNumber : null
        }).ToList();

        return Results.Ok(new PagedResult<PaymentReportRow>(rows, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> GetPaymentsCsvAsync(
        string? language,
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken)
    {
        var result = await GetPaymentsReportAsync(operationsDbContext, paymentsDbContext, reportingOptions, cancellationToken, 1, reportingOptions.Value.MaxExportRows + 1, forExport: true);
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
        var rows = await ordered
            .Skip(request.Skip)
            .Take(request.PageSize)
            .Select(shipment => new SupplyLandedCostReportRow(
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
                shipment.InventoryReceiptOperation == null ? null : shipment.InventoryReceiptOperation.OperationNumber))
            .ToListAsync(cancellationToken);

        return Results.Ok(new PagedResult<SupplyLandedCostReportRow>(rows, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> GetSupplyLandedCostCsvAsync(
        DateTime? from,
        DateTime? to,
        string? status,
        string? language,
        OperationsDbContext operationsDbContext,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken)
    {
        var result = await GetSupplyLandedCostReportAsync(from, to, status, operationsDbContext, reportingOptions, cancellationToken, 1, reportingOptions.Value.MaxExportRows + 1, forExport: true);
        if (result is IValueHttpResult { Value: PagedResult<SupplyLandedCostReportRow> rows })
        {
            return await ExportLegacyCsvAsync("supply", rows.Items.ToList(), language, reportingDbContext, currentUser, clock, exportService, reportingOptions, cancellationToken);
        }

        return result;
    }
    private static async Task<IResult> GetSupplyLandedCostPdfAsync(
        Guid id,
        string? language,
        string? format,
        OperationsDbContext operationsDbContext,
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
        if (!ReportingServiceCollectionExtensions.TryParseLanguage(language, out _)) return InvalidDocumentLanguage();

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
            new("Products", FormatMoney(shipment.ProductSubtotal)),
            new("Import costs", FormatMoney(shipment.CostSubtotal)),
            new("Landed total", FormatMoney(shipment.LandedTotal)),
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
                        ["SKU", "Product", "Qty", "Unit price", "Line", "Allocated", "Landed unit", "Lot", "Expiry"],
                        shipment.Lines.Select(line => (IReadOnlyList<string>)new[]
                        {
                            line.SkuCodeSnapshot,
                            line.ProductNameSnapshot,
                            line.Quantity.ToString(),
                            line.UnitPrice?.ToString("0.####") ?? "-",
                            FormatMoney(line.LineSubtotal),
                            FormatMoney(line.AllocatedCost),
                            FormatMoney(line.LandedUnitCost),
                            line.LotNumber ?? "-",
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
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        CrmDbContext crmDbContext,
        InventoryDbContext inventoryDbContext,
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
        var isMerchantAccountSale = isSale && merchant is not null && operation.ClientId.HasValue;
        var isReturn = operation.OperationType == Return;
        var isChangeOperation = string.Equals(operation.OperationType, Change, StringComparison.OrdinalIgnoreCase);
        var onlineCodCharge = operation.OperationType == RetailSale && operation.SalesChannel is ("Online" or "Shopify") ? operation.CodCharge : 0m;
        var onlineDeliveryFee = operation.OperationType == RetailSale && operation.SalesChannel is ("Online" or "Shopify") ? operation.DeliveryFee : 0m;
        var returnLineIds = isReturn ? operation.OperationLines.Select(line => line.Id).ToArray() : [];
        var returnSourceTrace = returnLineIds.Length == 0
            ? new Dictionary<Guid, string>()
            : (await operationsDbContext.OperationLineSourceAllocations.AsNoTracking()
                .Where(value => returnLineIds.Contains(value.TargetOperationLineId))
                .Select(value => new { value.TargetOperationLineId, value.Quantity, value.LotNumber, value.ExpiryDate })
                .ToListAsync(cancellationToken))
                .GroupBy(value => value.TargetOperationLineId)
                .ToDictionary(group => group.Key, group => string.Join(", ", group.Select(value =>
                    $"{value.Quantity} × {(string.IsNullOrWhiteSpace(value.LotNumber) ? "batch" : value.LotNumber)}{(value.ExpiryDate.HasValue ? $" ({value.ExpiryDate:dd/MM/yyyy})" : string.Empty)}")));
        var lineHeaders = isReturn
            ? new[] { "SKU", "Product", "Original allocation → received batch", "Qty", "Disposition", "Normal qty/value", "Exception qty/value" }
            : isSale
                ? new[] { "SKU", "Product", "Qty", "Bonus", "Pricing mode", "Unit price", "Total" }
                : isChangeOperation
            ? new[] { "SKU", "Product", "Side", "Qty", "Bonus", "Unit price", "Total" }
            : ["SKU", "Product", "Qty", "Bonus", "Unit price", "Total"];
        var lineRows = operation.OperationLines
            .OrderBy(value => value.ProductNameSnapshot)
            .Select(line => (IReadOnlyList<string>)(isReturn
                ? [
                    line.SkuCodeSnapshot,
                    line.ProductNameSnapshot,
                    $"{returnSourceTrace.GetValueOrDefault(line.Id, "Unmatched / exception")} → {(string.IsNullOrWhiteSpace(line.LotNumber) ? "batch unspecified" : line.LotNumber)}",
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
        return await CreateDocumentExportAsync(document, exportFormat, "operation-bill.pdf", $"download://reports/operations/{id}/bill.pdf", reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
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
            return Results.NotFound();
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
            new("Receipt no.", DocumentRecordCodes.Create("PAY", log.Id)),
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
                FormatDate(sub.DateReceived),
                DescribePaymentMethod(sub.PaymentMethod),
                FormatMoney(sub.Amount),
                sub.SubLogStatus
            })
            .Concat(cashRecords.Select(record => (IReadOnlyList<string>)new[]
            {
                FormatDateTime(record.PaymentDate),
                record.PaymentType,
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
                        ["Date", "Method", "Amount", "Status"],
                        paymentRows,
                        "No payment entries were recorded.")
                ],
                Note: log.Notes is null ? null : $"Notes: {log.Notes}")
        };

        var isCashReceipt = string.Equals(log.PaymentMethod, "CashHandToHand", StringComparison.OrdinalIgnoreCase);
        var document = BuildEnterpriseDocument(
            isCashReceipt ? "Cash collection receipt" : "Payment receipt",
            isCashReceipt ? "Cash collection and accountant approval detail" : "Financial collection and review detail",
            DocumentRecordCodes.Create(isCashReceipt ? "CASH" : "PAY", log.Id),
            summary,
            sections,
            language,
            GetUserDisplayName(currentUser.UserId, userLookup),
            clock.UtcNow);
        var documentName = isCashReceipt ? "cash-receipt.pdf" : "payment-receipt.pdf";
        var documentPath = isCashReceipt ? $"download://reports/payments/{id}/cash-receipt.pdf" : $"download://reports/payments/{id}/receipt.pdf";
        return await CreateDocumentExportAsync(document, exportFormat, documentName, documentPath, reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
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
        var entryActorIds = statement.Select(value => value.PostedBy).Where(value => value != Guid.Empty && !userLookup.ContainsKey(value)).Distinct().ToArray();
        if (entryActorIds.Length > 0)
        {
            foreach (var user in await identityDbContext.Users.Where(value => entryActorIds.Contains(value.Id)).ToListAsync(cancellationToken))
            {
                userLookup[user.Id] = user;
            }
        }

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
                        ["When", "What happened", "Related record", "How", "Added", "Reduced", "Balance", "Recorded by"],
                        statement.Select(entry =>
                        {
                            var references = new List<string>(2);
                            if (entry.OperationId is { } operationId)
                            {
                                var operationNumber = operations.FirstOrDefault(operation => operation.Id == operationId)?.OperationNumber;
                                if (!string.IsNullOrWhiteSpace(operationNumber)) references.Add(operationNumber);
                            }
                            if (entry.PaymentId is { } paymentId) references.Add(DocumentRecordCodes.Create("PAY", paymentId));

                            return (IReadOnlyList<string>)new[]
                            {
                                FormatDateTime(entry.PostedAt),
                                DescribeMerchantAccountEntry(entry.EntryType),
                                references.Count > 0 ? string.Join(" · ", references) : entry.EntryType == "Collection" ? "Account collection" : "Related account activity",
                                DescribePaymentMethod(entry.PaymentMethod),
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
                        "Payment logs",
                        ["Payment log", "Operation", "Method", "Status", "Total", "Paid", "Remaining", "Initialized by"],
                        paymentLogs.Select(log => (IReadOnlyList<string>)new[]
                        {
                            DocumentRecordCodes.Create("PAY", log.Id),
                            operations.FirstOrDefault(operation => operation.Id == log.OperationId)?.OperationNumber ?? "Unavailable",
                            DescribePaymentMethod(log.PaymentMethod),
                            log.Status,
                            FormatMoney(log.TotalAmount),
                            FormatMoney(paymentBalances[log.Id].ConfirmedCollections),
                            FormatMoney(paymentBalances[log.Id].RemainingAmount),
                            GetUserDisplayName(log.InitializedBy, userLookup)
                        }).ToList(),
                        "No payment logs were recorded."),
                    new PdfTableSection(
                        "Cash records",
                        ["Date", "Operation", "Type", "Amount", "Created by", "Notes"],
                        cashRecords.Select(record => (IReadOnlyList<string>)new[]
                        {
                            FormatDateTime(record.PaymentDate),
                            operations.FirstOrDefault(operation => operation.Id == record.OperationId)?.OperationNumber ?? (record.OperationId.HasValue ? "Unavailable" : "Merchant account"),
                            DescribeCashRecordType(record.PaymentType),
                            FormatMoney(record.Amount),
                            GetUserDisplayName(record.CreatedBy, userLookup),
                            record.Notes ?? "-"
                        }).ToList(),
                        "No cash records were recorded."),
                    new PdfTableSection(
                        "Refund payouts",
                        ["Date", "Operation", "Method", "Amount", "Created by", "Notes"],
                        cashRecords.Where(record => string.Equals(record.PaymentType, "CashRefund", StringComparison.OrdinalIgnoreCase))
                            .Select(record => (IReadOnlyList<string>)new[]
                            {
                                FormatDateTime(record.PaymentDate),
                                operations.FirstOrDefault(operation => operation.Id == record.OperationId)?.OperationNumber ?? "Related operation",
                                DescribePaymentMethod(record.SubType),
                                FormatMoney(record.Amount),
                                GetUserDisplayName(record.CreatedBy, userLookup),
                                record.Notes ?? "-"
                            }).ToList(),
                        "No refund payouts were recorded."),
                    new PdfTableSection(
                        "Adjustments",
                        ["Date", "Type", "Amount", "Status", "Created by", "Notes"],
                        adjustments.Select(adjustment => (IReadOnlyList<string>)new[]
                        {
                            FormatDateTime(adjustment.CreatedAt),
                            adjustment.AdjustmentType,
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
            DocumentRecordCodes.Create("MER", merchant.Id),
            summary,
            sections,
            language,
            GetUserDisplayName(currentUser.UserId, userLookup),
            clock.UtcNow);
        var exportExtension = exportFormat == ExportFormat.Excel ? "xlsx" : "pdf";
        return await CreateDocumentExportAsync(document, exportFormat, $"merchant-statement.{exportExtension}", $"download://reports/merchants/{merchantId}/statement.{exportExtension}", reportingDbContext, currentUser, clock, documentJobs, httpRequest, cancellationToken);
    }

    private static async Task<IResult> GetStocktakeSummaryPdfAsync(
        Guid id,
        string? language,
        string? format,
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
        if (!ReportingServiceCollectionExtensions.TryParseLanguage(language, out _)) return InvalidDocumentLanguage();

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
        var summary = new List<PdfFact>
        {
            new("Session", DocumentRecordCodes.Create("STK", session.Id)),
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
                        ["SKU", "Product", "Lot", "Batch expiry", "System", "Physical", "Delta", "Note"],
                        session.StocktakeAdjustmentLines.Select(line =>
                        {
                            skus.TryGetValue(line.SkuId, out var sku);
                            return (IReadOnlyList<string>)new[]
                            {
                                sku?.SkuCode ?? "Unavailable",
                                sku?.Product.Name ?? "-",
                                line.LotNumber ?? "-",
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
            DocumentRecordCodes.Create("STK", session.Id),
            summary,
            sections,
            language,
            GetUserDisplayName(currentUser.UserId, userLookup),
            clock.UtcNow);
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

public sealed record StockReportRow(Guid LocationId, string LocationName, string LocationType, Guid SkuId, string? SkuCode, string? ProductName, int AvailableQty, int ReservedInWarehouseQty, int ReservedWithRepQty, int? TargetQty, DateTime LastUpdated, string? ColorName = null, int? PiecesPerPack = null, int LoosePieceQuantity = 0, string? ProductType = null);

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

public sealed record OperationReportRow(Guid Id, string OperationNumber, string? ExternalReference, string OperationType, string Status, Guid? MerchantId, string? ClientName, string? PaymentMethod, int Quantity, int BonusQuantity, decimal Total, DateTime CreatedAt, DateTime? ConfirmedAt);

public sealed record PaymentReportRow(Guid Id, Guid OperationId, string? OperationNumber, Guid? MerchantId, string PaymentMethod, decimal TotalAmount, decimal AmountPaid, decimal RemainingAmount, string Status, string SettlementStatus, Guid? AssignedTo, DateTime LastModifiedAt, decimal RefundDue);

public sealed record SupplyLandedCostReportRow(Guid Id, string ShipmentNumber, string SupplierName, string? InvoiceNumber, DateTime ShipmentDate, string Status, int Quantity, decimal ProductSubtotal, decimal CostSubtotal, decimal LandedTotal, Guid? InventoryReceiptOperationId, string? InventoryReceiptOperationNumber);

public sealed record MerchantBalanceReportRow(Guid MerchantId, string BusinessName, string Status, decimal TotalSales, decimal NetCollected, decimal RemainingOwed, decimal Refunds, decimal AcceptedReturnValue, decimal AdditionalCharges, decimal AmountReductions);

public sealed record CreateExportLogRequest(string ReportType, string? GeneratedUrl);

public sealed record ExportLogResponse(Guid Id, string ReportType, Guid? RequestedBy, string? RequestedByRole, string? GeneratedUrl, DateTime CreatedAt);

internal sealed record PdfFact(string Label, string Value);

internal sealed record PdfTableSection(string Title, IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows, string EmptyMessage);

internal sealed record PdfSection(
    string Title,
    IReadOnlyList<PdfFact>? Facts = null,
    IReadOnlyList<PdfTableSection>? Tables = null,
    string? Note = null);
