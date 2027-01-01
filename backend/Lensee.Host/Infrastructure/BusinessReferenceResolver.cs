using System.Numerics;
using System.Text.RegularExpressions;
using Lensee.Modules.Catalog.Data;
using Lensee.Modules.CRM.Data;
using Lensee.Modules.Finance.Data;
using Lensee.Modules.Identity.Data;
using Lensee.Modules.Inventory.Data;
using Lensee.Modules.Notifications.Data;
using Lensee.Modules.Operations.Data;
using Lensee.Modules.Payments.Data;
using Lensee.Modules.Reporting.Data;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Host.Infrastructure;

public sealed record ResolvedBusinessReference(
    string Code,
    string? DisplayName = null);

public sealed partial class BusinessReferenceResolver(
    IServiceProvider services)
{
    private const string Base32Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";

    [GeneratedRegex(@"\b(?<prefix>OP|PAY|MER|REP|SUP|STK|NTF|REF|BAT|SKU|LOC|USR|CAT|PRD|BRD)-(?<p1>[2-9A-HJ-NP-Z]{4})-(?<p2>[2-9A-HJ-NP-Z]{4})-(?<p3>[2-9A-HJ-NP-Z]{4})-(?<p4>[2-9A-HJ-NP-Z]{4})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FriendlyTokenRegex();

    public static bool TryDecodeFriendlyReferenceSuffix(string token, out string prefix, out string hexSuffix20)
    {
        prefix = string.Empty;
        hexSuffix20 = string.Empty;
        if (string.IsNullOrWhiteSpace(token)) return false;

        var match = FriendlyTokenRegex().Match(token.Trim());
        if (!match.Success) return false;

        prefix = match.Groups["prefix"].Value.ToUpperInvariant();
        var compact = string.Concat(
            match.Groups["p1"].Value,
            match.Groups["p2"].Value,
            match.Groups["p3"].Value,
            match.Groups["p4"].Value).ToUpperInvariant();

        var value = BigInteger.Zero;
        foreach (var ch in compact)
        {
            var digit = Base32Alphabet.IndexOf(ch);
            if (digit < 0) return false;
            value = (value << 5) | (uint)digit;
        }

        var raw = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        var padded = new byte[10];
        if (raw.Length > 10)
        {
            Buffer.BlockCopy(raw, raw.Length - 10, padded, 0, 10);
        }
        else
        {
            Buffer.BlockCopy(raw, 0, padded, 10 - raw.Length, raw.Length);
        }

        hexSuffix20 = Convert.ToHexString(padded).ToLowerInvariant();
        return true;
    }

    public async Task<Dictionary<(string EntityType, Guid EntityId), ResolvedBusinessReference>> ResolveBatchAsync(
        IEnumerable<(string EntityType, Guid EntityId)> items,
        CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<(string, Guid), ResolvedBusinessReference>();
        var distinct = items.Where(x => x.EntityId != Guid.Empty && !string.IsNullOrWhiteSpace(x.EntityType))
            .Distinct()
            .ToList();
        if (distinct.Count == 0) return result;

        var byNorm = distinct.GroupBy(x => NormalizeType(x.EntityType)).ToDictionary(g => g.Key, g => g.ToList());

        await ResolveOperationsAsync(byNorm, result, cancellationToken);
        await ResolveReportingAsync(byNorm, result, cancellationToken);
        await ResolvePaymentsAsync(byNorm, result, cancellationToken);
        await ResolveCrmAsync(byNorm, result, cancellationToken);
        await ResolveNotificationsAsync(byNorm, result, cancellationToken);
        await ResolveFinanceAsync(byNorm, result, cancellationToken);
        await ResolveIdentityAsync(byNorm, result, cancellationToken);
        await ResolveCatalogAsync(byNorm, result, cancellationToken);
        await ResolveInventoryAsync(byNorm, result, cancellationToken);
        await ResolveInventoryTargetsAsync(byNorm, result, cancellationToken);

        return result;
    }

    public async Task<ResolvedBusinessReference?> ResolveAsync(string? entityType, Guid entityId, CancellationToken cancellationToken = default)
    {
        if (entityId == Guid.Empty || string.IsNullOrWhiteSpace(entityType)) return null;
        var batch = await ResolveBatchAsync([(entityType, entityId)], cancellationToken);
        return batch.GetValueOrDefault((entityType, entityId));
    }

    public async Task<string?> RewriteSyntheticTokensAsync(string? text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(text)) return text;

        var matches = FriendlyTokenRegex().Matches(text);
        if (matches.Count == 0) return text;

        var replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in matches)
        {
            var token = match.Value;
            if (replacements.ContainsKey(token)) continue;
            if (!TryDecodeFriendlyReferenceSuffix(token, out var prefix, out var suffix20)) continue;

            var resolved = await ResolveByPrefixAndSuffixAsync(prefix, suffix20, cancellationToken);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                replacements[token] = resolved;
            }
        }

        if (replacements.Count == 0) return text;

        return FriendlyTokenRegex().Replace(text, m =>
            replacements.TryGetValue(m.Value, out var replacement) ? replacement : m.Value);
    }

    private async Task<string?> ResolveByPrefixAndSuffixAsync(string prefix, string suffix20, CancellationToken cancellationToken)
    {
        try
        {
            switch (prefix)
            {
                case "OP":
                    {
                        var db = services.GetService<OperationsDbContext>();
                        if (db is null) return null;
                        var ops = await db.OperationLogs.AsNoTracking()
                            .Select(o => new { o.Id, o.OperationNumber })
                            .ToListAsync(cancellationToken);
                        return ops.FirstOrDefault(o => o.Id.ToString("N").EndsWith(suffix20, StringComparison.OrdinalIgnoreCase))?.OperationNumber;
                    }
                case "PAY":
                    {
                        var db = services.GetService<PaymentsDbContext>();
                        if (db is null) return null;
                        var logs = await db.MainPaymentLogs.AsNoTracking().Select(x => new { x.Id, x.Reference }).ToListAsync(cancellationToken);
                        var hit = logs.FirstOrDefault(x => x.Id.ToString("N").EndsWith(suffix20, StringComparison.OrdinalIgnoreCase))?.Reference;
                        if (!string.IsNullOrWhiteSpace(hit)) return hit;
                        var cols = await db.MerchantAccountCollectionDrafts.AsNoTracking().Select(x => new { x.Id, x.Reference }).ToListAsync(cancellationToken);
                        hit = cols.FirstOrDefault(x => x.Id.ToString("N").EndsWith(suffix20, StringComparison.OrdinalIgnoreCase))?.Reference;
                        if (!string.IsNullOrWhiteSpace(hit)) return hit;
                        var subs = await db.InstallmentSubLogs.AsNoTracking().Select(x => new { x.Id, x.Reference }).ToListAsync(cancellationToken);
                        hit = subs.FirstOrDefault(x => x.Id.ToString("N").EndsWith(suffix20, StringComparison.OrdinalIgnoreCase))?.Reference;
                        if (!string.IsNullOrWhiteSpace(hit)) return hit;
                        var cash = await db.CashRecords.AsNoTracking().Select(x => new { x.Id, x.Reference }).ToListAsync(cancellationToken);
                        hit = cash.FirstOrDefault(x => x.Id.ToString("N").EndsWith(suffix20, StringComparison.OrdinalIgnoreCase))?.Reference;
                        if (!string.IsNullOrWhiteSpace(hit)) return hit;
                        var adjs = await db.FinancialAdjustments.AsNoTracking().Select(x => new { x.Id, x.Reference }).ToListAsync(cancellationToken);
                        return adjs.FirstOrDefault(x => x.Id.ToString("N").EndsWith(suffix20, StringComparison.OrdinalIgnoreCase))?.Reference;
                    }
                case "MER":
                    {
                        var db = services.GetService<CrmDbContext>();
                        if (db is null) return null;
                        var items = await db.Merchants.AsNoTracking().Select(x => new { x.Id, x.Reference, x.BusinessName }).ToListAsync(cancellationToken);
                        var hit = items.FirstOrDefault(x => x.Id.ToString("N").EndsWith(suffix20, StringComparison.OrdinalIgnoreCase));
                        return hit is null ? null : string.IsNullOrWhiteSpace(hit.BusinessName) ? hit.Reference : $"{hit.BusinessName} ({hit.Reference})";
                    }
                case "REP":
                    {
                        var db = services.GetService<CrmDbContext>();
                        if (db is null) return null;
                        var items = await db.Representatives.AsNoTracking().Select(x => new { x.Id, x.Reference, x.Name }).ToListAsync(cancellationToken);
                        var hit = items.FirstOrDefault(x => x.Id.ToString("N").EndsWith(suffix20, StringComparison.OrdinalIgnoreCase));
                        return hit is null ? null : string.IsNullOrWhiteSpace(hit.Name) ? hit.Reference : $"{hit.Name} ({hit.Reference})";
                    }
                case "SUP":
                    {
                        var db = services.GetService<OperationsDbContext>();
                        if (db is null) return null;
                        var items = await db.SupplyShipments.AsNoTracking().Select(x => new { x.Id, x.ShipmentNumber }).ToListAsync(cancellationToken);
                        return items.FirstOrDefault(x => x.Id.ToString("N").EndsWith(suffix20, StringComparison.OrdinalIgnoreCase))?.ShipmentNumber;
                    }
                case "STK":
                    {
                        var db = services.GetService<OperationsDbContext>();
                        if (db is null) return null;
                        var items = await db.StocktakeSessions.AsNoTracking().Select(x => new { x.Id, x.SessionNumber }).ToListAsync(cancellationToken);
                        return items.FirstOrDefault(x => x.Id.ToString("N").EndsWith(suffix20, StringComparison.OrdinalIgnoreCase))?.SessionNumber;
                    }
                case "NTF":
                    {
                        var db = services.GetService<NotificationsDbContext>();
                        if (db is null) return null;
                        var items = await db.NotificationLogs.AsNoTracking().Select(x => new { x.Id, x.NotificationNumber }).ToListAsync(cancellationToken);
                        return items.FirstOrDefault(x => x.Id.ToString("N").EndsWith(suffix20, StringComparison.OrdinalIgnoreCase))?.NotificationNumber;
                    }
                default:
                    return null;
            }
        }
        catch
        {
            return null;
        }
    }

    private async Task ResolveOperationsAsync(
        Dictionary<string, List<(string EntityType, Guid EntityId)>> byNorm,
        Dictionary<(string, Guid), ResolvedBusinessReference> result,
        CancellationToken cancellationToken)
    {
        var db = services.GetService<OperationsDbContext>();
        if (db is null) return;

        try
        {
            if (byNorm.TryGetValue("operation", out var opItems))
            {
                var ids = opItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.OperationLogs.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.OperationNumber, cancellationToken);
                foreach (var item in opItems)
                {
                    if (map.TryGetValue(item.EntityId, out var num) && !string.IsNullOrWhiteSpace(num))
                        result[item] = new ResolvedBusinessReference(num);
                }
            }

            if (byNorm.TryGetValue("supplyshipment", out var supItems))
            {
                var ids = supItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.SupplyShipments.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.ShipmentNumber, cancellationToken);
                foreach (var item in supItems)
                {
                    if (map.TryGetValue(item.EntityId, out var num) && !string.IsNullOrWhiteSpace(num))
                        result[item] = new ResolvedBusinessReference(num);
                }
            }

            if (byNorm.TryGetValue("stocktake", out var stkItems))
            {
                var ids = stkItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.StocktakeSessions.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.SessionNumber, cancellationToken);
                foreach (var item in stkItems)
                {
                    if (map.TryGetValue(item.EntityId, out var num) && !string.IsNullOrWhiteSpace(num))
                        result[item] = new ResolvedBusinessReference(num);
                }
            }

            if (byNorm.TryGetValue("operationcorrection", out var corItems))
            {
                var ids = corItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.OperationCorrectionProposals.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.ProposalNumber, cancellationToken);
                foreach (var item in corItems)
                {
                    if (map.TryGetValue(item.EntityId, out var num) && !string.IsNullOrWhiteSpace(num))
                        result[item] = new ResolvedBusinessReference(num);
                }
            }

            if (byNorm.TryGetValue("merchantexpiryrecall", out var mrcItems))
            {
                var ids = mrcItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.MerchantExpiryRecalls.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.Reference, cancellationToken);
                foreach (var item in mrcItems)
                {
                    if (map.TryGetValue(item.EntityId, out var num) && !string.IsNullOrWhiteSpace(num))
                        result[item] = new ResolvedBusinessReference(num);
                }
            }
        }
        catch
        {
            // Ignore in narrow unit test hosts where OperationsDbContext is not configured.
        }
    }

    private async Task ResolvePaymentsAsync(
        Dictionary<string, List<(string EntityType, Guid EntityId)>> byNorm,
        Dictionary<(string, Guid), ResolvedBusinessReference> result,
        CancellationToken cancellationToken)
    {
        if (!byNorm.TryGetValue("payment", out var payItems)) return;
        var db = services.GetService<PaymentsDbContext>();
        if (db is null) return;

        try
        {
            var ids = payItems.Select(x => x.EntityId).Distinct().ToArray();
            var mainMap = await db.MainPaymentLogs.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Reference, cancellationToken);
            var colMap = await db.MerchantAccountCollectionDrafts.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Reference, cancellationToken);
            var subMap = await db.InstallmentSubLogs.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Reference, cancellationToken);
            var cashMap = await db.CashRecords.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Reference, cancellationToken);
            var adjMap = await db.FinancialAdjustments.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Reference, cancellationToken);

            foreach (var item in payItems)
            {
                if (mainMap.TryGetValue(item.EntityId, out var r) && !string.IsNullOrWhiteSpace(r))
                    result[item] = new ResolvedBusinessReference(r);
                else if (colMap.TryGetValue(item.EntityId, out r) && !string.IsNullOrWhiteSpace(r))
                    result[item] = new ResolvedBusinessReference(r);
                else if (subMap.TryGetValue(item.EntityId, out r) && !string.IsNullOrWhiteSpace(r))
                    result[item] = new ResolvedBusinessReference(r);
                else if (cashMap.TryGetValue(item.EntityId, out r) && !string.IsNullOrWhiteSpace(r))
                    result[item] = new ResolvedBusinessReference(r);
                else if (adjMap.TryGetValue(item.EntityId, out r) && !string.IsNullOrWhiteSpace(r))
                    result[item] = new ResolvedBusinessReference(r);
            }
        }
        catch
        {
            // Ignore in narrow unit test hosts.
        }
    }

    private async Task ResolveCrmAsync(
        Dictionary<string, List<(string EntityType, Guid EntityId)>> byNorm,
        Dictionary<(string, Guid), ResolvedBusinessReference> result,
        CancellationToken cancellationToken)
    {
        var db = services.GetService<CrmDbContext>();
        if (db is null) return;

        try
        {
            if (byNorm.TryGetValue("merchant", out var merItems))
            {
                var ids = merItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.Merchants.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => (x.Reference, x.BusinessName), cancellationToken);
                foreach (var item in merItems)
                {
                    if (map.TryGetValue(item.EntityId, out var val) && !string.IsNullOrWhiteSpace(val.Reference))
                        result[item] = new ResolvedBusinessReference(val.Reference, val.BusinessName);
                }
            }

            if (byNorm.TryGetValue("representative", out var repItems))
            {
                var ids = repItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.Representatives.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => (x.Reference, x.Name), cancellationToken);
                foreach (var item in repItems)
                {
                    if (map.TryGetValue(item.EntityId, out var val) && !string.IsNullOrWhiteSpace(val.Reference))
                        result[item] = new ResolvedBusinessReference(val.Reference, val.Name);
                }
            }
        }
        catch
        {
            // Ignore in narrow unit test hosts.
        }
    }

    private async Task ResolveNotificationsAsync(
        Dictionary<string, List<(string EntityType, Guid EntityId)>> byNorm,
        Dictionary<(string, Guid), ResolvedBusinessReference> result,
        CancellationToken cancellationToken)
    {
        if (!byNorm.TryGetValue("notification", out var ntfItems)) return;
        var db = services.GetService<NotificationsDbContext>();
        if (db is null) return;

        try
        {
            var ids = ntfItems.Select(x => x.EntityId).Distinct().ToArray();
            var map = await db.NotificationLogs.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.NotificationNumber, cancellationToken);
            foreach (var item in ntfItems)
            {
                if (map.TryGetValue(item.EntityId, out var num) && !string.IsNullOrWhiteSpace(num))
                    result[item] = new ResolvedBusinessReference(num);
            }
        }
        catch
        {
            // Ignore in narrow unit test hosts.
        }
    }

    private async Task ResolveFinanceAsync(
        Dictionary<string, List<(string EntityType, Guid EntityId)>> byNorm,
        Dictionary<(string, Guid), ResolvedBusinessReference> result,
        CancellationToken cancellationToken)
    {
        var db = services.GetService<FinanceDbContext>();
        if (db is null) return;

        try
        {
            if (byNorm.TryGetValue("financeaccount", out var accItems))
            {
                var ids = accItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.FinanceAccounts.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => (x.AccountCode, x.Name), cancellationToken);
                foreach (var item in accItems)
                {
                    if (map.TryGetValue(item.EntityId, out var val) && !string.IsNullOrWhiteSpace(val.AccountCode))
                        result[item] = new ResolvedBusinessReference(val.AccountCode, val.Name);
                }
            }

            if (byNorm.TryGetValue("financeexpense", out var expItems))
            {
                var ids = expItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.FinanceExpenses.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.Reference, cancellationToken);
                foreach (var item in expItems)
                {
                    if (map.TryGetValue(item.EntityId, out var val) && !string.IsNullOrWhiteSpace(val))
                        result[item] = new ResolvedBusinessReference(val);
                }
            }

            if (byNorm.TryGetValue("clevelwithdrawal", out var wdrItems))
            {
                var ids = wdrItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.CLevelWithdrawals.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.Reference, cancellationToken);
                foreach (var item in wdrItems)
                {
                    if (map.TryGetValue(item.EntityId, out var val) && !string.IsNullOrWhiteSpace(val))
                        result[item] = new ResolvedBusinessReference(val);
                }
            }

            if (byNorm.TryGetValue("financetransfer", out var trfItems))
            {
                var ids = trfItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.FinanceTransfers.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.Reference, cancellationToken);
                foreach (var item in trfItems)
                {
                    if (map.TryGetValue(item.EntityId, out var val) && !string.IsNullOrWhiteSpace(val))
                        result[item] = new ResolvedBusinessReference(val);
                }
            }

            if (byNorm.TryGetValue("financeopeningbalance", out var fobItems))
            {
                var ids = fobItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.FinanceOpeningBalances.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.Reference, cancellationToken);
                foreach (var item in fobItems)
                {
                    if (map.TryGetValue(item.EntityId, out var val) && !string.IsNullOrWhiteSpace(val))
                        result[item] = new ResolvedBusinessReference(val);
                }
            }

            if (byNorm.TryGetValue("financeledgerentry", out var fleItems))
            {
                var ids = fleItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.FinanceLedgerEntries.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.Reference, cancellationToken);
                foreach (var item in fleItems)
                {
                    if (map.TryGetValue(item.EntityId, out var val) && !string.IsNullOrWhiteSpace(val))
                        result[item] = new ResolvedBusinessReference(val);
                }
            }
        }
        catch
        {
            // Ignore in narrow unit test hosts.
        }
    }

    private async Task ResolveIdentityAsync(
        Dictionary<string, List<(string EntityType, Guid EntityId)>> byNorm,
        Dictionary<(string, Guid), ResolvedBusinessReference> result,
        CancellationToken cancellationToken)
    {
        if (!byNorm.TryGetValue("user", out var usrItems)) return;
        var db = services.GetService<IdentityDbContext>();
        if (db is null) return;

        try
        {
            var ids = usrItems.Select(x => x.EntityId).Distinct().ToArray();
            var map = await db.Users.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => (x.Username, x.FullName), cancellationToken);
            foreach (var item in usrItems)
            {
                if (map.TryGetValue(item.EntityId, out var val))
                    result[item] = new ResolvedBusinessReference(val.Username, val.FullName);
            }
        }
        catch
        {
            // Ignore in narrow unit test hosts.
        }
    }

    private async Task ResolveCatalogAsync(
        Dictionary<string, List<(string EntityType, Guid EntityId)>> byNorm,
        Dictionary<(string, Guid), ResolvedBusinessReference> result,
        CancellationToken cancellationToken)
    {
        var db = services.GetService<CatalogDbContext>();
        if (db is null) return;

        try
        {
            if (byNorm.TryGetValue("sku", out var skuItems))
            {
                var ids = skuItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.Skus.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.SkuCode, cancellationToken);
                foreach (var item in skuItems)
                {
                    if (map.TryGetValue(item.EntityId, out var code) && !string.IsNullOrWhiteSpace(code))
                        result[item] = new ResolvedBusinessReference(code);
                }
            }

            if (byNorm.TryGetValue("product", out var prdItems))
            {
                var ids = prdItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.Products.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
                foreach (var item in prdItems)
                {
                    if (map.TryGetValue(item.EntityId, out var name) && !string.IsNullOrWhiteSpace(name))
                        result[item] = new ResolvedBusinessReference(name);
                }
            }

            if (byNorm.TryGetValue("brand", out var brdItems))
            {
                var ids = brdItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.Brands.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
                foreach (var item in brdItems)
                {
                    if (map.TryGetValue(item.EntityId, out var name) && !string.IsNullOrWhiteSpace(name))
                        result[item] = new ResolvedBusinessReference(name);
                }
            }

            if (byNorm.TryGetValue("category", out var catItems))
            {
                var ids = catItems.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.Categories.AsNoTracking()
                    .Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
                foreach (var item in catItems)
                {
                    if (map.TryGetValue(item.EntityId, out var name) && !string.IsNullOrWhiteSpace(name))
                        result[item] = new ResolvedBusinessReference(name);
                }
            }
        }
        catch
        {
            // Ignore in narrow unit test hosts.
        }
    }

    private async Task ResolveInventoryAsync(
        Dictionary<string, List<(string EntityType, Guid EntityId)>> byNorm,
        Dictionary<(string, Guid), ResolvedBusinessReference> result,
        CancellationToken cancellationToken)
    {
        if (!byNorm.TryGetValue("location", out var locItems)) return;
        var db = services.GetService<InventoryDbContext>();
        if (db is null) return;

        try
        {
            var ids = locItems.Select(x => x.EntityId).Distinct().ToArray();
            var map = await db.Locations.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.Name, cancellationToken);
            foreach (var item in locItems)
            {
                if (map.TryGetValue(item.EntityId, out var name) && !string.IsNullOrWhiteSpace(name))
                    result[item] = new ResolvedBusinessReference(name);
            }
        }
        catch
        {
            // Ignore in narrow unit test hosts.
        }
    }

    private async Task ResolveReportingAsync(
        Dictionary<string, List<(string EntityType, Guid EntityId)>> byNorm,
        Dictionary<(string, Guid), ResolvedBusinessReference> result,
        CancellationToken cancellationToken)
    {
        if (!byNorm.TryGetValue("export", out var exportItems) && !byNorm.TryGetValue("exportlog", out exportItems)) return;
        var db = services.GetService<ReportingDbContext>();
        if (db is null) return;
        try
        {
            var ids = exportItems.Select(x => x.EntityId).Distinct().ToArray();
            var map = await db.ExportLogs.AsNoTracking()
                .Where(x => ids.Contains(x.Id))
                .ToDictionaryAsync(x => x.Id, x => x.ReportType, cancellationToken);
            foreach (var item in exportItems)
            {
                if (map.TryGetValue(item.EntityId, out var reportType) && !string.IsNullOrWhiteSpace(reportType))
                    result[item] = new ResolvedBusinessReference(reportType);
            }
        }
        catch
        {
            // Ignore in narrow unit test hosts where ReportingDbContext is not configured.
        }
    }

    private async Task ResolveInventoryTargetsAsync(
        Dictionary<string, List<(string EntityType, Guid EntityId)>> byNorm,
        Dictionary<(string, Guid), ResolvedBusinessReference> result,
        CancellationToken cancellationToken)
    {
        var db = services.GetService<InventoryDbContext>();
        if (db is null) return;
        try
        {
            if (byNorm.TryGetValue("stockbalance", out var balances))
            {
                var ids = balances.Select(x => x.EntityId).Distinct().ToArray();
                var existing = await db.StockBalances.AsNoTracking().Where(x => ids.Contains(x.Id)).Select(x => x.Id).ToListAsync(cancellationToken);
                foreach (var item in balances.Where(x => existing.Contains(x.EntityId)))
                    result[item] = new ResolvedBusinessReference("Stock balance");
            }

            if (byNorm.TryGetValue("inventorybatch", out var batches))
            {
                var ids = batches.Select(x => x.EntityId).Distinct().ToArray();
                var map = await db.InventoryBatches.AsNoTracking().Where(x => ids.Contains(x.Id))
                    .ToDictionaryAsync(x => x.Id, x => x.LotNumber, cancellationToken);
                foreach (var item in batches)
                {
                    if (map.TryGetValue(item.EntityId, out var lotNumber))
                        result[item] = new ResolvedBusinessReference(string.IsNullOrWhiteSpace(lotNumber) ? "Inventory batch" : lotNumber);
                }
            }
        }
        catch
        {
            // Ignore in narrow unit test hosts where InventoryDbContext is not configured.
        }
    }

    private static string NormalizeType(string entityType) => entityType.Trim().ToLowerInvariant() switch
    {
        "operation" or "operationlog" or "operationline" => "operation",
        "payment" or "paymentlog" or "paymentsublog" or "paymentcollection" or "cashrecord" or "cashtransaction" or "financialadjustment" => "payment",
        "merchant" => "merchant",
        "representative" => "representative",
        "supplyshipment" or "supply" => "supplyshipment",
        "stocktake" or "stocktakesession" => "stocktake",
        "operationcorrection" or "operationcorrectionproposal" => "operationcorrection",
        "merchantexpiryrecall" => "merchantexpiryrecall",
        "notification" or "notificationlog" => "notification",
        "financeaccount" => "financeaccount",
        "financeexpense" => "financeexpense",
        "clevelwithdrawal" => "clevelwithdrawal",
        "financetransfer" => "financetransfer",
        "financeopeningbalance" => "financeopeningbalance",
        "financeledgerentry" => "financeledgerentry",
        "user" => "user",
        "sku" or "productsku" => "sku",
        "product" => "product",
        "brand" => "brand",
        "category" => "category",
        "location" or "warehouse" => "location",
        "export" or "exportlog" or "reports" => "export",
        _ => entityType.Trim().ToLowerInvariant()
    };
}
