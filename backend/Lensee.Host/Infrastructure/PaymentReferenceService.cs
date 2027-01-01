using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lensee.Modules.Payments.Data;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Host.Infrastructure;

public static partial class PaymentReferenceService
{
    private static readonly Regex SyntheticCashTokenRegex = SyntheticCashTokenPattern();
    private static readonly Regex ShorthandReferenceRegex = ShorthandReferencePattern();
    private static readonly JsonSerializerOptions AllocationJsonOptions = new() { PropertyNameCaseInsensitive = true };

    [GeneratedRegex("^CASH-[0-9a-fA-F]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex SyntheticCashTokenPattern();

    [GeneratedRegex("^(?<prefix>PAY|COL|SUB|CASH|REF|ADJ)(?:[-\\s]+)?(?<digits>[0-9]{1,12})$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShorthandReferencePattern();

    public static bool TryNormalizeShorthandReference(string? input, out string canonical)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(input)) return false;
        var match = ShorthandReferenceRegex.Match(input.Trim());
        if (!match.Success) return false;
        if (!long.TryParse(match.Groups["digits"].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture, out var seq)
            || seq < 1 || seq > 999_999_999_999L)
        {
            return false;
        }

        canonical = string.Create(CultureInfo.InvariantCulture, $"{match.Groups["prefix"].Value.ToUpperInvariant()}-{seq:D12}");
        return true;
    }

    public static string? FormatExternalTransactionReference(string? movementMethod, string? transactionReference)
    {
        if (string.IsNullOrWhiteSpace(transactionReference)) return null;
        var trimmed = transactionReference.Trim();
        var isCash = string.IsNullOrWhiteSpace(movementMethod)
            || string.Equals(movementMethod, "CashHandToHand", StringComparison.OrdinalIgnoreCase);
        if (isCash && SyntheticCashTokenRegex.IsMatch(trimmed)) return null;
        return trimmed;
    }

    public static async Task<string?> GetAsync(PaymentsDbContext db, string kind, Guid recordId, CancellationToken cancellationToken)
    {
        var normalizedKind = NormalizeKind(kind);
        if (!db.Database.IsRelational())
        {
            return normalizedKind switch
            {
                "PAY" => await db.MainPaymentLogs.AsNoTracking().Where(value => value.Id == recordId).Select(value => value.Reference).FirstOrDefaultAsync(cancellationToken),
                "COL" => await db.MerchantAccountCollectionDrafts.AsNoTracking().Where(value => value.Id == recordId).Select(value => value.Reference).FirstOrDefaultAsync(cancellationToken),
                "SUB" => await db.InstallmentSubLogs.AsNoTracking().Where(value => value.Id == recordId).Select(value => value.Reference).FirstOrDefaultAsync(cancellationToken),
                "CASH" => await db.CashRecords.AsNoTracking().Where(value => value.Id == recordId && value.PaymentType != "CashRefund").Select(value => value.Reference).FirstOrDefaultAsync(cancellationToken),
                "REF" => await db.CashRecords.AsNoTracking().Where(value => value.Id == recordId && value.PaymentType == "CashRefund").Select(value => value.Reference).FirstOrDefaultAsync(cancellationToken),
                "ADJ" => await db.FinancialAdjustments.AsNoTracking().Where(value => value.Id == recordId).Select(value => value.Reference).FirstOrDefaultAsync(cancellationToken),
                _ => null
            };
        }

        var rows = await db.Database.SqlQueryRaw<string>(
            "SELECT code AS \"Value\" FROM payments.payment_references WHERE kind = {0} AND record_id = {1}", normalizedKind, recordId).ToListAsync(cancellationToken);
        return rows.FirstOrDefault();
    }

    public static async Task<Dictionary<Guid, string>> GetReferencesByRecordIdsAsync(
        PaymentsDbContext db,
        IEnumerable<Guid> recordIds,
        CancellationToken cancellationToken)
    {
        var ids = recordIds.Where(id => id != Guid.Empty).Distinct().ToArray();
        if (ids.Length == 0) return [];

        var result = new Dictionary<Guid, string>(ids.Length);
        var logs = await db.MainPaymentLogs.AsNoTracking()
            .Where(value => ids.Contains(value.Id))
            .Select(value => new { value.Id, value.Reference })
            .ToListAsync(cancellationToken);
        foreach (var row in logs)
            if (!string.IsNullOrWhiteSpace(row.Reference)) result[row.Id] = row.Reference;

        var remaining = ids.Where(id => !result.ContainsKey(id)).ToArray();
        if (remaining.Length == 0) return result;

        var drafts = await db.MerchantAccountCollectionDrafts.AsNoTracking()
            .Where(value => remaining.Contains(value.Id))
            .Select(value => new { value.Id, value.Reference })
            .ToListAsync(cancellationToken);
        foreach (var row in drafts)
            if (!string.IsNullOrWhiteSpace(row.Reference)) result[row.Id] = row.Reference;

        remaining = ids.Where(id => !result.ContainsKey(id)).ToArray();
        if (remaining.Length == 0) return result;

        var subs = await db.InstallmentSubLogs.AsNoTracking()
            .Where(value => remaining.Contains(value.Id))
            .Select(value => new { value.Id, value.Reference })
            .ToListAsync(cancellationToken);
        foreach (var row in subs)
            if (!string.IsNullOrWhiteSpace(row.Reference)) result[row.Id] = row.Reference;

        remaining = ids.Where(id => !result.ContainsKey(id)).ToArray();
        if (remaining.Length == 0) return result;

        var cash = await db.CashRecords.AsNoTracking()
            .Where(value => remaining.Contains(value.Id))
            .Select(value => new { value.Id, value.Reference })
            .ToListAsync(cancellationToken);
        foreach (var row in cash)
            if (!string.IsNullOrWhiteSpace(row.Reference)) result[row.Id] = row.Reference;

        remaining = ids.Where(id => !result.ContainsKey(id)).ToArray();
        if (remaining.Length == 0) return result;

        var adjustments = await db.FinancialAdjustments.AsNoTracking()
            .Where(value => remaining.Contains(value.Id))
            .Select(value => new { value.Id, value.Reference })
            .ToListAsync(cancellationToken);
        foreach (var row in adjustments)
            if (!string.IsNullOrWhiteSpace(row.Reference)) result[row.Id] = row.Reference;

        return result;
    }

    public static async Task<Guid?> ResolveAsync(PaymentsDbContext db, string reference, CancellationToken cancellationToken)
    {
        var resolved = await ResolveRecordAsync(db, reference, cancellationToken);
        return resolved?.Id;
    }

    public static async Task<PaymentReferenceResolution?> ResolveRecordAsync(PaymentsDbContext db, string reference, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        var trimmed = reference.Trim();

        if (!db.Database.IsRelational())
        {
            return await ResolveInMemoryAsync(db, trimmed, cancellationToken);
        }

        var rows = await db.Database.SqlQueryRaw<string>("""
            SELECT (r.kind || '|' || r.record_id::text || '|' || r.code || '|' || COALESCE(
                CASE WHEN upper(r.code) = upper({0}) THEN ''
                ELSE (SELECT a.alias FROM payments.payment_reference_aliases a WHERE a.code = r.code AND upper(a.alias) = upper({0}) LIMIT 1)
                END, '')) AS "Value"
            FROM payments.payment_references r
            WHERE upper(r.code) = upper({0})
               OR EXISTS (SELECT 1 FROM payments.payment_reference_aliases a WHERE a.code = r.code AND upper(a.alias) = upper({0}))
            LIMIT 2
            """, trimmed).ToListAsync(cancellationToken);
        if (rows.Count == 1)
        {
            var parts = rows[0].Split('|', 4);
            var matchedAlias = parts.Length > 3 && !string.IsNullOrWhiteSpace(parts[3]) ? parts[3] : null;
            return new PaymentReferenceResolution(parts[0], Guid.Parse(parts[1]), parts[2], matchedAlias);
        }
        if (rows.Count > 1) return null;

        if (TryNormalizeShorthandReference(trimmed, out var canonical)
            && !string.Equals(canonical, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            var expandedRows = await db.Database.SqlQueryRaw<string>("""
                SELECT (r.kind || '|' || r.record_id::text || '|' || r.code) AS "Value"
                FROM payments.payment_references r
                WHERE upper(r.code) = upper({0})
                LIMIT 2
                """, canonical).ToListAsync(cancellationToken);
            if (expandedRows.Count == 1)
            {
                var parts = expandedRows[0].Split('|', 3);
                return new PaymentReferenceResolution(parts[0], Guid.Parse(parts[1]), parts[2], null);
            }
        }

        return null;
    }

    public static async Task<IReadOnlyList<Guid>> GetLinkedOperationIdsAsync(
        PaymentsDbContext db,
        PaymentReferenceResolution resolved,
        CancellationToken cancellationToken)
    {
        switch (resolved.Kind)
        {
            case "PAY":
                {
                    var opId = await db.MainPaymentLogs.AsNoTracking()
                        .Where(value => value.Id == resolved.Id && !value.IsDeleted)
                        .Select(value => (Guid?)value.OperationId)
                        .FirstOrDefaultAsync(cancellationToken);
                    return opId.HasValue ? [opId.Value] : [];
                }
            case "SUB":
                {
                    var opId = await db.InstallmentSubLogs.AsNoTracking()
                        .Where(value => value.Id == resolved.Id && !value.MainLog.IsDeleted)
                        .Select(value => (Guid?)value.MainLog.OperationId)
                        .FirstOrDefaultAsync(cancellationToken);
                    return opId.HasValue ? [opId.Value] : [];
                }
            case "CASH":
            case "REF":
                {
                    var opId = await db.CashRecords.AsNoTracking()
                        .Where(value => value.Id == resolved.Id)
                        .Select(value => value.OperationId)
                        .FirstOrDefaultAsync(cancellationToken);
                    return opId.HasValue ? [opId.Value] : [];
                }
            case "ADJ":
                {
                    var opId = await db.FinancialAdjustments.AsNoTracking()
                        .Where(value => value.Id == resolved.Id)
                        .Select(value => value.OperationId)
                        .FirstOrDefaultAsync(cancellationToken);
                    return opId.HasValue ? [opId.Value] : [];
                }
            case "COL":
                {
                    var draft = await db.MerchantAccountCollectionDrafts.AsNoTracking()
                        .Where(value => value.Id == resolved.Id)
                        .Select(value => new { value.SourceOperationId, value.AllocationsJson })
                        .FirstOrDefaultAsync(cancellationToken);
                    if (draft is null) return [];

                    var opIds = new HashSet<Guid>();
                    if (draft.SourceOperationId.HasValue) opIds.Add(draft.SourceOperationId.Value);

                    var entryIds = await db.MerchantAccountEntries.AsNoTracking()
                        .Where(value => value.SourceType == "PaymentCollection" && value.EntryType == "Collection" && value.SourceId == resolved.Id)
                        .Select(value => value.Id)
                        .ToArrayAsync(cancellationToken);
                    if (entryIds.Length > 0)
                    {
                        var postedOpIds = await db.EffectiveCreditAllocations().AsNoTracking()
                            .Where(value => entryIds.Contains(value.EntryId) && value.Obligation.OperationId.HasValue)
                            .Select(value => value.Obligation.OperationId!.Value)
                            .ToListAsync(cancellationToken);
                        foreach (var id in postedOpIds) opIds.Add(id);
                    }

                    if (!string.IsNullOrWhiteSpace(draft.AllocationsJson))
                    {
                        try
                        {
                            var pendingAllocations = JsonSerializer.Deserialize<List<MerchantAllocationInput>>(draft.AllocationsJson, AllocationJsonOptions);
                            var obligationIds = pendingAllocations?
                                .Where(item => item.Amount > 0 && item.ObligationId != Guid.Empty)
                                .Select(item => item.ObligationId)
                                .Distinct()
                                .ToArray() ?? [];
                            if (obligationIds.Length > 0)
                            {
                                var draftOpIds = await db.MerchantOperationObligations.AsNoTracking()
                                    .Where(value => obligationIds.Contains(value.Id) && value.OperationId.HasValue)
                                    .Select(value => value.OperationId!.Value)
                                    .ToListAsync(cancellationToken);
                                foreach (var id in draftOpIds) opIds.Add(id);
                            }
                        }
                        catch (JsonException)
                        {
                            // Ignore malformed historical allocation JSON during search lookup.
                        }
                    }

                    return [.. opIds];
                }
            default:
                return [];
        }
    }

    private static async Task<PaymentReferenceResolution?> ResolveInMemoryAsync(PaymentsDbContext db, string trimmed, CancellationToken cancellationToken)
    {
        var upper = trimmed.ToUpperInvariant();
        var matches = new List<PaymentReferenceResolution>();

        void Consider(string kind, Guid id, string? code, params string[] aliases)
        {
            if (string.IsNullOrWhiteSpace(code)) return;
            if (string.Equals(code, trimmed, StringComparison.OrdinalIgnoreCase))
            {
                matches.Add(new PaymentReferenceResolution(kind, id, code, null));
                return;
            }
            foreach (var alias in aliases)
            {
                if (string.Equals(alias, upper, StringComparison.Ordinal))
                {
                    matches.Add(new PaymentReferenceResolution(kind, id, code, alias));
                    return;
                }
            }
        }

        var logs = await db.MainPaymentLogs.AsNoTracking().Select(value => new { value.Id, value.Reference }).ToListAsync(cancellationToken);
        foreach (var log in logs)
        {
            var hex8 = log.Id.ToString("N")[..8].ToUpperInvariant();
            Consider("PAY", log.Id, log.Reference,
                $"PAY-{hex8}",
                DocumentRecordCodes.Create("PAY", log.Id),
                DocumentRecordCodes.Create("CASH", log.Id));
        }

        var drafts = await db.MerchantAccountCollectionDrafts.AsNoTracking().Select(value => new { value.Id, value.Reference }).ToListAsync(cancellationToken);
        foreach (var draft in drafts)
        {
            var hex = draft.Id.ToString("N").ToUpperInvariant();
            Consider("COL", draft.Id, draft.Reference, $"COL-{hex[..8]}", $"COL-{hex[..12]}");
        }

        var subs = await db.InstallmentSubLogs.AsNoTracking().Select(value => new { value.Id, value.Reference }).ToListAsync(cancellationToken);
        foreach (var sub in subs)
        {
            var hex8 = sub.Id.ToString("N")[..8].ToUpperInvariant();
            Consider("SUB", sub.Id, sub.Reference, $"SUB-{hex8}");
        }

        var cashRecords = await db.CashRecords.AsNoTracking().Select(value => new { value.Id, value.PaymentType, value.Reference }).ToListAsync(cancellationToken);
        foreach (var record in cashRecords)
        {
            var kind = record.PaymentType == "CashRefund" ? "REF" : "CASH";
            var hex8 = record.Id.ToString("N")[..8].ToUpperInvariant();
            Consider(kind, record.Id, record.Reference,
                kind == "REF" ? [$"CASH-{hex8}", $"REF-{hex8}"] : [$"CASH-{hex8}"]);
        }

        var adjustments = await db.FinancialAdjustments.AsNoTracking().Select(value => new { value.Id, value.Reference }).ToListAsync(cancellationToken);
        foreach (var adjustment in adjustments)
        {
            var hex8 = adjustment.Id.ToString("N")[..8].ToUpperInvariant();
            Consider("ADJ", adjustment.Id, adjustment.Reference, $"ADJ-{hex8}");
        }

        if (matches.Count == 1) return matches[0];
        if (matches.Count > 1) return null;

        if (TryNormalizeShorthandReference(trimmed, out var canonical)
            && !string.Equals(canonical, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var log in logs)
                if (string.Equals(log.Reference, canonical, StringComparison.OrdinalIgnoreCase))
                    matches.Add(new PaymentReferenceResolution("PAY", log.Id, log.Reference!, null));
            foreach (var draft in drafts)
                if (string.Equals(draft.Reference, canonical, StringComparison.OrdinalIgnoreCase))
                    matches.Add(new PaymentReferenceResolution("COL", draft.Id, draft.Reference!, null));
            foreach (var sub in subs)
                if (string.Equals(sub.Reference, canonical, StringComparison.OrdinalIgnoreCase))
                    matches.Add(new PaymentReferenceResolution("SUB", sub.Id, sub.Reference!, null));
            foreach (var record in cashRecords)
                if (string.Equals(record.Reference, canonical, StringComparison.OrdinalIgnoreCase))
                    matches.Add(new PaymentReferenceResolution(record.PaymentType == "CashRefund" ? "REF" : "CASH", record.Id, record.Reference!, null));
            foreach (var adjustment in adjustments)
                if (string.Equals(adjustment.Reference, canonical, StringComparison.OrdinalIgnoreCase))
                    matches.Add(new PaymentReferenceResolution("ADJ", adjustment.Id, adjustment.Reference!, null));
        }

        return matches.Count == 1 ? matches[0] : null;
    }

    private static string NormalizeKind(string kind) => kind.ToUpperInvariant() switch
    {
        "PAY" or "COL" or "SUB" or "CASH" or "REF" or "ADJ" => kind.ToUpperInvariant(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}

public sealed record PaymentReferenceResolution(string Kind, Guid Id, string Reference, string? MatchedAlias = null);
