using Lensee.Modules.Payments.Data;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Host.Infrastructure;

internal static class PaymentReadState
{
    public static decimal? RemainingSettlement(ReturnEntitlement entitlement, decimal approvedWaivers)
    {
        if (entitlement.Status == "Cancelled" || EffectiveReturnEntitlementStatus(entitlement) == "NoSettlementRequired") return 0m;
        if (entitlement.PaymentTrack == FailedDeliveryReturnFinanceRepairService.ReconciliationRequiredPaymentTrack) return null;
        if (IsLegacyReturnEntitlementAmbiguous(entitlement)) return null;
        var remaining = Math.Max(entitlement.NormalAmount + entitlement.ExceptionAmount - entitlement.SettledAmount - approvedWaivers, 0m);
        return entitlement.Status == "Settled" && remaining > 0m ? null : remaining;
    }

    public static string EffectiveReturnEntitlementStatus(ReturnEntitlement entitlement)
    {
        if (entitlement.Status is "Cancelled" or "Settled") return entitlement.Status;
        var noSettlementRequired = entitlement.NormalAmount == 0m && entitlement.ExceptionAmount == 0m &&
               entitlement.ReservedAmount == 0m && entitlement.SettledAmount == 0m &&
               entitlement.SourceSettledAmount == 0m && entitlement.AccountLevelSettledAmount == 0m &&
               entitlement.MerchantAccountSettledAmount == 0m && entitlement.OtherPaymentsSettledAmount == 0m &&
               string.IsNullOrWhiteSpace(entitlement.ReservedScope) &&
               entitlement.PaymentTrack != FailedDeliveryReturnFinanceRepairService.ReconciliationRequiredPaymentTrack &&
               !IsLegacyReturnEntitlementAmbiguous(entitlement);
        return noSettlementRequired ? "NoSettlementRequired" : entitlement.Status == "NoSettlementRequired" ? "Held" : entitlement.Status;
    }

    public static bool IsLegacyReturnEntitlementAmbiguous(ReturnEntitlement entitlement) =>
        (entitlement.SettledAmount > 0m && entitlement.SourceSettledAmount == 0m && entitlement.MerchantAccountSettledAmount == 0m && entitlement.OtherPaymentsSettledAmount == 0m) ||
        entitlement.AccountLevelSettledAmount != entitlement.MerchantAccountSettledAmount + entitlement.OtherPaymentsSettledAmount ||
        (entitlement.ReservedAmount > 0m && string.IsNullOrWhiteSpace(entitlement.ReservedScope));

    public static async Task<Dictionary<Guid, EntitlementReadState>> LoadEntitlementsAsync(
        PaymentsDbContext payments, Guid[] operationIds, CancellationToken cancellationToken)
    {
        if (operationIds.Length == 0) return [];
        var entitlements = await payments.ReturnEntitlements.AsNoTracking()
            .Where(value => operationIds.Contains(value.ReturnOperationId))
            .ToListAsync(cancellationToken);
        if (entitlements.Count == 0) return [];
        var entitlementIds = entitlements.Select(value => value.Id).ToArray();
        var approvedWaivers = await payments.ReturnEntitlementWaivers.AsNoTracking()
            .Where(value => entitlementIds.Contains(value.ReturnEntitlementId) && value.Status == "Approved")
            .GroupBy(value => value.ReturnEntitlementId)
            .Select(group => new { Id = group.Key, Amount = group.Sum(value => value.Amount) })
            .ToDictionaryAsync(value => value.Id, value => value.Amount, cancellationToken);
        return entitlements.ToDictionary(value => value.ReturnOperationId,
            value => new EntitlementReadState(EffectiveReturnEntitlementStatus(value), RemainingSettlement(value, approvedWaivers.GetValueOrDefault(value.Id))));
    }

    public static string? Resolve(string status, string? operationStatus, EntitlementReadState? entitlement)
    {
        if (entitlement is { Status: "NoSettlementRequired" }) return "NoSettlementRequired";
        if (entitlement is { Status: "Settled" })
        {
            if (entitlement.Remaining is null) return "ReviewPending";
            return operationStatus == "FailedDelivery" ? "RefundSettled" : "Settled";
        }
        // An active entitlement can still require a payout even if the parent
        // collection was cancelled. Leave its balance to the existing workflow.
        if (entitlement is { Status: not "Cancelled" })
            return null;
        if (status == "Cancelled")
            return "Cancelled";
        if (operationStatus == "FailedDelivery")
            return "FailedDelivery";

        return null;
    }

    internal sealed record EntitlementReadState(string Status, decimal? Remaining);
}
