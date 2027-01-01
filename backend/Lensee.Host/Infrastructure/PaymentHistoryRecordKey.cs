using System.Text.Json;
using Lensee.Modules.Payments.Data;

namespace Lensee.Host.Infrastructure;

internal readonly record struct PaymentHistoryRecordKey(string Type, Guid Id)
{
    public static PaymentHistoryRecordKey Resolve(PaymentAuditEvent item)
    {
        var action = item.Action ?? string.Empty;
        if (action.StartsWith("MerchantAccountCollection", StringComparison.Ordinal) || action == "CollectionReassigned")
            return new PaymentHistoryRecordKey("Collection", item.CollectionDraftId ?? ReadGuid(item.DataJson, "id", "collectionDraftId") ?? item.Id);

        if (action.StartsWith("ReturnEntitlementWaiver", StringComparison.Ordinal))
            return new PaymentHistoryRecordKey("ReturnWaiver", item.CollectionDraftId ?? ReadGuid(item.DataJson, "waiverId", "id") ?? item.Id);

        if (action.StartsWith("PaymentSubLog", StringComparison.Ordinal) || action.StartsWith("Installment", StringComparison.Ordinal))
            return new PaymentHistoryRecordKey("Installment", ReadGuid(item.DataJson, "subLogId", "id") ?? item.PaymentLogId ?? item.Id);

        if (action.StartsWith("FinancialAdjustment", StringComparison.Ordinal) || action == "CashRefundPaidOut")
            return new PaymentHistoryRecordKey("Adjustment", ReadGuid(item.DataJson, "adjustmentId", "id") ?? item.PaymentLogId ?? item.Id);

        if (action == "ReturnEntitlementSettlementRequested")
        {
            if (ReadGuid(item.DataJson, "adjustmentId") is { } adjustmentId)
                return new PaymentHistoryRecordKey("Adjustment", adjustmentId);
            if (ReadGuid(item.DataJson, "cashRecordId") is { } cashRecordId)
                return new PaymentHistoryRecordKey("CashRecord", cashRecordId);
            return new PaymentHistoryRecordKey("ReturnEntitlement", ReadGuid(item.DataJson, "id", "entitlementId") ?? item.Id);
        }

        if (action.StartsWith("CashReceipt", StringComparison.Ordinal) || action.StartsWith("CashRefund", StringComparison.Ordinal))
            return new PaymentHistoryRecordKey("CashRecord", ReadGuid(item.DataJson, "cashRecordId", "recordId", "id") ?? item.PaymentLogId ?? item.Id);

        if (action.StartsWith("ReturnEntitlement", StringComparison.Ordinal))
            return new PaymentHistoryRecordKey("ReturnEntitlement", ReadGuid(item.DataJson, "entitlementId", "id") ?? item.PaymentLogId ?? item.Id);

        if (item.PaymentLogId.HasValue) return new PaymentHistoryRecordKey("PaymentLog", item.PaymentLogId.Value);
        if (item.CollectionDraftId.HasValue) return new PaymentHistoryRecordKey("Collection", item.CollectionDraftId.Value);
        return new PaymentHistoryRecordKey("PaymentActivity", item.Id);
    }

    private static Guid? ReadGuid(string? json, params string[] names)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (!names.Contains(property.Name, StringComparer.OrdinalIgnoreCase)) continue;
                var raw = property.Value.ValueKind == JsonValueKind.String
                    ? property.Value.GetString()
                    : property.Value.ToString();
                if (Guid.TryParse(raw, out var id)) return id;
            }
        }
        catch (JsonException)
        {
            // Historical malformed details remain visible as an event fallback.
        }
        return null;
    }
}
