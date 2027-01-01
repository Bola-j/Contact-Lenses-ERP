using System.Globalization;
using Lensee.Host.Infrastructure;
using Lensee.Modules.Reporting.Application;
using Lensee.Modules.Reporting.Application.Abstractions;
using Lensee.Modules.Reporting.Application.Models;
using Lensee.Modules.Reporting.Configuration;
using Lensee.Modules.Reporting.Data;
using Lensee.Modules.Reporting.Infrastructure;
using Lensee.SharedKernel.Abstractions;
using Microsoft.Extensions.Options;

namespace Lensee.Host.Endpoints;

public static partial class ReportsEndpoints
{
    private static DocumentModel BuildAnalyticalDocument(
        string key,
        object value,
        DocumentLanguage language,
        string? generatedBy,
        DateTime generatedAtUtc,
        ReportItemGroupingLevel? groupingLevel = null) => key.ToLowerInvariant() switch
        {
            "financial-summary" => BuildFinancialSummaryDocument((FinancialSummaryResponse)value, language, generatedBy, generatedAtUtc),
            "stock" when groupingLevel.HasValue => BuildGroupedItemDocument(key, "Inventory report", ((IEnumerable<StockReportRow>)value).SelectMany(row => (row.Items ?? []).Where(item => groupingLevel is ReportItemGroupingLevel.Product or ReportItemGroupingLevel.Sku ? !item.IsBatchDetail : item.IsBatchDetail)), groupingLevel.Value, language, generatedBy, generatedAtUtc),
            "stock" => BuildStockDocument((IEnumerable<StockReportRow>)value, language, generatedBy, generatedAtUtc),
            "operations" when groupingLevel.HasValue => BuildGroupedOperationsReportDocument((IEnumerable<OperationReportRow>)value, groupingLevel.Value, language, generatedBy, generatedAtUtc),
            "operations" => BuildOperationsSummaryDocument((IEnumerable<OperationReportRow>)value, language, generatedBy, generatedAtUtc),
            "payments" => BuildTableDocument(key, "Payments report", language, generatedBy, generatedAtUtc,
                [Column("Payment", ColumnDataType.Code), Column("External reference", ColumnDataType.Code), Column("Operation", ColumnDataType.Code), Column("Merchant", ColumnDataType.Code), Column("Method"), Column("Total", ColumnDataType.Money), Column("Paid", ColumnDataType.Money), Column("Remaining", ColumnDataType.Money), Column("Refund due", ColumnDataType.Money), Column("Return settlement remaining", ColumnDataType.Money), Column("Quoted delivery fee", ColumnDataType.Money), Column("Quoted COD charge", ColumnDataType.Money), Column("Settlement"), Column("Workflow")],
                ((IEnumerable<PaymentReportRow>)value).Select(row => new TableRow([
                    new DocumentCell.Code(row.Reference), new DocumentCell.Code(row.ExternalTransactionReference ?? string.Empty), new DocumentCell.Code(row.OperationNumber ?? (row.OperationId == Guid.Empty ? Localized("Merchant account", language) : string.Empty)),
                    new DocumentCell.Code(string.Empty), Text(Localized(row.PaymentMethod, language)),
                    new DocumentCell.Money(row.TotalAmount), new DocumentCell.Money(row.AmountPaid), new DocumentCell.Money(row.RemainingAmount), new DocumentCell.Money(row.RefundDue),
                    row.ReturnSettlementRemaining is { } settlement ? new DocumentCell.Money(settlement) : Text(""),
                    row.QuotedDeliveryFee is { } delivery ? new DocumentCell.Money(delivery) : Text(""),
                    row.QuotedCodCharge is { } cod ? new DocumentCell.Money(cod) : Text(""),
                    Text(Localized(row.SettlementStatus switch
                    {
                        "FailedDelivery" => "Failed delivery",
                        "RefundSettled" => "Refund settlement recorded",
                        _ => row.SettlementStatus
                    }, language)), Text(Localized(row.Status, language))])).ToList()),
            "supply" when groupingLevel.HasValue => BuildSupplyGroupedReportDocument((IEnumerable<SupplyLandedCostReportRow>)value, groupingLevel.Value, language, generatedBy, generatedAtUtc),
            "supply" => BuildTableDocument(key, "Supply landed cost report", language, generatedBy, generatedAtUtc,
                [Column("Shipment", ColumnDataType.Code), Column("Supplier"), Column("Invoice", ColumnDataType.Code), Column("Status"), Column("Quantity", ColumnDataType.Integer), Column("Supplier product subtotal", ColumnDataType.Money), Column("Import cost total", ColumnDataType.Money), Column("Landed cost total", ColumnDataType.Money), Column("Receipt operation", ColumnDataType.Code), Column("Created", ColumnDataType.DateTime)],
                ((IEnumerable<SupplyLandedCostReportRow>)value).Select(row => new TableRow([
                    new DocumentCell.Code(row.ShipmentNumber), Text(row.SupplierName), new DocumentCell.Code(row.InvoiceNumber ?? string.Empty), Text(Localized(row.Status, language)), new DocumentCell.Integer(row.Quantity),
                    SupplyCostCell(row, detail => detail.ProductSubtotal, row.ProductSubtotal, language),
                    row.HasImportCosts ? new DocumentCell.Money(row.CostSubtotal) : Text(Localized("Cost unavailable", language)),
                    SupplyCostCell(row, detail => detail.CostTotal, row.LandedTotal, language),
                    new DocumentCell.Code(row.InventoryReceiptOperationNumber ?? string.Empty), new DocumentCell.DateTimeValue(row.ShipmentDate)])).ToList()),
            "merchant-balances" => BuildTableDocument(key, "Merchant balances report", language, generatedBy, generatedAtUtc,
                [Column("Merchant"), Column("Status"), Column("Total sales", ColumnDataType.Money), Column("Net collected", ColumnDataType.Money), Column("Remaining owed", ColumnDataType.Money), Column("Refunds", ColumnDataType.Money), Column("Accepted return value", ColumnDataType.Money), Column("Additional charges", ColumnDataType.Money), Column("Amount reductions", ColumnDataType.Money)],
                ((IEnumerable<MerchantBalanceReportRow>)value).Select(row => new TableRow([
                    Text(row.BusinessName), Text(Localized(row.Status, language)), new DocumentCell.Money(row.TotalSales), new DocumentCell.Money(row.NetCollected), new DocumentCell.Money(row.RemainingOwed),
                    new DocumentCell.Money(row.Refunds), new DocumentCell.Money(row.AcceptedReturnValue), new DocumentCell.Money(row.AdditionalCharges), new DocumentCell.Money(row.AmountReductions)])).ToList()),
            "merchant-expiry-recalls" => BuildMerchantExpiryRecallDocument((IEnumerable<MerchantExpiryRecallReportRow>)value, language, generatedBy, generatedAtUtc, groupingLevel),
            _ => throw new NotSupportedException($"Unknown report '{key}'.")
        };

    private static DocumentModel BuildGroupedItemDocument(
        string key,
        string title,
        IEnumerable<ReportItemDetail> details,
        ReportItemGroupingLevel groupingLevel,
        DocumentLanguage language,
        string? generatedBy,
        DateTime generatedAtUtc)
    {
        var detailRows = details.ToArray();
        var table = BuildItemHierarchyTable(detailRows, groupingLevel, language, stockPackDetails: key == "stock");
        var rows = table.Rows;
        var piecesIndex = table.Columns.ToList().FindIndex(column => column.Header == Localized("Total pieces", language));
        var costIndex = table.Columns.ToList().FindIndex(column => column.Header == Localized("Acquisition cost total", language));
        var salesIndex = table.Columns.ToList().FindIndex(column => column.Header == Localized("Sale value total", language));
        var quantityTotal = rows.Sum(row => piecesIndex >= 0 && row.Cells[piecesIndex] is DocumentCell.Integer pieces ? pieces.Value : 0);
        var quantityComplete = rows.Count > 0 && piecesIndex >= 0 && rows.All(row => row.Cells[piecesIndex] is DocumentCell.Integer);
        var costTotals = rows.Where(row => costIndex >= 0 && row.Cells[costIndex] is DocumentCell.Money).Sum(row => ((DocumentCell.Money)row.Cells[costIndex]).Value);
        var costComplete = rows.Count > 0 && costIndex >= 0 && rows.All(row => row.Cells[costIndex] is DocumentCell.Money);
        var totals = new List<SummaryMetric>
        {
            new(Localized("Total pieces", language), quantityComplete ? quantityTotal.ToString("#,##0", CultureInfo.InvariantCulture) : Localized("Unknown", language)),
            new(Localized("Acquisition cost total", language), costComplete ? FormatMoney(costTotals) : Localized("Cost unavailable", language))
        };
        var salesValues = rows.Where(row => salesIndex >= 0 && row.Cells[salesIndex] is DocumentCell.Money).ToArray();
        if (salesValues.Length > 0)
        {
            totals.Add(new SummaryMetric(Localized("Sale value total", language),
                FormatMoney(salesValues.Sum(row => ((DocumentCell.Money)row.Cells[salesIndex]).Value))));
        }
        var metadata = new DocumentMetadata(key, Localized(title, language), DocumentTemplateKind.Analytical, language, null, generatedAtUtc, generatedBy, table.Columns.Count > 7, rows.Count);
        var notes = new List<string>();
        if (key == "stock" && groupingLevel is ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch)
            notes.Add(Localized("Batch-level stock shows recorded batch quantities, including quarantined quantities. Available and reserved counts are not allocated exactly to each batch.", language));
        if (key == "stock" && detailRows.Any(item => item.HasBatchBalanceMismatch))
            notes.Add(Localized("Some recorded non-quarantined batch totals exceed the stock balance. Review those SKU and location records before relying on batch totals.", language));
        return new DocumentModel(metadata, new DocumentHeader(Localized(title, language)),
            [new InfoSection(Localized("Report metadata", language),
            [
                new InfoField(Localized("Generated at", language), generatedAtUtc.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture)),
                new InfoField(Localized("Generated by", language), generatedBy ?? "-")
            ])], totals, [table], null, notes, null, new DocumentFooter());
    }

    private static DocumentModel BuildSupplyGroupedReportDocument(
        IEnumerable<SupplyLandedCostReportRow> source,
        ReportItemGroupingLevel level,
        DocumentLanguage language,
        string? generatedBy,
        DateTime generatedAtUtc)
    {
        var shipments = source.ToArray();
        var itemTable = BuildSupplyItemHierarchyTable([], level, language);
        var shipmentColumns = new[]
        {
            Column("Shipment", ColumnDataType.Code), Column("Supplier"), Column("Invoice", ColumnDataType.Code), Column("Status"),
            Column("Receipt operation", ColumnDataType.Code), Column("Shipment date", ColumnDataType.DateTime)
        };
        var columns = shipmentColumns.Concat(itemTable.Columns).ToArray();
        var rows = new List<TableRow>();
        foreach (var shipment in shipments)
        {
            var grouped = BuildSupplyItemHierarchyTable(shipment.Items, level, language);
            foreach (var item in grouped.Rows)
            {
                rows.Add(new TableRow(new DocumentCell[]
                {
                    new DocumentCell.Code(shipment.ShipmentNumber), Text(shipment.SupplierName),
                    new DocumentCell.Code(shipment.InvoiceNumber ?? string.Empty), Text(shipment.Status),
                    new DocumentCell.Code(shipment.InventoryReceiptOperationNumber ?? string.Empty), new DocumentCell.DateTimeValue(shipment.ShipmentDate)
                }.Concat(item.Cells).ToArray()));
            }
        }
        var table = new TableSection(Localized("Grouped shipment items", language), columns, rows,
            Localized("No data found for the selected criteria.", language));
        var hasCompleteProductSubtotal = shipments.Length > 0 && shipments.All(row => row.Items.Count > 0 && row.Items.All(item => item.ProductSubtotal.HasValue));
        var hasCompleteImportCost = shipments.Length > 0 && shipments.All(row => row.Items.Count > 0 && row.Items.All(item => item.ImportCostTotal.HasValue));
        var totals = new List<SummaryMetric>
        {
            new(Localized("Shipments", language), shipments.Length.ToString("#,##0", CultureInfo.InvariantCulture)),
            new(Localized("Supplier product subtotal", language), hasCompleteProductSubtotal
                ? FormatMoney(shipments.Sum(row => row.ProductSubtotal)) : Localized("Cost unavailable", language)),
            new(Localized("Import cost total", language), shipments.Length > 0 && shipments.All(row => row.HasImportCosts)
                ? FormatMoney(shipments.Sum(row => row.CostSubtotal)) : Localized("Cost unavailable", language)),
            new(Localized("Landed cost total", language), hasCompleteProductSubtotal && hasCompleteImportCost
                ? FormatMoney(shipments.Sum(row => row.LandedTotal)) : Localized("Cost unavailable", language))
        };
        var metadata = new DocumentMetadata("supply", Localized("Supply landed cost report", language), DocumentTemplateKind.Analytical,
            language, null, generatedAtUtc, generatedBy, true, rows.Count);
        return new DocumentModel(metadata, new DocumentHeader(Localized("Supply landed cost report", language)),
            [new InfoSection(Localized("Report metadata", language),
            [
                new InfoField(Localized("Generated at", language), generatedAtUtc.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture)),
                new InfoField(Localized("Generated by", language), generatedBy ?? "-")
            ])], totals, [table], null, [], null, new DocumentFooter());
    }

    private static DocumentModel BuildMerchantExpiryRecallDocument(IEnumerable<MerchantExpiryRecallReportRow> source, DocumentLanguage language, string? generatedBy, DateTime generatedAtUtc, ReportItemGroupingLevel? groupingLevel)
    {
        var reports = source.ToArray();
        if (groupingLevel.HasValue)
        {
            return BuildGroupedMerchantExpiryRecallDocument(reports, groupingLevel.Value, language, generatedBy, generatedAtUtc);
        }

        var rows = new List<TableRow>();
        foreach (var report in reports)
        {
            var expiry = report.ExpiryDate.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            rows.Add(new TableRow([Text(report.MerchantName), Text(report.ProductName), Text("All SKUs"), Text(expiry),
                Text(report.Status),
                new DocumentCell.Integer(report.SoldPhysicalPieces), new DocumentCell.Integer(report.ReturnedPhysicalPieces),
                new DocumentCell.Integer(report.RemainingPhysicalPieces), Text(report.HasLegacyUnitUnknown ? "Unknown legacy units" : "Known"),
                Text(report.ResolutionNote), Text(report.NoStockApprovalNote)]));
            foreach (var sku in report.Skus)
            {
                rows.Add(new TableRow([Text(report.MerchantName), Text(report.ProductName), new DocumentCell.Code(sku.SkuCode), Text(expiry),
                    Text(report.Status),
                    new DocumentCell.Integer(sku.SoldPhysicalPieces), new DocumentCell.Integer(sku.ReturnedPhysicalPieces),
                    new DocumentCell.Integer(sku.RemainingPhysicalPieces), Text(sku.HasLegacyUnitUnknown ? "Unknown legacy units" : "Known"),
                    Text(report.ResolutionNote), Text(report.NoStockApprovalNote)]));
                foreach (var transaction in sku.Sources)
                {
                    rows.Add(new TableRow([Text(report.MerchantName), Text(report.ProductName),
                        new DocumentCell.Code($"{transaction.OperationNumber} · {transaction.OperationType}"), Text(expiry),
                        Text(report.Status),
                        new DocumentCell.Integer(transaction.OperationType is "Return" or "Change" ? 0 : transaction.PhysicalPieces),
                        new DocumentCell.Integer(transaction.OperationType is "Return" or "Change" ? transaction.PhysicalPieces : 0),
                        new DocumentCell.Integer(0), Text(sku.HasLegacyUnitUnknown ? "Unknown legacy units" : "Known"),
                        Text(report.ResolutionNote), Text(report.NoStockApprovalNote)]));
                }
            }
        }

        return BuildTableDocument("merchant-expiry-recalls", "Merchant expiry recalls report", language, generatedBy, generatedAtUtc,
            [Column("Merchant"), Column("Product"), Column("SKU / transaction", ColumnDataType.Code), Column("Expiry"), Column("Recall status"),
                Column("Sold pieces", ColumnDataType.Integer), Column("Returned pieces", ColumnDataType.Integer),
                Column("Remaining pieces", ColumnDataType.Integer), Column("Unit history"), Column("Resolution note"), Column("No-stock note")], rows) with
        { Totals = null };
    }

    private static DocumentModel BuildGroupedMerchantExpiryRecallDocument(
        IReadOnlyList<MerchantExpiryRecallReportRow> reports,
        ReportItemGroupingLevel level,
        DocumentLanguage language,
        string? generatedBy,
        DateTime generatedAtUtc)
    {
        var details = new List<MerchantRecallItemDetail>();
        foreach (var report in reports)
        {
            foreach (var sku in report.Skus)
            {
                var sources = sku.Sources;
                var soldSources = sources.Where(item => item.OperationType is not ("Return" or "Change")).ToArray();
                var returnedSources = sources.Where(item => item.OperationType is "Return" or "Change").ToArray();
                var representedSold = 0;
                var representedReturned = 0;
                foreach (var transaction in sources)
                {
                    var isReturn = transaction.OperationType is "Return" or "Change";
                    var allocations = transaction.Allocations.Count > 0
                        ? transaction.Allocations
                        : [new MerchantHistoryAllocation(transaction.SourceOperationId, null, transaction.LotNumber, report.ExpiryDate, transaction.PhysicalPieces)];
                    foreach (var allocation in allocations)
                    {
                        if (isReturn) representedReturned += allocation.PhysicalPieces;
                        else representedSold += allocation.PhysicalPieces;
                        details.Add(new MerchantRecallItemDetail(report.MerchantId, report.MerchantName, report.ProductId, report.ProductName,
                            sku.SkuId, sku.SkuCode, allocation.LotNumber, allocation.ExpiryDate ?? report.ExpiryDate,
                            isReturn ? 0 : allocation.PhysicalPieces, isReturn ? allocation.PhysicalPieces : 0,
                            transaction.HasLegacyUnitUnknown, transaction.OperationNumber,
                            allocation.SourceOperationNumber, report.Status, report.ResolutionNote, report.NoStockApprovalNote));
                    }
                }
                if (sku.SoldPhysicalPieces > representedSold)
                {
                    details.Add(new MerchantRecallItemDetail(report.MerchantId, report.MerchantName, report.ProductId, report.ProductName,
                        sku.SkuId, sku.SkuCode, null, report.ExpiryDate, sku.SoldPhysicalPieces - representedSold, 0,
                        sku.HasLegacyUnitUnknown, null, null, report.Status, report.ResolutionNote, report.NoStockApprovalNote));
                }
                if (sku.ReturnedPhysicalPieces > representedReturned)
                {
                    details.Add(new MerchantRecallItemDetail(report.MerchantId, report.MerchantName, report.ProductId, report.ProductName,
                        sku.SkuId, sku.SkuCode, null, report.ExpiryDate, 0, sku.ReturnedPhysicalPieces - representedReturned,
                        sku.HasLegacyUnitUnknown, null, null, report.Status, report.ResolutionNote, report.NoStockApprovalNote));
                }
            }
        }

        var includeSku = level is ReportItemGroupingLevel.Sku or ReportItemGroupingLevel.SkuBatch;
        var includeBatch = level is ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch;
        var grouped = details.GroupBy(item => new
        {
            item.MerchantId,
            item.ProductId,
            SkuId = includeSku ? item.SkuId : (Guid?)null,
            Lot = includeBatch ? item.LotNumber : null,
            Expiry = includeBatch ? item.ExpiryDate : (DateOnly?)null
        }).Select(group =>
        {
            var first = group.First();
            return new
            {
                first.MerchantName,
                first.ProductName,
                SkuCode = includeSku ? first.SkuCode : "All SKUs",
                Lot = includeBatch ? group.Key.Lot : null,
                Expiry = group.Key.Expiry,
                Status = string.Join(", ", group.Select(item => item.Status).Distinct(StringComparer.OrdinalIgnoreCase)),
                SourceOperations = string.Join(", ", group.SelectMany(item => new[] { item.OperationNumber, item.SourceOperationNumber })
                    .Where(number => !string.IsNullOrWhiteSpace(number)).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase)),
                Sold = group.Sum(item => item.SoldPieces),
                Returned = group.Sum(item => item.ReturnedPieces),
                Unknown = group.Any(item => item.HasLegacyUnitUnknown) || includeBatch && group.Key.Lot is null,
                Resolution = string.Join("\n", group.Select(item => item.ResolutionNote).Where(note => !string.IsNullOrWhiteSpace(note)).Distinct(StringComparer.Ordinal)),
                NoStock = string.Join("\n", group.Select(item => item.NoStockApprovalNote).Where(note => !string.IsNullOrWhiteSpace(note)).Distinct(StringComparer.Ordinal))
            };
        }).OrderBy(row => row.MerchantName, StringComparer.OrdinalIgnoreCase)
          .ThenBy(row => row.ProductName, StringComparer.OrdinalIgnoreCase)
          .ThenBy(row => row.SkuCode, StringComparer.OrdinalIgnoreCase)
          .ThenBy(row => row.Expiry)
          .ThenBy(row => row.Lot, StringComparer.OrdinalIgnoreCase)
          .ToArray();
        var allColumns = new[]
        {
            Column("Merchant"), Column("Product"), Column("SKU", ColumnDataType.Code), Column("Source operations", ColumnDataType.Code), Column("Expiry"),
            Column("Recall status"), Column("Sold pieces", ColumnDataType.Integer), Column("Returned pieces", ColumnDataType.Integer),
            Column("Remaining pieces", ColumnDataType.Integer), Column("Unit history"), Column("Resolution note"), Column("No-stock note")
        };
        var allHeaders = allColumns.Select(column => column.Header).ToArray();
        var visibleHeaders = level switch
        {
            ReportItemGroupingLevel.Product => new[] { "Merchant", "Product", "Source operations", "Recall status", "Sold pieces", "Returned pieces", "Remaining pieces", "Unit history", "Resolution note", "No-stock note" },
            ReportItemGroupingLevel.ProductBatch => new[] { "Merchant", "Product", "Source operations", "Expiry", "Recall status", "Sold pieces", "Returned pieces", "Remaining pieces", "Unit history", "Resolution note", "No-stock note" },
            ReportItemGroupingLevel.Sku => new[] { "Merchant", "Product", "SKU", "Source operations", "Recall status", "Sold pieces", "Returned pieces", "Remaining pieces", "Unit history", "Resolution note", "No-stock note" },
            _ => allHeaders
        };
        var columns = allColumns.Where(column => visibleHeaders.Contains(column.Header, StringComparer.Ordinal))
            .Select(column => column with { Header = Localized(column.Header, language) }).ToArray();
        var rows = grouped.Select(row => new DocumentCell[]
        {
            Text(row.MerchantName), Text(row.ProductName), Text(row.SkuCode), Text(row.SourceOperations),
            Text(row.Expiry?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty),
            Text(row.Status), new DocumentCell.Integer(row.Sold), new DocumentCell.Integer(row.Returned),
            new DocumentCell.Integer(Math.Max(row.Sold - row.Returned, 0)),
            Text(Localized(row.Unknown ? "Unknown legacy units" : "Known", language)), Text(row.Resolution), Text(row.NoStock)
        }.Where((_, index) => visibleHeaders.Contains(allHeaders[index], StringComparer.Ordinal)).ToArray()).Select(cells => new TableRow(cells)).ToList();
        return BuildTableDocument("merchant-expiry-recalls", "Merchant expiry recalls report", language, generatedBy, generatedAtUtc, columns, rows);
    }

    private sealed record MerchantRecallItemDetail(Guid MerchantId, string MerchantName, Guid ProductId, string ProductName,
        Guid SkuId, string SkuCode, string? LotNumber, DateOnly ExpiryDate, int SoldPieces, int ReturnedPieces,
        bool HasLegacyUnitUnknown, string? OperationNumber, string? SourceOperationNumber, string Status, string? ResolutionNote, string? NoStockApprovalNote);

    private static DocumentModel BuildStockDocument(IEnumerable<StockReportRow> source, DocumentLanguage language, string? generatedBy, DateTime generatedAtUtc)
    {
        var rows = source.ToList();
        var detail = BuildTableDocument("stock", "Inventory report", language, generatedBy, generatedAtUtc,
            [Column("Location"), Column("Type"), Column("SKU", ColumnDataType.Code), Column("Product"), Column("Available", ColumnDataType.Integer), Column("Reserved warehouse", ColumnDataType.Integer), Column("Reserved rep", ColumnDataType.Integer), Column("Target", ColumnDataType.Integer), Column("Updated", ColumnDataType.DateTime)],
            rows.Select(row => new TableRow([
                Text(row.LocationName), Text(row.LocationType), new DocumentCell.Code(row.SkuCode ?? Localized("Unavailable", language)), Text(row.ProductName),
                new DocumentCell.Integer(row.AvailableQty), new DocumentCell.Integer(row.ReservedInWarehouseQty), new DocumentCell.Integer(row.ReservedWithRepQty),
                row.TargetQty.HasValue ? new DocumentCell.Integer(row.TargetQty.Value) : Text(string.Empty), new DocumentCell.DateTimeValue(row.LastUpdated)])).ToList());

        var colorSummary = rows
            .Where(row => string.Equals(row.ProductType, "Lens", StringComparison.OrdinalIgnoreCase))
            .GroupBy(row => string.IsNullOrWhiteSpace(row.ColorName) ? Localized("Unspecified", language) : row.ColorName!.Trim(), StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key)
            .Select(group => new TableRow([
                Text(group.Key),
                new DocumentCell.Integer(group.Sum(row => row.AvailableQty)),
                new DocumentCell.Integer(group.Sum(row => row.LoosePieceQuantity)),
                new DocumentCell.Integer(group.Sum(row => row.AvailableQty * (row.PiecesPerPack ?? 0) + row.LoosePieceQuantity))
            ])).ToList();

        return detail with
        {
            Tables = [
                detail.Tables[0],
                new TableSection(Localized("Lens stock totals by color", language),
                    [Column("Color"), Column("Boxes", ColumnDataType.Integer), Column("Loose pieces", ColumnDataType.Integer), Column("Total pieces", ColumnDataType.Integer)],
                    colorSummary,
                    Localized("No color totals found for the selected criteria.", language))]
        };
    }

    private static DocumentModel BuildFinancialSummaryDocument(FinancialSummaryResponse summary, DocumentLanguage language, string? generatedBy, DateTime generatedAtUtc) => new(
        new Lensee.Modules.Reporting.Application.Models.DocumentMetadata("financial-summary", Localized("Financial summary", language), DocumentTemplateKind.Analytical, language, null, generatedAtUtc, generatedBy),
        new DocumentHeader(Localized("Financial summary", language)),
        [new InfoSection(Localized("Report metadata", language),
        [
            new InfoField(Localized("Generated at", language), generatedAtUtc.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture)),
            new InfoField(Localized("Generated by", language), generatedBy ?? "-")
        ])],
        [
            new SummaryMetric(Localized("Total sales", language), FormatMoney(summary.TotalSales)),
            new SummaryMetric(Localized("Actual collected", language), FormatMoney(summary.ActualCollected)),
            new SummaryMetric(Localized("Remaining receivable", language), FormatMoney(summary.RemainingReceivable), summary.RemainingReceivable < 0 ? "critical" : null)
        ],
        [], null, [], null, new DocumentFooter());

    private static DocumentModel BuildTableDocument(
        string key,
        string title,
        DocumentLanguage language,
        string? generatedBy,
        DateTime generatedAtUtc,
        IReadOnlyList<TableColumn> columns,
        IReadOnlyList<TableRow> rows)
    {
        var localizedColumns = columns.Select(column => column with { Header = Localized(column.Header, language) }).ToList();
        var totals = columns.Select((column, index) => new { column, index })
            .Where(item => item.column.DataType is ColumnDataType.Integer or ColumnDataType.Decimal or ColumnDataType.Money)
            .Select(item => new SummaryMetric(
                $"{Localized("Grand total", language)} — {Localized(item.column.Header, language)}",
                rows.Sum(row => row.Cells.Count <= item.index ? 0m : row.Cells[item.index] switch
                {
                    DocumentCell.Integer value => value.Value,
                    DocumentCell.Number value => value.Value,
                    DocumentCell.Decimal value => value.Value,
                    DocumentCell.Money value => value.Value,
                    _ => 0m
                }).ToString(item.column.DataType == ColumnDataType.Integer ? "0" : "#,##0.0000", CultureInfo.InvariantCulture)))
            .ToList();
        return new DocumentModel(
            new Lensee.Modules.Reporting.Application.Models.DocumentMetadata(key, Localized(title, language), DocumentTemplateKind.Analytical, language, null, generatedAtUtc, generatedBy, columns.Count > 7, rows.Count),
            new DocumentHeader(Localized(title, language)),
            [new InfoSection(Localized("Report metadata", language),
            [
                new InfoField(Localized("Generated at", language), generatedAtUtc.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture)),
                new InfoField(Localized("Generated by", language), generatedBy ?? "-")
            ])], [],
            [new TableSection(null, localizedColumns, rows, Localized("No data found for the selected criteria.", language))],
            totals.Count == 0 ? null : new TotalsSection(totals), [], null, new DocumentFooter());
    }

    private static TableColumn Column(string header, ColumnDataType dataType = ColumnDataType.Text) => new(
        header.Replace(" ", string.Empty, StringComparison.Ordinal), header, dataType,
        dataType is ColumnDataType.Integer or ColumnDataType.Decimal or ColumnDataType.Money or ColumnDataType.Percentage ? DocumentTextAlignment.End : DocumentTextAlignment.Start,
        NumberFormat: dataType is ColumnDataType.Money or ColumnDataType.Decimal ? "#,##0.0000" : null,
        Direction: dataType == ColumnDataType.Code ? DocumentTextDirection.LeftToRight : DocumentTextDirection.Auto);

    private static DocumentCell Text(string? value, DocumentTextDirection direction = DocumentTextDirection.Auto) => DocumentCell.FromText(value, direction);

    private static DocumentCell SupplyCostCell(SupplyLandedCostReportRow row, Func<ReportItemDetail, decimal?> selector, decimal total, DocumentLanguage language) =>
        row.Items.Count > 0 && row.Items.All(item => selector(item).HasValue)
            ? new DocumentCell.Money(total)
            : Text(Localized("Cost unavailable", language));

    private static TableSection BuildItemHierarchyTable(
        IEnumerable<ReportItemDetail> source,
        ReportItemGroupingLevel level,
        DocumentLanguage language,
        string? title = null,
        bool stockPackDetails = false)
    {
        var sourceItems = source.ToArray();
        var groups = ReportItemHierarchy.Group(sourceItems, level, groupByLocation: stockPackDetails);
        var hasQuarantineMeasure = sourceItems.Any(item => item.QuarantinedPieces.HasValue);
        var hasReservationMeasures = sourceItems.Any(item => item.ReservedPieces.HasValue || item.AvailablePieces.HasValue);
        var boxesHeader = stockPackDetails ? "Recorded packs" : "Boxes";
        var allColumns = new List<TableColumn>
        {
            Column("Product"),
            Column("SKU", ColumnDataType.Code),
            Column("Variant"),
            Column("Expiry"),
            Column("Location"),
            Column("Quarantine status"),
            Column(boxesHeader, ColumnDataType.Integer),
            Column("Bonus quantity", ColumnDataType.Integer),
            Column("Loose pieces", ColumnDataType.Integer),
            Column("Total pieces", ColumnDataType.Integer),
            Column("Reserved pieces", ColumnDataType.Integer),
            Column("Quarantined pieces", ColumnDataType.Integer),
            Column("Available pieces", ColumnDataType.Integer),
            Column("Acquisition cost total", ColumnDataType.Money),
            Column("Average cost per piece", ColumnDataType.Money),
            Column("Actual cost per listed unit", ColumnDataType.Money),
            Column("Sale value total", ColumnDataType.Money),
            Column("Cost unit"),
            Column("Source / cost layer", ColumnDataType.Code)
        };
        var allHeaders = allColumns.Select(column => column.Header).ToArray();
        var visibleHeaders = level switch
        {
            ReportItemGroupingLevel.Product => new[] { "Product", boxesHeader, "Bonus quantity", "Loose pieces", "Total pieces", "Reserved pieces", "Quarantined pieces", "Available pieces", "Acquisition cost total", "Average cost per piece", "Sale value total" },
            ReportItemGroupingLevel.ProductBatch => new[] { "Product", "Expiry", "Quarantine status", boxesHeader, "Bonus quantity", "Loose pieces", "Total pieces", "Reserved pieces", "Available pieces", "Acquisition cost total", "Average cost per piece", "Sale value total" },
            ReportItemGroupingLevel.Sku => new[] { "Product", "SKU", "Variant", boxesHeader, "Bonus quantity", "Loose pieces", "Total pieces", "Reserved pieces", "Quarantined pieces", "Available pieces", "Acquisition cost total", "Actual cost per listed unit", "Sale value total", "Cost unit", "Source / cost layer" },
            ReportItemGroupingLevel.SkuBatch => new[] { "Location", "Product", "SKU", "Variant", "Expiry", "Quarantine status", boxesHeader, "Bonus quantity", "Loose pieces", "Total pieces", "Reserved pieces", "Quarantined pieces", "Available pieces", "Acquisition cost total", "Actual cost per listed unit", "Sale value total", "Cost unit", "Source / cost layer" },
            _ => allHeaders
        };
        if (stockPackDetails)
            visibleHeaders = new[] { "Location" }.Concat(visibleHeaders.Where(header => header != "Location")).ToArray();
        if (!hasQuarantineMeasure) visibleHeaders = visibleHeaders.Where(header => header != "Quarantined pieces").ToArray();
        if (!hasReservationMeasures) visibleHeaders = visibleHeaders.Where(header => header is not ("Reserved pieces" or "Available pieces")).ToArray();
        var columnIndexes = visibleHeaders.Select(header => Array.IndexOf(allHeaders, header)).Where(index => index >= 0).ToArray();
        var columns = columnIndexes.Select(index => allColumns[index])
            .Select(column => column with { Header = Localized(column.Header, language) }).ToArray();
        var rows = groups.Select(group => new DocumentCell[]
        {
            Text(group.ProductName),
            group.SkuCode is null ? Text(string.Empty) : new DocumentCell.Code(group.SkuCode),
            Text(group.Variant),
            level is ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch && !group.ExpiryDate.HasValue
                ? Text(Localized("Unknown", language)) : Text(group.ExpiryDate?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty),
            Text(group.LocationName),
            Text(Localized(group.IsQuarantined ? "Quarantined" : "Not quarantined", language)),
            new DocumentCell.Integer(group.Boxes),
            new DocumentCell.Integer(group.BonusQuantity),
            new DocumentCell.Integer(group.LoosePieces),
            group.PhysicalPiecesComplete ? new DocumentCell.Integer(group.PhysicalPieces) : Text(Localized("Unknown", language)),
            group.ReservedPieces.HasValue ? new DocumentCell.Integer(group.ReservedPieces.Value) : Text(Localized("Unavailable", language)),
            group.QuarantinedPieces.HasValue ? new DocumentCell.Integer(group.QuarantinedPieces.Value) : Text(Localized("Unavailable", language)),
            group.AvailablePieces.HasValue ? new DocumentCell.Integer(group.AvailablePieces.Value) : Text(Localized("Unavailable", language)),
            group.CostTotal.HasValue ? new DocumentCell.Money(group.CostTotal.Value) : Text(Localized("Cost unavailable", language)),
            group.AverageUnitCost.HasValue ? new DocumentCell.Money(group.AverageUnitCost.Value) : Text(string.Empty),
            group.ActualUnitCost.HasValue ? new DocumentCell.Money(group.ActualUnitCost.Value) : Text(string.Empty),
            group.SaleValueTotal.HasValue ? new DocumentCell.Money(group.SaleValueTotal.Value) : Text(string.Empty),
            Text(group.CostUnit),
            group.CostLayerId is null ? Text(string.Empty) : new DocumentCell.Code(group.CostLayerId)
        }).Select(cells => new TableRow(columnIndexes.Select(index => cells[index]).ToArray())).ToList();

        return new TableSection(title is null ? null : Localized(title, language), columns, rows,
            Localized("No data found for the selected criteria.", language));
    }

    private static TableSection BuildSupplyItemHierarchyTable(
        IEnumerable<ReportItemDetail> source,
        ReportItemGroupingLevel level,
        DocumentLanguage language)
    {
        var groups = ReportItemHierarchy.Group(source, level);
        var allColumns = new[]
        {
            Column("Product"), Column("SKU", ColumnDataType.Code), Column("Variant"), Column("Expiry"),
            Column("Quantity", ColumnDataType.Integer), Column("Physical pieces", ColumnDataType.Integer),
            Column("Supplier product subtotal", ColumnDataType.Money), Column("Allocated import cost", ColumnDataType.Money),
            Column("Landed cost total", ColumnDataType.Money), Column("Average cost per piece", ColumnDataType.Money),
            Column("Actual landed cost per listed unit", ColumnDataType.Money), Column("Cost unit"), Column("Source / cost layer", ColumnDataType.Code)
        };
        var allHeaders = allColumns.Select(column => column.Header).ToArray();
        var visibleHeaders = level switch
        {
            ReportItemGroupingLevel.Product => new[] { "Product", "Quantity", "Physical pieces", "Supplier product subtotal", "Allocated import cost", "Landed cost total", "Average cost per piece" },
            ReportItemGroupingLevel.ProductBatch => new[] { "Product", "Expiry", "Quantity", "Physical pieces", "Supplier product subtotal", "Allocated import cost", "Landed cost total", "Average cost per piece" },
            ReportItemGroupingLevel.Sku => new[] { "Product", "SKU", "Variant", "Quantity", "Physical pieces", "Supplier product subtotal", "Allocated import cost", "Landed cost total", "Actual landed cost per listed unit", "Cost unit", "Source / cost layer" },
            ReportItemGroupingLevel.SkuBatch => new[] { "Product", "SKU", "Variant", "Expiry", "Quantity", "Physical pieces", "Supplier product subtotal", "Allocated import cost", "Landed cost total", "Actual landed cost per listed unit", "Cost unit", "Source / cost layer" },
            _ => allHeaders
        };
        var columns = allColumns.Where(column => visibleHeaders.Contains(column.Header, StringComparer.Ordinal))
            .Select(column => column with { Header = Localized(column.Header, language) }).ToArray();
        var rows = groups.Select(group => new DocumentCell[]
        {
            Text(group.ProductName), group.SkuCode is null ? Text(string.Empty) : new DocumentCell.Code(group.SkuCode), Text(group.Variant),
            level is ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch && !group.ExpiryDate.HasValue
                ? Text(Localized("Unknown", language)) : Text(group.ExpiryDate?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty),
            new DocumentCell.Integer(group.Boxes),
            group.PhysicalPiecesComplete ? new DocumentCell.Integer(group.PhysicalPieces) : Text(Localized("Unknown", language)),
            group.ProductSubtotal.HasValue ? new DocumentCell.Money(group.ProductSubtotal.Value) : Text(Localized("Cost unavailable", language)),
            group.ImportCostTotal.HasValue ? new DocumentCell.Money(group.ImportCostTotal.Value) : Text(Localized("Cost unavailable", language)),
            group.CostTotal.HasValue ? new DocumentCell.Money(group.CostTotal.Value) : Text(Localized("Cost unavailable", language)),
            group.AverageUnitCost.HasValue ? new DocumentCell.Money(group.AverageUnitCost.Value) : Text(string.Empty),
            group.ActualUnitCost.HasValue ? new DocumentCell.Money(group.ActualUnitCost.Value) : Text(string.Empty),
            Text(group.CostUnit), group.CostLayerId is null ? Text(string.Empty) : new DocumentCell.Code(group.CostLayerId)
        }.Where((_, index) => visibleHeaders.Contains(allHeaders[index], StringComparer.Ordinal)).ToArray()).Select(cells => new TableRow(cells)).ToList();
        return new TableSection(Localized("Grouped item landed costs", language), columns, rows,
            Localized("No data found for the selected criteria.", language));
    }

    private static TableSection BuildStocktakeItemHierarchyTable(
        IEnumerable<ReportItemDetail> source,
        ReportItemGroupingLevel level,
        DocumentLanguage language)
    {
        var groups = ReportItemHierarchy.Group(source, level);
        var allColumns = new[]
        {
            Column("Product"), Column("SKU", ColumnDataType.Code), Column("Variant"), Column("Expiry"),
            Column("Expected pieces", ColumnDataType.Integer), Column("Counted pieces", ColumnDataType.Integer), Column("Variance pieces", ColumnDataType.Integer),
            Column("Counted boxes", ColumnDataType.Integer), Column("Counted loose pieces", ColumnDataType.Integer)
        };
        var allHeaders = allColumns.Select(column => column.Header).ToArray();
        var visibleHeaders = level switch
        {
            ReportItemGroupingLevel.Product => new[] { "Product", "Expected pieces", "Counted pieces", "Variance pieces", "Counted boxes", "Counted loose pieces" },
            ReportItemGroupingLevel.ProductBatch => new[] { "Product", "Expiry", "Expected pieces", "Counted pieces", "Variance pieces", "Counted boxes", "Counted loose pieces" },
            ReportItemGroupingLevel.Sku => new[] { "Product", "SKU", "Variant", "Expected pieces", "Counted pieces", "Variance pieces", "Counted boxes", "Counted loose pieces" },
            _ => allHeaders
        };
        var columns = allColumns.Where(column => visibleHeaders.Contains(column.Header, StringComparer.Ordinal))
            .Select(column => column with { Header = Localized(column.Header, language) }).ToArray();
        var rows = groups.Select(group => new DocumentCell[]
        {
            Text(group.ProductName), group.SkuCode is null ? Text(string.Empty) : new DocumentCell.Code(group.SkuCode), Text(group.Variant),
            level is ReportItemGroupingLevel.ProductBatch or ReportItemGroupingLevel.SkuBatch && !group.ExpiryDate.HasValue
                ? Text(Localized("Unknown", language)) : Text(group.ExpiryDate?.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) ?? string.Empty),
            group.ExpectedPieces.HasValue ? new DocumentCell.Integer(group.ExpectedPieces.Value) : Text(Localized("Unknown", language)),
            group.CountedPieces.HasValue ? new DocumentCell.Integer(group.CountedPieces.Value) : Text(Localized("Unknown", language)),
            group.VariancePieces.HasValue ? new DocumentCell.Integer(group.VariancePieces.Value) : Text(Localized("Unknown", language)),
            new DocumentCell.Integer(group.Boxes),
            new DocumentCell.Integer(group.LoosePieces)
        }.Where((_, index) => visibleHeaders.Contains(allHeaders[index], StringComparer.Ordinal)).ToArray()).Select(cells => new TableRow(cells)).ToList();
        return new TableSection(Localized("Grouped stocktake counts", language), columns, rows,
            Localized("No stocktake lines were recorded.", language));
    }

    private static DocumentModel BuildEnterpriseDocument(
        string title,
        string subtitle,
        string documentReference,
        IReadOnlyList<PdfFact> summaryFacts,
        IReadOnlyList<PdfSection> sections,
        string? language,
        string? generatedBy,
        DateTime generatedAtUtc)
    {
        ReportingServiceCollectionExtensions.TryParseLanguage(language, out var documentLanguage);
        var key = title switch
        {
            "Operation bill" => "operation-bill",
            "Payment receipt" => "payment-receipt",
            "Collection receipt" => "payment-receipt",
            "Refund receipt" => "refund-receipt",
            "Adjustment voucher" => "adjustment-voucher",
            "Cash collection receipt" or "Cash receive receipt" => "cash-receipt",
            "Supply landed cost" => "supply-landed-cost",
            "Merchant statement" => "merchant-statement",
            "Stocktake summary" => "stocktake-summary",
            _ => title.Replace(" ", "-", StringComparison.Ordinal).ToLowerInvariant()
        };
        var template = key switch
        {
            "stocktake-summary" => DocumentTemplateKind.Operational,
            "supply-landed-cost" or "merchant-statement" => DocumentTemplateKind.Analytical,
            _ => DocumentTemplateKind.Transactional
        };
        var overviewCount = key == "merchant-statement" ? 8 : 5;
        var overviewFacts = summaryFacts.Take(overviewCount).ToArray();
        var metricFacts = summaryFacts.Skip(overviewCount).Take(4).ToArray();
        var infoSections = new List<InfoSection>
        {
            new(Localized("Overview", documentLanguage), overviewFacts.Select(fact => new InfoField(Localized(fact.Label, documentLanguage), LocalizedValue(fact.Value, documentLanguage), InferFieldDirection(fact.Label))).ToList())
        };
        var tables = new List<TableSection>();
        var notes = new List<string>();
        foreach (var section in sections)
        {
            if (section.Facts is { Count: > 0 })
            {
                infoSections.Add(new InfoSection(Localized(section.Title, documentLanguage), section.Facts.Select(fact => new InfoField(Localized(fact.Label, documentLanguage), LocalizedValue(fact.Value, documentLanguage), InferFieldDirection(fact.Label))).ToList()));
            }
            if (section.Tables is { Count: > 0 })
            {
                foreach (var source in section.Tables)
                {
                    var columns = source.Headers.Select(header => Column(Localized(header, documentLanguage), InferColumnType(header))).ToList();
                    var rows = source.Rows.Select(row => new TableRow(row.Select((cell, index) =>
                        ConvertCell(
                            index < source.Headers.Count ? source.Headers[index] : string.Empty,
                            LocalizedValue(cell, documentLanguage))).ToList())).ToList();
                    tables.Add(new TableSection(Localized(source.Title, documentLanguage), columns, rows, Localized(source.EmptyMessage, documentLanguage)));
                }
            }
            if (!string.IsNullOrWhiteSpace(section.Note)) notes.Add(Localized(section.Note, documentLanguage));
        }

        string[] signatureLabels = key switch
        {
            "operation-bill" => ["Prepared by", "Warehouse representative", "Merchant / customer", "Approved by"],
            "payment-receipt" => ["Recorded by", "Accountant approval", "Merchant acknowledgment"],
            "refund-receipt" => ["Issued by", "Accountant approval", "Recipient acknowledgment"],
            "adjustment-voucher" => ["Requested by", "Reviewed by", "Approved by"],
            "cash-receipt" => ["Cash handed over by", "Cash received by", "Accountant approval"],
            "merchant-statement" => ["Prepared by", "Reviewed by", "Merchant acknowledgment"],
            "stocktake-summary" => ["Counted by", "Reviewed by", "Confirmed by"],
            _ => []
        };
        var signatures = signatureLabels.Length == 0 ? null : new SignatureSection(signatureLabels.Select(label => Localized(label, documentLanguage)).ToList());
        var rowCount = tables.Sum(table => table.Rows.Count);
        return new DocumentModel(
            new Lensee.Modules.Reporting.Application.Models.DocumentMetadata(key, Localized(title, documentLanguage), template, documentLanguage, documentReference, generatedAtUtc, generatedBy, template == DocumentTemplateKind.Operational || tables.Exists(table => table.Columns.Count > 7), rowCount),
            new DocumentHeader(Localized(title, documentLanguage), Localized(subtitle, documentLanguage), LocalizedValue(summaryFacts.FirstOrDefault(fact => fact.Label == "Status")?.Value ?? string.Empty, documentLanguage)),
            infoSections,
            metricFacts.Select(fact => new SummaryMetric(Localized(fact.Label, documentLanguage), LocalizedValue(fact.Value, documentLanguage))).ToList(),
            tables, null, notes, signatures, new DocumentFooter());
    }

    private static DocumentTextDirection InferFieldDirection(string label)
    {
        var normalized = label.ToLowerInvariant();
        return normalized.Contains("sku", StringComparison.Ordinal) ||
            normalized.Contains("code", StringComparison.Ordinal) ||
            normalized.Contains("reference", StringComparison.Ordinal) ||
            normalized.Contains("invoice", StringComparison.Ordinal) ||
            normalized.Contains("operation", StringComparison.Ordinal) ||
            normalized.Contains("phone", StringComparison.Ordinal) ||
            normalized.Contains("email", StringComparison.Ordinal) ||
            normalized.Contains("date", StringComparison.Ordinal) ||
            normalized.Contains("time", StringComparison.Ordinal) ||
            normalized.Contains("التاريخ", StringComparison.Ordinal) ||
            normalized.Contains("المرجع", StringComparison.Ordinal) ||
            normalized.Contains("الهاتف", StringComparison.Ordinal) ||
            normalized.Contains("البريد", StringComparison.Ordinal)
            ? DocumentTextDirection.LeftToRight
            : DocumentTextDirection.Auto;
    }

    private static ColumnDataType InferColumnType(string header)
    {
        var normalized = header.ToLowerInvariant();
        if (normalized.Contains("date") || normalized is "at" or "time" or "created" or "confirmed") return ColumnDataType.DateTime;
        if (normalized.Contains("qty") || normalized.Contains("quantity") || normalized.Contains("count")) return ColumnDataType.Integer;
        if (normalized.Contains("amount") || normalized.Contains("total") || normalized.Contains("price") || normalized.Contains("cost") || normalized.Contains("paid") || normalized.Contains("remaining") || normalized.Contains("balance")) return ColumnDataType.Money;
        if (normalized.Contains("sku") || normalized.Contains("code") || normalized.Contains("reference") || normalized.Contains("invoice") || normalized.Contains("operation")) return ColumnDataType.Code;
        return ColumnDataType.Text;
    }

    private static DocumentCell ConvertCell(string header, string? value)
    {
        var text = value ?? string.Empty;
        return InferColumnType(header) switch
        {
            ColumnDataType.Integer when long.TryParse(text, out var integer) => new DocumentCell.Integer(integer),
            ColumnDataType.Money when decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var number) => new DocumentCell.Money(number),
            ColumnDataType.Percentage when decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var percentage) => new DocumentCell.Percentage(percentage),
            ColumnDataType.Decimal when decimal.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out var decimalValue) => new DocumentCell.Decimal(decimalValue),
            ColumnDataType.Code => new DocumentCell.Code(text),
            ColumnDataType.DateTime when System.DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces | DateTimeStyles.AssumeUniversal, out var dateTime) => new DocumentCell.DateTimeValue(dateTime),
            _ => Text(text)
        };
    }

    private static string LocalizedValue(string value, DocumentLanguage language)
    {
        if (language == DocumentLanguage.English) return value;
        // Date ranges are built as values rather than labels. Keep the range
        // readable in Arabic without translating arbitrary user-entered notes.
        var normalized = value.Replace(" to ", " إلى ", StringComparison.Ordinal);
        return Localized(normalized, language);
    }

    private static string Localized(string value, DocumentLanguage language)
    {
        if (language == DocumentLanguage.English) return value;
        foreach (var fallbackPrefix in new[] { "Uncatalogued product", "Missing SKU" })
        {
            if (value.Length > fallbackPrefix.Length && value.StartsWith(fallbackPrefix, StringComparison.Ordinal))
                return Localized(fallbackPrefix, language) + value[fallbackPrefix.Length..];
        }
        var arabic = DocumentTranslations.Arabic(value);
        return language == DocumentLanguage.Bilingual && !string.Equals(arabic, value, StringComparison.Ordinal) ? $"{arabic} / {value}" : arabic;
    }

    private static bool TryResolveExportFormat(string? value, ExportFormat[] supported, out ExportFormat format) =>
        ReportingServiceCollectionExtensions.TryParseFormat(value, out format) && supported.Contains(format);

    private static IResult InvalidExportFormat() => Results.ValidationProblem(new Dictionary<string, string[]>
    {
        ["format"] = ["The requested export format is not supported for this report."]
    });

    private static IResult RequiredItemGrouping(string key) => Results.ValidationProblem(new Dictionary<string, string[]>
    {
        ["groupingLevel"] = [$"Choose product, productBatch, sku, or skuBatch before exporting the item-level document '{key}'."]
    });

    private static IResult InvalidDocumentLanguage() => Results.ValidationProblem(new Dictionary<string, string[]>
    {
        ["language"] = ["Language must be ar, en, or bi."]
    });

    private static async Task<IResult> ExportLegacyCsvAsync(
        string key,
        object data,
        string? language,
        ReportingDbContext reportingDbContext,
        ICurrentUser currentUser,
        IClock clock,
        IDocumentExportService exportService,
        IOptions<ReportingOptions> reportingOptions,
        CancellationToken cancellationToken,
        ReportItemGroupingLevel? groupingLevel = null)
    {
        if (!ReportingServiceCollectionExtensions.TryParseLanguage(language, out var documentLanguage))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["language"] = ["Language must be ar, en, or bi."] });
        }

        var document = BuildAnalyticalDocument(key, data, documentLanguage, currentUser.Role, clock.UtcNow, groupingLevel);
        if (document.Metadata.RowCount > reportingOptions.Value.MaxExportRows)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["rows"] = [$"This export contains more than {reportingOptions.Value.MaxExportRows} rows. Narrow the selected filters."]
            });
        }
        var exported = await exportService.ExportAsync(document, ExportFormat.Csv, cancellationToken);
        await LogExportAsync(reportingDbContext, currentUser, clock, $"{key}.csv", $"download://reports/{key}.csv", cancellationToken);
        return Results.File(exported.Content, exported.ContentType, exported.FileName);
    }

    private static string FormatValue(ExportFormat format) => format switch
    {
        ExportFormat.Excel => "xlsx",
        ExportFormat.Csv => "csv",
        _ => "pdf"
    };

    private static DocumentModel BuildGroupedOperationsReportDocument(
        IEnumerable<OperationReportRow> source,
        ReportItemGroupingLevel level,
        DocumentLanguage language,
        string? generatedBy,
        DateTime generatedAtUtc)
    {
        var operations = source.ToArray();
        var itemTable = BuildItemHierarchyTable([], level, language);
        var columns = new[]
        {
            Column("Operation", ColumnDataType.Code), Column("Type"), Column("Status"), Column("Client"), Column("Payment"), Column("Created", ColumnDataType.DateTime)
        }.Concat(itemTable.Columns).ToArray();
        var rows = new List<TableRow>();
        foreach (var operation in operations)
        {
            var grouped = BuildItemHierarchyTable(operation.Items, level, language);
            foreach (var item in grouped.Rows)
            {
                rows.Add(new TableRow(new DocumentCell[]
                {
                    new DocumentCell.Code(operation.OperationNumber), Text(operation.OperationType), Text(operation.Status), Text(operation.ClientName),
                    Text(operation.PaymentMethod), new DocumentCell.DateTimeValue(operation.CreatedAt)
                }.Concat(item.Cells).ToArray()));
            }
        }
        var table = new TableSection(Localized("Grouped operation items", language), columns, rows,
            Localized("No data found for the selected criteria.", language));
        var totals = new List<SummaryMetric>
        {
            new(Localized("Operations", language), operations.Length.ToString("#,##0", CultureInfo.InvariantCulture)),
            new(Localized("Sale value total", language), FormatMoney(operations.Sum(row => row.Total)))
        };
        var metadata = new DocumentMetadata("operations", Localized("Operations report", language), DocumentTemplateKind.Analytical,
            language, null, generatedAtUtc, generatedBy, true, rows.Count);
        return new DocumentModel(metadata, new DocumentHeader(Localized("Operations report", language)),
            [new InfoSection(Localized("Report metadata", language),
            [
                new InfoField(Localized("Generated at", language), generatedAtUtc.ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.InvariantCulture)),
                new InfoField(Localized("Generated by", language), generatedBy ?? "-")
            ])], totals, [table], null, [], null, new DocumentFooter());
    }

    private static DocumentModel BuildOperationsSummaryDocument(
        IEnumerable<OperationReportRow> source, DocumentLanguage language, string? generatedBy, DateTime generatedAtUtc)
    {
        var operations = source.ToArray();
        var showClient = operations.Any(row => row.OperationType is "WholesaleSale" or "RetailSale" or "Return");
        var showSales = operations.Any(row => row.OperationType is "WholesaleSale" or "RetailSale");
        var columns = new List<TableColumn>
        {
            Column("Operation", ColumnDataType.Code), Column("Type"), Column("Status")
        };
        if (showClient) columns.Add(Column("Client"));
        if (showSales) columns.Add(Column("Payment"));
        columns.Add(Column("Quantity", ColumnDataType.Integer));
        if (showSales) columns.Add(Column("Bonus", ColumnDataType.Integer));
        columns.Add(Column("Total", ColumnDataType.Money));
        columns.Add(Column("Created", ColumnDataType.DateTime));
        var rows = operations.Select(row =>
        {
            var cells = new List<DocumentCell> { new DocumentCell.Code(row.OperationNumber), Text(row.OperationType), Text(row.Status) };
            if (showClient) cells.Add(Text(row.ClientName));
            if (showSales) cells.Add(Text(row.OperationType is "WholesaleSale" or "RetailSale" ? row.PaymentMethod : null));
            cells.Add(new DocumentCell.Integer(row.Quantity));
            if (showSales) cells.Add(row.OperationType is "WholesaleSale" or "RetailSale" ? new DocumentCell.Integer(row.BonusQuantity) : Text(""));
            cells.Add(new DocumentCell.Money(row.Total));
            cells.Add(new DocumentCell.DateTimeValue(row.CreatedAt));
            return new TableRow(cells);
        }).ToList();
        return BuildTableDocument("operations", "Operations report", language, generatedBy, generatedAtUtc, columns, rows);
    }

    private static string LanguageValue(DocumentLanguage language) => language switch
    {
        DocumentLanguage.Arabic => "ar",
        DocumentLanguage.Bilingual => "bi",
        _ => "en"
    };
}
