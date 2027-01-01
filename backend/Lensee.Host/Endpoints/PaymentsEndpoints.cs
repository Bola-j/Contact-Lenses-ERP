using System.Text.Json;
using System.Linq.Expressions;
using Lensee.Host.Infrastructure;
using Lensee.Modules.CRM.Data;
using Lensee.Modules.Finance.Data;
using Lensee.Modules.Identity.Data;
using Lensee.Modules.Operations.Data;
using Lensee.Modules.Payments.Data;
using Lensee.SharedKernel.Abstractions;
using Lensee.SharedKernel.Data;
using Lensee.SharedKernel.Primitives;
using Lensee.SharedKernel.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Lensee.Host.Endpoints;

public static class PaymentsEndpoints
{
    private const string WholesaleSale = "WholesaleSale";
    private const string RetailSale = "RetailSale";
    private const string Return = "Return";
    private const string Change = "Change";
    private const string Reserve = "Reserve";
    private const string ChangeOut = "ChangeOut";
    private const string ChangeIn = "ChangeIn";
    private const string Completed = "Completed";
    private const string Delivered = "Delivered";
    private const string Confirmed = "Confirmed";
    private const string CashReceived = "CashReceived";
    private const string CashRefund = "CashRefund";
    private const string AdditionalCharge = "AdditionalCharge";
    private const string BalanceReduction = "BalanceReduction";
    private const string Draft = "Draft";
    private const string ConfirmedPayment = "Confirmed";
    private const string Rejected = "Rejected";
    private const string PendingAdmin = "PendingAdmin";
    private const string PendingAccountant = "PendingAccountant";
    private const string PendingAdminReview = "PendingAdminReview";
    private const string PendingApproval = "PendingApproval";
    private const string PaymentCompleted = "Completed";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // Payment eligibility follows the terminal state of each sales workflow.
    // Counter/wholesale sales finish at Completed; delivery-channel retail
    // sales finish at Delivered. Keep the EF-translatable form beside the
    // in-memory helper so every Payments query uses the same contract.
    private static readonly Expression<Func<OperationLog, bool>> FinalizedSaleForPaymentsPredicate = operation =>
        (operation.OperationType == WholesaleSale && operation.Status == Completed) ||
        (operation.OperationType == RetailSale &&
            (operation.Status == Completed ||
             ((operation.SalesChannel == "Online" || operation.SalesChannel == "Shopify") && operation.Status == Delivered)));

    private static readonly HashSet<string> PaymentMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "CashHandToHand",
        "BankTransfer",
        "MerchantAccount",
        "Installment"
    };

    public static RouteGroupBuilder MapPaymentsEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/v1/payments").WithTags("Payments");

        group.MapGet("/", ListPaymentLogsAsync).RequireAuthorization("payments.read");
        group.MapGet("/history", ListPaymentHistoryAsync).RequireAuthorization("payments.read");
        group.MapGet("/references/{reference}", ResolvePaymentReferenceAsync).RequireAuthorization("payments.read");
        group.MapGet("/other-payments", ListPaymentLogsAsync).RequireAuthorization("payments.read");
        group.MapGet("/other-payments/history", ListPaymentHistoryAsync).RequireAuthorization("payments.read");
        group.MapGet("/collection-work", ListCollectionWorkAsync).RequireAuthorization("payments.read");
        group.MapGet("/finance-account-options", ListFinanceAccountOptionsAsync).RequireAuthorization("payments.read");
        group.MapGet("/kpis", GetPaymentKpisAsync).RequireAuthorization("payments.kpis.read");
        group.MapPost("/collections", RecordCollectionAsync).RequireAuthorization("payments.draft");
        group.MapPost("/collections/{id:guid}/submit", SubmitCollectionAsync).RequireAuthorization("payments.draft");
        group.MapPost("/collections/{id:guid}/approve", ApproveCollectionAsync).RequireAuthorization("payments.approve");
        group.MapPost("/collections/{id:guid}/reject", RejectCollectionAsync).RequireAuthorization("payments.approve");
        group.MapPost("/collections/{id:guid}/reassign", ReassignCollectionWorkAsync).RequireAuthorization("payments.write");
        group.MapGet("/collections/resolve", ResolveCollectionIdempotencyAsync).RequireAuthorization("payments.read");
        group.MapGet("/operations/resolve", ResolvePaymentOperationAsync).RequireAuthorization("payments.read");
        group.MapGet("/merchant-accounts", ListMerchantAccountsAsync).RequireAuthorization("payments.read");
        group.MapGet("/merchant-accounts/{merchantId:guid}", GetMerchantAccountAsync).RequireAuthorization("payments.read");
        group.MapGet("/merchant-accounts/{merchantId:guid}/statement", GetMerchantStatementAsync).RequireAuthorization("payments.read");
        group.MapGet("/merchant-accounts/{merchantId:guid}/orders", GetMerchantOrdersAsync).RequireAuthorization("payments.read");
        group.MapGet("/merchant-accounts/{merchantId:guid}/collections/preview", PreviewMerchantCollectionAsync).RequireAuthorization("payments.read");
        group.MapPost("/merchant-accounts/{merchantId:guid}/opening-balances", CreateOpeningBalanceAsync).RequireAuthorization("payments.draft");
        group.MapGet("/merchant-accounts/{merchantId:guid}/opening-balances", ListMerchantOpeningBalancesAsync).RequireAuthorization("payments.read");
        group.MapPost("/opening-balances/{id:guid}/approve", ApproveOpeningBalanceAsync).RequireAuthorization("payments.approve");
        group.MapPost("/opening-balances/{id:guid}/correct", CorrectOpeningBalanceAsync).RequireAuthorization("payments.adjustments.request");
        group.MapPost("/merchant-accounts/{merchantId:guid}/collections", RecordMerchantCollectionAsync).RequireAuthorization("payments.draft");
        group.MapGet("/merchant-account-collections", ListMerchantAccountCollectionDraftsAsync).RequireAuthorization("payments.read");
        group.MapPost("/merchant-account-collections/{id:guid}/approve", ApproveMerchantAccountCollectionAsync).RequireAuthorization("payments.approve");
        group.MapPost("/merchant-account-collections/{id:guid}/reject", RejectMerchantAccountCollectionAsync).RequireAuthorization("payments.approve");
        group.MapPost("/merchant-account-collections/{id:guid}/submit", SubmitMerchantAccountCollectionAsync).RequireAuthorization("payments.draft");
        group.MapGet("/audit", ListPaymentAuditAsync).RequireAuthorization("payments.read");
        group.MapGet("/history-records", ListPaymentHistoryRecordsAsync).RequireAuthorization("payments.read");
        group.MapPost("/merchant-accounts/{merchantId:guid}/refund-requests", RequestMerchantRefundAsync).RequireAuthorization("payments.write");
        group.MapPost("/merchant-accounts/refund-requests/{id:guid}/approve", ApproveMerchantRefundAsync).RequireAuthorization("payments.adjustments.approve");
        group.MapPost("/merchant-accounts/refund-requests/{id:guid}/payout", PayoutMerchantRefundAsync).RequireAuthorization("payments.write");
        group.MapGet("/merchant-account-classification-settings", GetMerchantAccountClassificationSettingsAsync).RequireAuthorization("payments.read");
        group.MapGet("/merchant-accounts/{merchantId:guid}/classification-history", GetMerchantAccountClassificationHistoryAsync).RequireAuthorization("payments.read");
        group.MapPut("/merchant-account-classification-settings", UpdateMerchantAccountClassificationSettingsAsync).RequireAuthorization("settings.write");
        group.MapGet("/{id:guid}", GetPaymentLogAsync).RequireAuthorization("payments.read");
        group.MapGet("/merchants/{merchantId:guid}/balance", GetMerchantBalanceAsync).RequireAuthorization("payments.read");
        group.MapPost("/{id:guid}/assign", AssignPaymentLogAsync).RequireAuthorization("payments.write");
        group.MapPost("/{id:guid}/sub-logs", DraftSubLogAsync).RequireAuthorization("payments.draft");
        group.MapPost("/sub-logs/{id:guid}/approve", ApproveSubLogAsync).RequireAuthorization("payments.approve");
        group.MapPost("/sub-logs/{id:guid}/reject", RejectSubLogAsync).RequireAuthorization("payments.approve");
        group.MapPost("/sub-logs/{id:guid}/submit", SubmitSubLogAsync).RequireAuthorization("payments.draft");
        group.MapPost("/cash-receipts/{id:guid}/approve", ApproveCashReceiptAsync).RequireAuthorization("payments.approve");
        group.MapPost("/cash-receipts/{id:guid}/reject", RejectCashReceiptAsync).RequireAuthorization("payments.approve");
        group.MapPost("/cash-records", CreateCashRecordAsync).RequireAuthorization("payments.draft");
        group.MapGet("/return-entitlements", ListReturnEntitlementsAsync).RequireAuthorization("payments.read");
        group.MapPost("/return-entitlements/{id:guid}/valuations", ValueReturnEntitlementAsync).RequireAuthorization("payments.adjustments.request");
        group.MapPost("/return-entitlements/{id:guid}/reserve", ReserveReturnEntitlementAsync).RequireAuthorization("payments.adjustments.request");
        group.MapPost("/return-entitlements/{id:guid}/settlements", CreateReturnEntitlementSettlementAsync).RequireAuthorization("payments.adjustments.request");
        group.MapPost("/return-entitlements/{id:guid}/gateway-refunds", RecordFailedDeliveryGatewayRefundAsync).RequireAuthorization("payments.adjustments.request");
        group.MapPost("/return-entitlements/{id:guid}/waivers", RequestReturnEntitlementWaiverAsync).RequireAuthorization("payments.adjustments.request");
        group.MapPost("/return-entitlement-waivers/{waiverId:guid}/approve", ApproveReturnEntitlementWaiverAsync).RequireAuthorization("payments.adjustments.request");
        group.MapPost("/return-entitlement-waivers/{waiverId:guid}/reject", RejectReturnEntitlementWaiverAsync).RequireAuthorization("payments.adjustments.request");
        group.MapGet("/adjustments", ListFinancialAdjustmentsAsync).RequireAuthorization("payments.read");
        group.MapPost("/adjustments", CreateFinancialAdjustmentAsync).RequireAuthorization("payments.adjustments.request");
        group.MapPost("/adjustments/{id:guid}/approve", ApproveFinancialAdjustmentAsync).RequireAuthorization("payments.adjustments.approve");
        group.MapPost("/adjustments/{id:guid}/payout", PayoutCashRefundAsync).RequireAuthorization("payments.adjustments.payout");
        group.MapPost("/adjustments/{id:guid}/reject", RejectFinancialAdjustmentAsync).RequireAuthorization("payments.adjustments.approve");

        return group;
    }

    // Payment drafters need an account selector, but not Finance balances or ledger data.
    private static async Task<IResult> ListFinanceAccountOptionsAsync(FinanceDbContext finance, CancellationToken ct)
    {
        var accounts = await finance.FinanceAccounts.AsNoTracking()
            .Where(account => account.IsActive)
            .OrderBy(account => account.Type)
            .ThenBy(account => account.Name)
            .Select(account => new { account.Id, account.Name, account.Type })
            .ToListAsync(ct);
        return Results.Ok(accounts);
    }

    private static async Task<IResult> GetPaymentKpisAsync(
        PaymentsDbContext payments,
        FinanceDbContext finance,
        OperationsDbContext operations,
        MerchantAccountService merchantAccountService,
        CancellationToken ct)
    {
        var logs = await payments.MainPaymentLogs.AsNoTracking()
            .Include(value => value.InstallmentSubLogs)
            .Where(value => !value.IsDeleted)
            .ToListAsync(ct);
        var operationIds = logs.Select(value => value.OperationId).Distinct().ToArray();
        var cashRecords = await payments.CashRecords.AsNoTracking()
            .Where(value => value.OperationId.HasValue && operationIds.Contains(value.OperationId.Value))
            .ToListAsync(ct);
        var logIds = logs.Select(value => value.Id).ToArray();
        var adjustments = await payments.FinancialAdjustments.AsNoTracking()
            .Where(value => value.PaymentLogId.HasValue && logIds.Contains(value.PaymentLogId.Value))
            .ToListAsync(ct);
        var finalizedSales = await operations.OperationLogs.AsNoTracking().Include(value => value.OperationLines)
            .Where(value => !value.IsDeleted)
            .Where(FinalizedSaleForPaymentsPredicate)
            .ToListAsync(ct);
        var confirmedReturns = await operations.OperationLogs.AsNoTracking().Include(value => value.OperationLines)
            .Where(value => !value.IsDeleted && value.OperationType == Return && value.Status == Confirmed)
            .ToListAsync(ct);
        var operationRows = finalizedSales.Concat(confirmedReturns).ToList();
        var merchantIds = await payments.MerchantReceivableAccounts.AsNoTracking().Select(value => value.MerchantId).ToListAsync(ct);
        var accountProjections = (await merchantAccountService.GetSettlementProjectionsAsync(merchantIds, ct)).Values;
        var financeRows = await finance.FinanceLedgerEntries.AsNoTracking()
            .Where(value => value.Status == "Posted")
            .Select(value => new { value.Direction, value.Amount, value.MovementMethod, value.Category, value.SourceType })
            .ToListAsync(ct);
        var creditRows = financeRows.Where(value => value.Direction == FinanceLedgerService.Credit).ToList();
        var saleRows = operationRows.Where(value => value.OperationType is WholesaleSale or RetailSale).ToList();
        var returnRows = operationRows.Where(value => value.OperationType == Return).ToList();
        decimal SourceAmount(OperationLog operation) => operation.OperationLines.Sum(line => line.LineTotal) +
            (operation.OperationType == RetailSale && operation.SalesChannel is ("Online" or "Shopify") ? operation.CodCharge : 0m);
        var totalSales = saleRows.Sum(SourceAmount) - returnRows.Sum(SourceAmount);
        var otherIds = saleRows.Where(value => !value.ClientId.HasValue).Select(value => value.Id).ToHashSet();
        var merchantSales = saleRows.Where(value => value.ClientId.HasValue).Sum(SourceAmount) - returnRows.Where(value => value.ClientId.HasValue).Sum(SourceAmount);
        var otherPaymentsSales = saleRows.Where(value => !value.ClientId.HasValue).Sum(SourceAmount) - returnRows.Where(value => !value.ClientId.HasValue).Sum(SourceAmount);
        var otherLogIds = logs.Where(value => otherIds.Contains(value.OperationId)).Select(value => value.Id).ToHashSet();
        var paymentBalances = logs.Select(log => new
        {
            log.Id,
            log.OperationId,
            Balance = PaymentBalanceCalculator.Calculate(log,
                adjustments.Where(value => value.PaymentLogId == log.Id),
                cashRecords.Where(value => value.OperationId == log.OperationId))
        }).ToList();
        var openingReceivable = await payments.MerchantOpeningBalanceCharges.AsNoTracking()
            .Where(value => value.Status == "Posted")
            .SumAsync(value => (decimal?)value.Amount, ct) ?? 0m;
        var openingRemaining = accountProjections.Sum(value => value.OpeningRemaining);
        var erpMerchantRemaining = accountProjections.Sum(value => value.RemainingByOperation.Values.Sum() + value.AccountOnlyDue);
        var actualPaymentCredits = financeRows.Where(value => value.Direction == FinanceLedgerService.Credit && value.SourceType is "MerchantCollection" or "CashRecord" or "InstallmentSubLog").ToList();
        var cash = actualPaymentCredits.Where(value => value.MovementMethod == "CashHandToHand").Sum(value => value.Amount) - financeRows.Where(value => value.Direction == FinanceLedgerService.Debit && value.Category == "CashRefund" && value.MovementMethod == "CashHandToHand").Sum(value => value.Amount);
        var bank = actualPaymentCredits.Where(value => value.MovementMethod is "CashTransaction" or "BankTransfer").Sum(value => value.Amount) - financeRows.Where(value => value.Direction == FinanceLedgerService.Debit && value.Category == "CashRefund" && value.MovementMethod is "CashTransaction" or "BankTransfer").Sum(value => value.Amount);
        var wallet = actualPaymentCredits.Where(value => value.MovementMethod == "Wallet").Sum(value => value.Amount) - financeRows.Where(value => value.Direction == FinanceLedgerService.Debit && value.Category == "CashRefund" && value.MovementMethod == "Wallet").Sum(value => value.Amount);
        return Results.Ok(new
        {
            totalActivity = new { erpSales = totalSales, merchantSales, otherPaymentsSales, openingReceivable },
            actuallyCollected = new { cash = actualPaymentCredits.Where(value => value.MovementMethod == "CashHandToHand").Sum(value => value.Amount), bank = actualPaymentCredits.Where(value => value.MovementMethod is "CashTransaction" or "BankTransfer").Sum(value => value.Amount), wallet = actualPaymentCredits.Where(value => value.MovementMethod == "Wallet").Sum(value => value.Amount), other = actualPaymentCredits.Where(value => value.MovementMethod is not ("CashHandToHand" or "CashTransaction" or "BankTransfer" or "Wallet")).Sum(value => value.Amount) },
            remaining = new { openingBalance = openingRemaining, erpMerchantObligations = erpMerchantRemaining, otherPayments = paymentBalances.Where(value => otherLogIds.Contains(value.Id)).Sum(value => Math.Max(value.Balance.RemainingAmount - value.Balance.PendingCollections, 0m)) },
            treasury = new { cash, bank, wallet, totalExpectedLiquidFunds = cash + bank + wallet }
        });
    }

    private static string DescribePaymentMethod(string? value) => value switch
    {
        null or "" => "-",
        "CashHandToHand" => "Cash hand to hand",
        "CashTransaction" => "Bank transfer",
        "BankTransfer" => "Bank transfer",
        "Wallet" => "Wallet",
        "MerchantAccount" or "Installment" or "Installlaugment" => "Merchant account",
        _ => value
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

    private static async Task<IResult> ListMerchantAccountsAsync(
        string? search,
        CrmDbContext crmDbContext,
        MerchantAccountService merchantAccountService,
        IClock clock,
        CancellationToken cancellationToken)
    {
        var merchants = await crmDbContext.Merchants.AsNoTracking()
            .Where(value => !value.IsDeleted && (string.IsNullOrWhiteSpace(search) || EF.Functions.ILike(value.BusinessName, $"%{search.Trim()}%")))
            .OrderBy(value => value.BusinessName).ToListAsync(cancellationToken);
        var rows = new List<MerchantAccountListResponse>();
        foreach (var merchant in merchants)
        {
            var snapshot = await merchantAccountService.GetSnapshotAsync(merchant.Id, cancellationToken);
            if (snapshot is null) continue;
            var breakdown = await merchantAccountService.GetFinancialBreakdownAsync(merchant.Id, cancellationToken);
            var classification = await merchantAccountService.GetClassificationAsync(merchant.Id, clock.EgyptNow, cancellationToken);
            var moneyReceived = breakdown?.PaymentsReceived ?? 0m;
            var netCollected = moneyReceived - (breakdown?.CashRefunded ?? 0m);
            rows.Add(new MerchantAccountListResponse(merchant.Id, merchant.BusinessName, snapshot.AmountDue, snapshot.CreditAvailable, snapshot.ReservedRefunds, moneyReceived, netCollected, snapshot.OpenedAt, classification));
        }
        return Results.Ok(rows.OrderByDescending(value => value.AmountDue).ThenBy(value => value.BusinessName));
    }

    private static async Task<IResult> GetMerchantAccountAsync(
    Guid merchantId,
    CrmDbContext crmDbContext,
    MerchantAccountService merchantAccountService,
    ICurrentUser currentUser,
    IClock clock,
    CancellationToken cancellationToken)
    {
        var merchant = await crmDbContext.Merchants
            .AsNoTracking()
            .SingleOrDefaultAsync(
                value => value.Id == merchantId && !value.IsDeleted,
                cancellationToken);

        if (merchant is null)
            return Results.NotFound();

        var snapshot = await merchantAccountService.GetSnapshotAsync(
            merchantId,
            cancellationToken);

        if (snapshot is null)
        {
            await merchantAccountService.GetOrCreateForUpdateAsync(
                merchantId,
                currentUser.UserId ?? Guid.Empty,
                clock.EgyptNow,
                cancellationToken);

            snapshot = await merchantAccountService.GetSnapshotAsync(
                merchantId,
                cancellationToken);
        }

        if (snapshot is null)
            return Results.Problem(
                "Merchant account could not be initialized.",
                statusCode: StatusCodes.Status500InternalServerError);

        var breakdown =
            await merchantAccountService.GetFinancialBreakdownAsync(
                merchantId,
                cancellationToken);

        var classification =
            await merchantAccountService.GetClassificationAsync(
                merchantId,
                clock.EgyptNow,
                cancellationToken);

        var netCollected =
            (breakdown?.PaymentsReceived ?? 0m)
            - (breakdown?.CashRefunded ?? 0m);
        var openingBalance = await merchantAccountService.GetOpeningBalanceSummaryAsync(merchantId, cancellationToken);

        return Results.Ok(new MerchantAccountDetailResponse(
            merchant.Id,
            merchant.BusinessName,
            snapshot,
            breakdown,
            netCollected,
            classification,
            openingBalance,
            new MerchantAccountProfileResponse(
                merchant.ContactPersonName,
                merchant.PhoneNumbers,
                merchant.Email,
                merchant.Address,
                merchant.BusinessType,
                merchant.Status)));
    }

    private static async Task<IResult> ListMerchantOpeningBalancesAsync(Guid merchantId, PaymentsDbContext paymentsDbContext, CancellationToken cancellationToken)
    {
        var charges = await paymentsDbContext.MerchantOpeningBalanceCharges.AsNoTracking()
            .Where(value => value.MerchantId == merchantId)
            .OrderBy(value => value.CreatedAt).ToListAsync(cancellationToken);
        return Results.Ok(charges.Select(ToOpeningBalanceResponse));
    }

    private static async Task<IResult> CreateOpeningBalanceAsync(
        Guid merchantId,
        OpeningBalanceRequest request,
        CrmDbContext crmDbContext,
        PaymentsDbContext paymentsDbContext,
        PaymentIdempotencyService paymentIdempotencyService,
        ICurrentUser currentUser,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey,
            $"POST /api/v1/payments/merchant-accounts/{merchantId}/opening-balances", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (request.Amount <= 0)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.Amount)] = ["Opening balance amount must be greater than zero."]
            }));
        }

        var merchant = await crmDbContext.Merchants.AsNoTracking()
            .SingleOrDefaultAsync(value => value.Id == merchantId && !value.IsDeleted && value.Status == "Active", cancellationToken);
        if (merchant is null) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.NotFound());

        // One historical root per merchant. Replacements are created only by the
        // correction workflow, which preserves allocations and the statement.
        if (paymentsDbContext.Database.IsNpgsql())
        {
            var lockKey = $"merchant-opening:{merchantId}";
            await paymentsDbContext.Database.ExecuteSqlInterpolatedAsync($"select pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);
        }
        if (await paymentsDbContext.MerchantOpeningBalanceCharges.AnyAsync(value => value.MerchantId == merchantId &&
                value.ReversesChargeId == null && value.Status != "Rejected", cancellationToken))
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "merchant-opening-already-exists" }));

        var now = clock.EgyptNow;
        var charge = new MerchantOpeningBalanceCharge
        {
            Id = Guid.NewGuid(),
            MerchantId = merchantId,
            Amount = request.Amount,
            AsOfDate = request.AsOfDate,
            Description = request.Description?.Trim() ?? string.Empty,
            Status = request.SubmitForReview ? "PendingReview" : "Draft",
            CreatedBy = currentUser.UserId ?? Guid.Empty,
            CreatedAt = now,
            CorrelationId = Guid.NewGuid().ToString("N")
        };
        paymentsDbContext.MerchantOpeningBalanceCharges.Add(charge);
        return await paymentIdempotencyService.CompleteAsync(idempotency, ToOpeningBalanceResponse(charge), StatusCodes.Status201Created, cancellationToken);
    }

    private static async Task<IResult> ApproveOpeningBalanceAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        MerchantAccountService merchantAccountService,
        PaymentIdempotencyService paymentIdempotencyService,
        ICurrentUser currentUser,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey,
            $"POST /api/v1/payments/opening-balances/{id}/approve", new { id }, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        var charge = await paymentsDbContext.MerchantOpeningBalanceCharges
            .SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (charge is null) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.NotFound());
        if (charge.Status != "PendingReview") return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new ProblemDetails { Title = "Opening balance is not awaiting approval." }));

        await merchantAccountService.PostOpeningBalanceAsync(charge, currentUser.UserId ?? Guid.Empty, clock.EgyptNow, cancellationToken);
        return await paymentIdempotencyService.CompleteAsync(idempotency, ToOpeningBalanceResponse(charge), StatusCodes.Status200OK, cancellationToken);
    }

    private static async Task<IResult> CorrectOpeningBalanceAsync(
        Guid id,
        OpeningBalanceCorrectionRequest request,
        PaymentsDbContext paymentsDbContext,
        MerchantAccountService merchantAccountService,
        PaymentIdempotencyService paymentIdempotencyService,
        ICurrentUser currentUser,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(
            idempotencyKey,
            $"POST /api/v1/payments/opening-balances/{id}/correct",
            request,
            cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        var original = await paymentsDbContext.MerchantOpeningBalanceCharges.SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (original is null) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.NotFound());
        if (request.Amount <= 0 || string.IsNullOrWhiteSpace(request.Description))
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]>
            {
                [nameof(request.Amount)] = request.Amount <= 0 ? ["Corrected opening balance amount must be greater than zero."] : [],
                [nameof(request.Description)] = string.IsNullOrWhiteSpace(request.Description) ? ["A correction description is required."] : []
            }));
        try
        {
            var replacement = await merchantAccountService.CorrectOpeningBalanceAsync(original, request.Amount, request.AsOfDate, request.Description.Trim(), currentUser.UserId ?? Guid.Empty, clock.EgyptNow, cancellationToken);
            return await paymentIdempotencyService.CompleteAsync(idempotency, ToOpeningBalanceResponse(replacement), StatusCodes.Status200OK, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { ["openingBalance"] = ["The merchant opening balance correction is not valid."] }));
        }
    }

    private static OpeningBalanceResponse ToOpeningBalanceResponse(MerchantOpeningBalanceCharge charge) =>
        new(charge.Id, charge.MerchantId, charge.Amount, charge.AsOfDate, charge.Description, charge.Status, charge.CreatedBy,
            charge.CreatedAt, charge.ReviewedBy, charge.ReviewedAt, charge.PostedEntryId, charge.CorrelationId,
            charge.ReversesChargeId, charge.ReplacedByChargeId, charge.ReviewReason);

    private static async Task<IResult> GetMerchantStatementAsync(
        Guid merchantId,
        int? take,
        DateTime? from,
        DateTime? to,
        bool? includeSummary,
        MerchantAccountService merchantAccountService,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        IClock clock,
        CancellationToken cancellationToken)
    {
        if (!from.HasValue && !to.HasValue)
        {
            var today = clock.EgyptNow.Date;
            from = new DateTime(today.Year, today.Month, 1);
            to = from.Value.AddMonths(1).AddDays(-1);
        }
        var statement = await merchantAccountService.GetStatementAsync(merchantId, take ?? 200, cancellationToken, from, to);
        var operationIds = statement.Where(value => value.OperationId.HasValue).Select(value => value.OperationId!.Value).Distinct().ToArray();
        var paymentIds = statement.Where(value => value.PaymentId.HasValue).Select(value => value.PaymentId!.Value).Distinct().ToArray();
        var referenceRecordIds = statement.Select(value => value.SourceId)
            .Concat(paymentIds)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToArray();
        var actorIds = statement.Select(value => value.PostedBy).Where(value => value != Guid.Empty).Distinct().ToArray();
        var operationReferences = operationIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(value => operationIds.Contains(value.Id))
                .ToDictionaryAsync(value => value.Id, value => value.OperationNumber, cancellationToken);
        var paymentReferences = await PaymentReferenceService.GetReferencesByRecordIdsAsync(paymentsDbContext, referenceRecordIds, cancellationToken);
        var actorNames = actorIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await identityDbContext.Users.AsNoTracking()
                .Where(value => actorIds.Contains(value.Id))
                .ToDictionaryAsync(value => value.Id, value => string.IsNullOrWhiteSpace(value.FullName) ? value.Username : value.FullName, cancellationToken);

        var displayRows = statement.Select(row =>
        {
            var references = new List<string>(2);
            if (row.OperationId is { } operationId && operationReferences.TryGetValue(operationId, out var operationNumber)) references.Add(operationNumber);
            string? paymentReference = null;
            if (paymentReferences.TryGetValue(row.SourceId, out var sourceCanonicalRef))
            {
                paymentReference = sourceCanonicalRef;
            }
            else if (row.PaymentId is { } paymentId && paymentReferences.TryGetValue(paymentId, out var logCanonicalRef))
            {
                paymentReference = logCanonicalRef;
            }
            if (!string.IsNullOrWhiteSpace(paymentReference)) references.Add(paymentReference);
            var sourceReference = references.Count > 0
                ? string.Join(" · ", references)
                : row.EntryType == "Collection" ? "Account collection" : "Related account activity";
            var externalReference = PaymentReferenceService.FormatExternalTransactionReference(row.PaymentMethod, row.TransactionReference);

            return new MerchantStatementDisplayRow(
                row.Id, row.Sequence, row.PostedAt, row.EntryType, DescribeMerchantEntry(row.EntryType),
                row.OperationId, row.PaymentId, sourceReference,
                row.DebitAmount, row.CreditAmount, row.RunningBalance,
                row.PaymentMethod, DescribeMovementMethod(row.PaymentMethod), externalReference, row.Status,
                row.Notes, actorNames.GetValueOrDefault(row.PostedBy, "Historical record"), paymentReference);
        }).ToList();
        if (includeSummary != true) return Results.Ok(displayRows);
        var opening = await merchantAccountService.GetOpeningBalanceAsync(merchantId, from, cancellationToken);
        var closing = await merchantAccountService.GetClosingBalanceAsync(merchantId, to, cancellationToken);
        return Results.Ok(new { items = displayRows, openingBalance = opening, closingBalance = closing, from, to });
    }

    private static async Task<IResult> GetMerchantOrdersAsync(
        Guid merchantId,
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        MerchantAccountService merchantAccountService,
        CancellationToken cancellationToken)
    {
        var operations = await operationsDbContext.OperationLogs.AsNoTracking()
            .Where(value => value.ClientId == merchantId && !value.IsDeleted)
            .OrderByDescending(value => value.CreatedAt)
            .Take(200)
            .Select(value => new
            {
                value.Id,
                value.OperationNumber,
                value.OperationType,
                value.Status,
                Date = value.ConfirmedAt ?? value.CreatedAt,
                Lines = value.OperationLines.Select(line => new MerchantOrderLineResponse(line.ProductNameSnapshot, line.SkuCodeSnapshot, line.Quantity)).ToList()
            })
            .ToListAsync(cancellationToken);

        if (operations.Count == 0) return Results.Ok(Array.Empty<MerchantOrderResponse>());

        var operationIds = operations.Select(value => value.Id).ToArray();
        var entries = await paymentsDbContext.MerchantAccountEntries.AsNoTracking()
            .Where(value => value.OperationId.HasValue && operationIds.Contains(value.OperationId.Value) && value.Status == "Posted")
            .Select(value => new { value.OperationId, value.EntryType, value.DebitAmount, value.CreditAmount })
            .ToListAsync(cancellationToken);
        var projection = await merchantAccountService.GetSettlementProjectionAsync(merchantId, cancellationToken);

        var result = operations.Select(operation =>
        {
            var related = entries.Where(value => value.OperationId == operation.Id).ToList();
            var saleTotal = related.Where(value => value.EntryType == "SaleCharge").Sum(value => value.DebitAmount);
            var acceptedReturns = related.Where(value => value.EntryType is "ReturnCredit" or "ExchangeCredit").Sum(value => value.CreditAmount);
            var additionalCharges = related.Where(value => value.EntryType is "ExchangeSurcharge" or "AdditionalCharge").Sum(value => value.DebitAmount);
            var amountReductions = related.Where(value => value.EntryType == "BalanceReduction").Sum(value => value.CreditAmount);
            var refunds = related.Where(value => value.EntryType == "RefundPayout").Sum(value => value.DebitAmount);
            // This is the current account settlement attributed to the sale by
            // opening-first FIFO, regardless of the originating collection link.
            var liability = projection?.SettlementLiabilityByOperation.GetValueOrDefault(operation.Id) ?? saleTotal + additionalCharges;
            var remaining = projection?.RemainingByOperation.GetValueOrDefault(operation.Id) ?? saleTotal + additionalCharges;
            var collectionsAllocated = Math.Max(liability - remaining, 0m);
            return new MerchantOrderResponse(operation.Id, operation.OperationNumber, operation.OperationType, operation.Status, operation.Date, operation.Lines,
                saleTotal, collectionsAllocated, acceptedReturns, additionalCharges, amountReductions, refunds, remaining);
        }).ToList();
        return Results.Ok(result);
    }

    private static async Task<IResult> PreviewMerchantCollectionAsync(Guid merchantId, decimal amount, MerchantAccountService merchantAccountService, CancellationToken cancellationToken)
    {
        if (amount <= 0) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(amount)] = ["Amount must be greater than zero."] });
        return Results.Ok(await merchantAccountService.PreviewAllocationsAsync(merchantId, amount, cancellationToken));
    }

    private static async Task<IResult> ResolveCollectionIdempotencyAsync(
        Guid key,
        PaymentsDbContext paymentsDbContext,
        CancellationToken cancellationToken)
    {
        if (key == Guid.Empty) return Results.BadRequest(new { detail = "A valid collection idempotency key is required." });
        var record = await paymentsDbContext.PaymentIdempotencyKeys.AsNoTracking()
            .Where(value => value.Key == key && value.Status == "Completed" && value.ResponseBody != null)
            .OrderByDescending(value => value.LastSeenAt)
            .FirstOrDefaultAsync(cancellationToken);
        if (record?.ResponseBody is null) return Results.NotFound();
        using var document = JsonDocument.Parse(record.ResponseBody);
        return Results.Json(document.RootElement.Clone(), statusCode: record.ResponseStatusCode ?? StatusCodes.Status200OK);
    }

    private static async Task<IResult> RecordMerchantCollectionAsync(
        Guid merchantId,
        MerchantCollectionRequest request,
        CrmDbContext crmDbContext,
        FinanceDbContext financeDbContext,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        MerchantAccountService merchantAccountService,
        PaymentIdempotencyService paymentIdempotencyService,
        ICurrentUser currentUser,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/merchant-accounts/{merchantId}/collections", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (!await crmDbContext.Merchants.AsNoTracking().AnyAsync(value => value.Id == merchantId && !value.IsDeleted, cancellationToken))
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.NotFound());
        if (request.SourceOperationId is { } sourceOperationId)
        {
            var sourceOperation = await operationsDbContext.OperationLogs.AsNoTracking()
                .Include(value => value.OperationLines)
                .FirstOrDefaultAsync(value => value.Id == sourceOperationId && value.ClientId == merchantId && !value.IsDeleted, cancellationToken);
            if (sourceOperation is null)
                return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.SourceOperationId)] = ["The source operation does not belong to the selected merchant."] }));
            if (!IsPaymentEligible(sourceOperation))
                return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.SourceOperationId)] = ["The source operation is not a completed payable sale or confirmed payable change."] }));
        }
        if (request.Amount <= 0) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["Amount must be greater than zero."] });
        var method = NormalizeMovementMethod(request.PaymentMethod);
        if (method is null) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.PaymentMethod)] = ["Payment method must be CashHandToHand, BankTransfer, or Wallet."] });
        if (MerchantAccountService.RequiresTransactionReference(method) && string.IsNullOrWhiteSpace(request.TransactionReference))
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransactionReference)] = ["An electronic payment requires a transaction reference."] });
        var accountError = await ValidateReceivingAccountAsync(financeDbContext, request.FinanceAccountId, method, cancellationToken);
        if (accountError is not null) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.FinanceAccountId)] = [accountError] });
        try
        {
            var now = clock.EgyptNow;
            var actorId = currentUser.UserId ?? Guid.Empty;
            var assignedTo = await SelectLeastLoadedAccountantAsync(identityDbContext, paymentsDbContext, cancellationToken);
            MerchantAccountCollectionDraft? draft = null;
            await MerchantCollectionWorkspacePersistence.RunAsync(paymentsDbContext, async () =>
            {
                var account = await merchantAccountService.GetOrCreateForUpdateAsync(merchantId, actorId, now, cancellationToken);
                draft = new MerchantAccountCollectionDraft
                {
                    Id = Guid.NewGuid(),
                    AccountId = account.Id,
                    Account = account,
                    SourceOperationId = request.SourceOperationId,
                    Amount = request.Amount,
                    PaymentMethod = method,
                    TransactionReference = request.TransactionReference?.Trim(),
                    FinanceAccountId = request.FinanceAccountId,
                    AllocationsJson = request.Allocations is { Count: > 0 } ? JsonSerializer.Serialize(request.Allocations) : null,
                    Notes = request.Notes?.Trim(),
                    Status = request.SubmitForReview ? PendingAdminReview : Draft,
                    DraftedBy = actorId,
                    DraftedAt = now,
                    AssignedTo = assignedTo,
                    AssignedAt = assignedTo.HasValue ? now : null
                };
                paymentsDbContext.MerchantAccountCollectionDrafts.Add(draft);
                AddPaymentWorkflowAudit(paymentsDbContext, request.SubmitForReview ? "MerchantAccountCollectionSubmitted" : "MerchantAccountCollectionDrafted", null, draft.Status, merchantId, null, null, draft.Id, actorId, now, draft.Amount, method, null, httpContext: null, idempotencyKey, new { assignedTo, request.Allocations });
                await MerchantCollectionWorkspacePersistence.SaveAsync(paymentsDbContext, cancellationToken);
            }, cancellationToken);
            return await paymentIdempotencyService.CompleteAsync(idempotency, ToMerchantAccountCollectionDraftResponse(draft!), StatusCodes.Status201Created, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new
            {
                code = "merchant-collection-post-conflict",
                detail = "The collection could not be posted because its account or allocation changed. Refresh the merchant account and review the collection before retrying."
            }));
        }
        catch (DbUpdateConcurrencyException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "merchant-collection-approval-concurrency-conflict", detail = "The collection changed during approval. Refresh and try again." }));
        }
        catch (DbUpdateException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "merchant-collection-approval-save-conflict", detail = "The collection could not be saved." }));
        }
    }

    private static async Task<IResult> ListMerchantAccountCollectionDraftsAsync(
        string? status,
        Guid? merchantId,
        Guid? assignedTo,
        PaymentsDbContext paymentsDbContext,
        IdentityDbContext identityDbContext,
        CancellationToken cancellationToken)
    {
        var query = paymentsDbContext.MerchantAccountCollectionDrafts.AsNoTracking()
            .Include(value => value.Account)
            .AsQueryable();
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(value => value.Status == status.Trim());
        if (merchantId.HasValue) query = query.Where(value => value.Account.MerchantId == merchantId.Value);
        if (assignedTo.HasValue) query = query.Where(value => value.AssignedTo == assignedTo.Value);
        var rows = await query.OrderByDescending(value => value.DraftedAt).Take(200).ToListAsync(cancellationToken);
        var userIds = rows.SelectMany(value => new Guid?[] { value.DraftedBy, value.AssignedTo, value.ConfirmedBy })
            .Where(value => value.HasValue).Select(value => value!.Value).Distinct().ToArray();
        var users = await identityDbContext.Users.AsNoTracking().Where(value => userIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, cancellationToken);
        return Results.Ok(rows.Select(value => ToMerchantAccountCollectionDraftResponse(value, users)));
    }

    private static async Task<IResult> ListCollectionWorkAsync(
        string? scope,
        string? status,
        Guid? merchantId,
        Guid? operationId,
        string? search,
        PaymentsDbContext paymentsDbContext,
        IdentityDbContext identityDbContext,
        OperationsDbContext operationsDbContext,
        CancellationToken cancellationToken)
    {
        var searchTerm = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var resolvedSearch = searchTerm is null
            ? null
            : await PaymentReferenceService.ResolveRecordAsync(paymentsDbContext, searchTerm, cancellationToken);
        var drafts = paymentsDbContext.MerchantAccountCollectionDrafts.AsNoTracking().Include(value => value.Account).AsQueryable();
        if (!string.IsNullOrWhiteSpace(status)) drafts = drafts.Where(value => value.Status == status.Trim());
        if (merchantId.HasValue) drafts = drafts.Where(value => value.Account.MerchantId == merchantId.Value);
        if (operationId.HasValue) drafts = drafts.Where(value => value.SourceOperationId == operationId.Value);
        var draftRows = await drafts.OrderByDescending(value => value.DraftedAt).Take(200).ToListAsync(cancellationToken);
        var draftIds = draftRows.Select(value => value.Id).ToArray();
        var collectionEntryIds = draftIds.Length == 0
            ? new Dictionary<Guid, Guid>()
            : await paymentsDbContext.MerchantAccountEntries.AsNoTracking()
                .Where(value => value.SourceType == "PaymentCollection" && value.EntryType == "Collection" && draftIds.Contains(value.SourceId))
                .ToDictionaryAsync(value => value.SourceId, value => value.Id, cancellationToken);
        var approvalEffects = draftRows.Where(value => !string.IsNullOrWhiteSpace(value.ApprovalFifoEffectJson))
            .ToDictionary(value => value.Id, value => JsonSerializer.Deserialize<List<MerchantAllocationPreview>>(value.ApprovalFifoEffectJson!) ?? []);
        var collectionLedgerEntryIds = collectionEntryIds.Values.ToArray();
        var collectionAllocations = await paymentsDbContext.EffectiveCreditAllocations().AsNoTracking()
            .Where(value => collectionLedgerEntryIds.Contains(value.EntryId))
            .Select(value => new { value.EntryId, value.Obligation.OperationId, value.Amount })
            .ToListAsync(cancellationToken);
        // Include legacy logs whose denormalized MerchantId is empty. Their
        // source operation remains authoritative for workspace scope.
        var allLogs = await paymentsDbContext.MainPaymentLogs.AsNoTracking().Include(value => value.InstallmentSubLogs)
            .Where(value => !value.IsDeleted && (!operationId.HasValue || value.OperationId == operationId.Value))
            .OrderByDescending(value => value.LastModifiedAt).Take(200).ToListAsync(cancellationToken);
        var operationRefs = await LoadPaymentOperationLookupAsync(
            operationsDbContext,
            allLogs.Select(value => value.OperationId)
                .Concat(draftRows.Where(value => value.SourceOperationId.HasValue).Select(value => value.SourceOperationId!.Value))
                .Concat(collectionAllocations.Where(value => value.OperationId.HasValue).Select(value => value.OperationId!.Value))
                .Concat(approvalEffects.Values.SelectMany(value => value).Where(value => value.OperationId.HasValue).Select(value => value.OperationId!.Value)),
            cancellationToken);
        var allocationsByEntry = collectionAllocations
            .GroupBy(value => value.EntryId)
            .ToDictionary(group => group.Key, group => group.Select(value => new
            {
                operationId = value.OperationId,
                operationNumber = value.OperationId is { } operationId ? operationRefs.GetValueOrDefault(operationId)?.OperationNumber : null,
                amount = value.Amount
            }).ToArray());
        var scopedLogs = allLogs.Where(value =>
        {
            var effectiveMerchant = value.MerchantId ?? operationRefs.GetValueOrDefault(value.OperationId)?.MerchantId;
            return string.IsNullOrWhiteSpace(scope)
                || (string.Equals(scope, "MerchantAccount", StringComparison.OrdinalIgnoreCase) && effectiveMerchant.HasValue && (!merchantId.HasValue || effectiveMerchant == merchantId))
                || ((string.Equals(scope, "OtherPayments", StringComparison.OrdinalIgnoreCase) || string.Equals(scope, "DirectOperation", StringComparison.OrdinalIgnoreCase)) && !effectiveMerchant.HasValue);
        }).ToList();
        var directLogsForUsers = scopedLogs
            .Where(value => !(value.MerchantId ?? operationRefs.GetValueOrDefault(value.OperationId)?.MerchantId).HasValue)
            .Select(value => new { value.AssignedTo, value.InitializedBy, value.LastModifiedBy })
            .ToList();
        var userIds = draftRows.SelectMany(value => new Guid?[] { value.DraftedBy, value.AssignedTo, value.ConfirmedBy })
            .Concat(directLogsForUsers.SelectMany(value => new Guid?[] { value.AssignedTo, value.InitializedBy, value.LastModifiedBy }))
            .Where(value => value.HasValue).Select(value => value!.Value).Distinct().ToArray();
        var users = await identityDbContext.Users.AsNoTracking().Where(value => userIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, cancellationToken);
        var result = new List<object>();
        if (string.IsNullOrWhiteSpace(scope) || string.Equals(scope, "MerchantAccount", StringComparison.OrdinalIgnoreCase))
        {
            result.AddRange(draftRows.Select(value => new
            {
                id = value.Id,
                scope = "MerchantAccount",
                reference = value.Reference,
                merchantId = value.Account.MerchantId,
                operationId = value.SourceOperationId,
                operationNumber = value.SourceOperationId is { } sourceId
                    ? operationRefs.GetValueOrDefault(sourceId)?.OperationNumber
                    : null,
                amount = value.Amount,
                movementMethod = value.PaymentMethod,
                status = value.Status,
                transactionReference = PaymentReferenceService.FormatExternalTransactionReference(value.PaymentMethod, value.TransactionReference),
                confirmedBy = value.ConfirmedBy,
                confirmedAt = value.ConfirmedAt,
                rejectionReason = value.RejectionReason,
                notes = value.Notes,
                allocations = value.AllocationsJson,
                allocationDetails = approvalEffects.TryGetValue(value.Id, out var effect)
                    ? effect.Select(allocation => new
                    {
                        operationId = allocation.OperationId,
                        kind = allocation.Kind,
                        operationNumber = allocation.OperationId is { } targetId ? operationRefs.GetValueOrDefault(targetId)?.OperationNumber : null,
                        amount = allocation.Amount
                    }).ToArray()
                    : null,
                permittedActions = CollectionPermittedActions(value.Status),
                assignedTo = value.AssignedTo,
                assignedToName = GetUserDisplayName(value.AssignedTo, users),
                draftedAt = value.DraftedAt,
                source = "Merchant account"
            }));
            result.AddRange(scopedLogs
                .Where(log => (log.MerchantId ?? operationRefs.GetValueOrDefault(log.OperationId)?.MerchantId).HasValue)
                .SelectMany(log => log.InstallmentSubLogs
                    .Where(sub => string.IsNullOrWhiteSpace(status) || sub.SubLogStatus == status.Trim())
                    .Select(sub => new
                    {
                        id = sub.Id,
                        scope = "MerchantAccount",
                        reference = sub.Reference,
                        merchantId = log.MerchantId ?? operationRefs.GetValueOrDefault(log.OperationId)?.MerchantId,
                        operationId = log.OperationId,
                        operationNumber = operationRefs.GetValueOrDefault(log.OperationId)?.OperationNumber,
                        amount = sub.Amount,
                        movementMethod = sub.PaymentMethod,
                        status = sub.SubLogStatus,
                        assignedTo = log.AssignedTo,
                        assignedToName = GetUserDisplayName(log.AssignedTo, users),
                        draftedAt = sub.DraftedAt,
                        transactionReference = PaymentReferenceService.FormatExternalTransactionReference(sub.PaymentMethod, sub.TransactionReference),
                        confirmedBy = sub.ConfirmedBy,
                        confirmedAt = sub.ConfirmedAt,
                        rejectionReason = sub.RejectionReason,
                        notes = sub.Notes,
                        allocations = (string?)null,
                        permittedActions = CollectionPermittedActions(sub.SubLogStatus),
                        source = "Merchant account legacy collection"
                    })));
        }
        if (string.IsNullOrWhiteSpace(scope) || string.Equals(scope, "OtherPayments", StringComparison.OrdinalIgnoreCase) || string.Equals(scope, "DirectOperation", StringComparison.OrdinalIgnoreCase))
        {
            var logs = scopedLogs.Where(log => !(log.MerchantId ?? operationRefs.GetValueOrDefault(log.OperationId)?.MerchantId).HasValue).ToList();
            result.AddRange(logs.SelectMany(log => log.InstallmentSubLogs.Where(sub => string.IsNullOrWhiteSpace(status) || sub.SubLogStatus == status.Trim()).Select(sub => new
            {
                id = sub.Id,
                scope = "OtherPayments",
                reference = sub.Reference,
                merchantId = (Guid?)null,
                operationId = log.OperationId,
                operationNumber = operationRefs.GetValueOrDefault(log.OperationId)?.OperationNumber,
                amount = sub.Amount,
                movementMethod = sub.PaymentMethod,
                status = sub.SubLogStatus,
                assignedTo = log.AssignedTo,
                assignedToName = GetUserDisplayName(log.AssignedTo, users),
                draftedAt = sub.DraftedAt,
                transactionReference = PaymentReferenceService.FormatExternalTransactionReference(sub.PaymentMethod, sub.TransactionReference),
                confirmedBy = sub.ConfirmedBy,
                confirmedAt = sub.ConfirmedAt,
                rejectionReason = sub.RejectionReason,
                notes = sub.Notes,
                allocations = (string?)null,
                permittedActions = CollectionPermittedActions(sub.SubLogStatus),
                source = "Direct operation"
            })));
            var directOperationIds = logs.Select(log => log.OperationId).ToArray();
            var pendingCash = await paymentsDbContext.CashRecords.AsNoTracking()
                .Where(value => value.OperationId.HasValue && (value.Status == PendingAccountant || value.Status == PendingAdminReview) && directOperationIds.Contains(value.OperationId.Value))
                .Where(value => string.IsNullOrWhiteSpace(status) || value.Status == status.Trim())
                .OrderByDescending(value => value.PaymentDate)
                .Take(200)
                .ToListAsync(cancellationToken);
            result.AddRange(pendingCash.Select(record =>
            {
                var log = allLogs.FirstOrDefault(value => value.OperationId == record.OperationId);
                // A cash receipt is its own review item. Its status must win over
                // the parent payment-log status so approval/rejection targets the
                // exact receipt shown in the inbox.
                // Return cash refunds created before the cash-record workflow was
                // exposed in the approval inbox are persisted as PendingAccountant
                // (the live database constraint only permits that pending value).
                // They are nevertheless submitted payout requests: Admin/ERPAdmin
                // can already approve or reject them through the same endpoint.
                // Project that compatibility state as the actionable review state
                // rather than hiding a real reservation behind an accountant-only
                // label.
                var isReturnCashRefund = record.PaymentType == CashRefund && record.ReturnEntitlementId.HasValue;
                var workflowStatus = isReturnCashRefund && record.Status == PendingAccountant
                    ? PendingAdminReview
                    : record.Status;
                return new
                {
                    id = record.Id,
                    paymentLogId = log?.Id,
                    scope = "OtherPayments",
                    reference = record.Reference,
                    merchantId = log?.MerchantId,
                    operationId = record.OperationId,
                    operationNumber = record.OperationId.HasValue ? operationRefs.GetValueOrDefault(record.OperationId.Value)?.OperationNumber : null,
                    amount = record.Amount,
                    movementMethod = record.SubType,
                    transactionReference = PaymentReferenceService.FormatExternalTransactionReference(record.SubType, record.TransactionReference),
                    status = workflowStatus,
                    assignedTo = log?.AssignedTo,
                    assignedToName = GetUserDisplayName(log?.AssignedTo, users),
                    draftedAt = record.PaymentDate,
                    confirmedBy = (Guid?)null,
                    confirmedAt = (DateTime?)null,
                    rejectionReason = (string?)null,
                    notes = record.Notes,
                    allocations = (string?)null,
                    permittedActions = CollectionPermittedActions(workflowStatus),
                    source = isReturnCashRefund ? "Return cash refund" : "Direct operation cash receipt"
                };
            }));
        }
        IEnumerable<object> filteredResult = result;
        if (searchTerm is not null)
        {
            var normalized = searchTerm;
            filteredResult = result.Where(item =>
            {
                var type = item.GetType();
                var itemId = type.GetProperty("id")?.GetValue(item) as Guid?;
                var itemRef = type.GetProperty("reference")?.GetValue(item) as string;
                var itemOp = type.GetProperty("operationNumber")?.GetValue(item) as string;
                var itemExtRef = type.GetProperty("transactionReference")?.GetValue(item) as string;
                return (resolvedSearch is not null && itemId == resolvedSearch.Id)
                    || (!string.IsNullOrWhiteSpace(itemRef) && itemRef.Contains(normalized, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(itemOp) && itemOp.Contains(normalized, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrWhiteSpace(itemExtRef) && itemExtRef.Contains(normalized, StringComparison.OrdinalIgnoreCase));
            });
        }
        return Results.Ok(filteredResult.OrderByDescending(value => value.GetType().GetProperty("draftedAt")?.GetValue(value)));
    }

    private static async Task<IResult> RecordCollectionAsync(
        CollectionWorkspaceRequest request,
        CrmDbContext crmDbContext,
        FinanceDbContext financeDbContext,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        HttpContext httpContext,
        ICurrentUser currentUser,
        MerchantAccountService merchantAccountService,
        IAppEventPublisher eventPublisher,
        PaymentIdempotencyService paymentIdempotencyService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (string.Equals(request.Scope, "MerchantAccount", StringComparison.OrdinalIgnoreCase))
        {
            if (!request.MerchantId.HasValue) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.MerchantId)] = ["MerchantId is required for merchant-account collections."] });
            return await RecordMerchantCollectionAsync(request.MerchantId.Value,
                new MerchantCollectionRequest(request.Amount, request.PaymentMethod, request.TransactionReference, request.Allocations, request.Notes, request.SubmitForReview, request.OperationId, request.FinanceAccountId),
                crmDbContext,
                financeDbContext, paymentsDbContext, operationsDbContext, identityDbContext, merchantAccountService, paymentIdempotencyService, currentUser, clock, idempotencyKey, cancellationToken);
        }
        if (!(string.Equals(request.Scope, "OtherPayments", StringComparison.OrdinalIgnoreCase) || string.Equals(request.Scope, "DirectOperation", StringComparison.OrdinalIgnoreCase)) || !request.OperationId.HasValue)
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Scope)] = ["Scope must be MerchantAccount or OtherPayments."], [nameof(request.OperationId)] = ["OperationId is required for other-payment collections."] });
        if (request.MerchantId.HasValue)
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.MerchantId)] = ["Direct-operation collections cannot include a merchant account. Submit a separate merchant-account collection."] });
        var directOperation = await operationsDbContext.OperationLogs.AsNoTracking()
            .FirstOrDefaultAsync(value => value.Id == request.OperationId.Value && !value.IsDeleted, cancellationToken);
        if (directOperation is null) return Results.NotFound();
        if (directOperation.ClientId.HasValue || directOperation.OperationType != RetailSale || !IsFinalizedSaleForPayments(directOperation))
        {
            if (directOperation.ClientId.HasValue)
                return Results.Conflict(new
                {
                    code = "merchant-account-collection-required",
                    detail = "This operation belongs to a merchant account. Submit a merchant-account collection for the selected operation.",
                    merchantId = directOperation.ClientId,
                    operationId = directOperation.Id
                });
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.OperationId)] = ["Other payments can only be collected against a finalized anonymous retail operation."] });
        }
        var logId = await paymentsDbContext.MainPaymentLogs.AsNoTracking()
            .Where(value => value.OperationId == request.OperationId.Value && !value.MerchantId.HasValue && !value.IsDeleted)
            .Select(value => (Guid?)value.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (!logId.HasValue) return Results.NotFound();
        return await DraftSubLogAsync(logId.Value,
            new PaymentSubLogRequest(request.Amount, request.PaymentMethod, request.DateReceived, request.Notes, request.TransactionReference, request.SubmitForReview, request.FinanceAccountId),
            financeDbContext, paymentsDbContext, operationsDbContext, identityDbContext, sharedDbContext, httpContext, currentUser, merchantAccountService, eventPublisher, paymentIdempotencyService, clock, idempotencyKey, cancellationToken);
    }

    private static async Task<IResult> ReassignCollectionWorkAsync(
        Guid id,
        CollectionReassignmentRequest request,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        HttpContext httpContext,
        ICurrentUser currentUser,
        IAppEventPublisher eventPublisher,
        PaymentIdempotencyService paymentIdempotencyService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (!IsCollectionReviewer(currentUser)) return Results.Forbid();
        var parentLogId = await paymentsDbContext.InstallmentSubLogs.AsNoTracking()
            .Where(value => value.Id == id).Select(value => (Guid?)value.MainLogId).SingleOrDefaultAsync(cancellationToken);
        if (parentLogId.HasValue)
        {
            return await AssignPaymentLogAsync(parentLogId.Value, new AssignPaymentRequest(request.AccountantUserId), paymentsDbContext, operationsDbContext, identityDbContext, sharedDbContext, httpContext, currentUser, eventPublisher, paymentIdempotencyService, clock, idempotencyKey, cancellationToken);
        }
        MerchantAccountCollectionDraft? draft = null;
        Guid? previous = null;
        IResult? failure = null;
        await MerchantCollectionWorkspacePersistence.RunAsync(paymentsDbContext, async () =>
        {
            draft = await LoadMerchantAccountCollectionDraftForUpdateAsync(id, paymentsDbContext, cancellationToken);
            if (draft is null) { failure = Results.NotFound(); return; }
            if (request.AccountantUserId.HasValue && !await identityDbContext.Users.AnyAsync(value => value.Id == request.AccountantUserId.Value && value.IsActive && value.Role == LenseeRoles.Accountant, cancellationToken))
            { failure = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.AccountantUserId)] = ["Assigned user must be an active Accountant."] }); return; }
            previous = draft.AssignedTo;
            draft.AssignedTo = request.AccountantUserId;
            draft.AssignedAt = clock.EgyptNow;
            AddPaymentWorkflowAudit(paymentsDbContext, "CollectionReassigned", draft.Status, draft.Status, draft.Account.MerchantId, null, null, draft.Id, currentUser.UserId ?? Guid.Empty, clock.EgyptNow, draft.Amount, draft.PaymentMethod, request.Reason, null, null, new { previous, draft.AssignedTo });
            await MerchantCollectionWorkspacePersistence.SaveAsync(paymentsDbContext, cancellationToken);
        }, cancellationToken, identityDbContext, sharedDbContext);
        if (failure is not null) return failure;
        if (draft is null) return Results.NotFound();
        return Results.Ok(new { id = draft.Id, previousAssignee = previous, assignedTo = draft.AssignedTo, assignedAt = draft.AssignedAt, status = draft.Status });
    }

    private static async Task<IResult> ApproveCollectionAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        FinanceDbContext financeDbContext,
        MerchantAccountService merchantAccountService,
        FinanceLedgerService financeLedgerService,
        HttpContext httpContext,
        ICurrentUser currentUser,
        IAppEventPublisher eventPublisher,
        PaymentIdempotencyService paymentIdempotencyService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        // Compatibility callers use this route for several payment work items.
        // Resolve the persisted aggregate before dispatching so the generic and
        // typed commands share the same approval transition.
        if (await paymentsDbContext.InstallmentSubLogs.AsNoTracking().AnyAsync(value => value.Id == id, cancellationToken))
        {
            return await ApproveSubLogAsync(id, paymentsDbContext, financeDbContext, operationsDbContext, identityDbContext, sharedDbContext, merchantAccountService, httpContext, currentUser, eventPublisher, paymentIdempotencyService, financeLedgerService, clock, idempotencyKey, cancellationToken);
        }

        if (await paymentsDbContext.CashRecords.AsNoTracking().AnyAsync(value => value.Id == id && (value.PaymentType == CashReceived || value.PaymentType == CashRefund), cancellationToken))
        {
            return await ApproveCashReceiptAsync(id, paymentsDbContext, financeDbContext, operationsDbContext, identityDbContext, sharedDbContext, merchantAccountService, httpContext, currentUser, eventPublisher, paymentIdempotencyService, financeLedgerService, clock, idempotencyKey, cancellationToken, cashRecordId: id);
        }

        if (await paymentsDbContext.MainPaymentLogs.AsNoTracking().AnyAsync(value => value.Id == id && !value.IsDeleted, cancellationToken))
        {
            return await ApproveCashReceiptAsync(id, paymentsDbContext, financeDbContext, operationsDbContext, identityDbContext, sharedDbContext, merchantAccountService, httpContext, currentUser, eventPublisher, paymentIdempotencyService, financeLedgerService, clock, idempotencyKey, cancellationToken);
        }

        return await ApproveMerchantAccountCollectionAsync(id, paymentsDbContext, financeDbContext, merchantAccountService, financeLedgerService, paymentIdempotencyService, currentUser, clock, idempotencyKey, cancellationToken);
    }

    private static async Task<IResult> SubmitCollectionAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        IdentityDbContext identityDbContext,
        ICurrentUser currentUser,
        IClock clock,
        CancellationToken cancellationToken)
    {
        if (await paymentsDbContext.InstallmentSubLogs.AsNoTracking().AnyAsync(value => value.Id == id, cancellationToken))
            return await SubmitSubLogAsync(id, paymentsDbContext, identityDbContext, currentUser, clock, cancellationToken);
        return await SubmitMerchantAccountCollectionAsync(id, paymentsDbContext, identityDbContext, currentUser, clock, cancellationToken);
    }

    private static async Task<IResult> RejectCollectionAsync(
        Guid id,
        RejectionRequest request,
        PaymentsDbContext paymentsDbContext,
        FinanceDbContext financeDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        MerchantAccountService merchantAccountService,
        HttpContext httpContext,
        ICurrentUser currentUser,
        IAppEventPublisher eventPublisher,
        PaymentIdempotencyService paymentIdempotencyService,
        FinanceLedgerService financeLedgerService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        if (await paymentsDbContext.InstallmentSubLogs.AsNoTracking().AnyAsync(value => value.Id == id, cancellationToken))
            return await RejectSubLogAsync(id, request, paymentsDbContext, financeDbContext, operationsDbContext, identityDbContext, sharedDbContext, merchantAccountService, httpContext, currentUser, eventPublisher, paymentIdempotencyService, financeLedgerService, clock, idempotencyKey, cancellationToken);
        if (await paymentsDbContext.CashRecords.AsNoTracking().AnyAsync(value => value.Id == id && (value.PaymentType == CashReceived || value.PaymentType == CashRefund), cancellationToken))
            return await RejectCashReceiptAsync(id, request, paymentsDbContext, paymentIdempotencyService, currentUser, clock, idempotencyKey, cancellationToken, cashRecordId: id);
        if (await paymentsDbContext.MainPaymentLogs.AsNoTracking().AnyAsync(value => value.Id == id && !value.IsDeleted, cancellationToken))
            return await RejectCashReceiptAsync(id, request, paymentsDbContext, paymentIdempotencyService, currentUser, clock, idempotencyKey, cancellationToken);
        return await RejectMerchantAccountCollectionAsync(id, new CollectionRejectionRequest(request.Reason), paymentsDbContext, paymentIdempotencyService, currentUser, clock, idempotencyKey, cancellationToken);
    }

    private static async Task<IResult> SubmitMerchantAccountCollectionAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        IdentityDbContext identityDbContext,
        ICurrentUser currentUser,
        IClock clock,
        CancellationToken cancellationToken)
    {
        MerchantAccountCollectionDraft? draft = null;
        IResult? failure = null;
        await MerchantCollectionWorkspacePersistence.RunAsync(paymentsDbContext, async () =>
        {
            draft = await LoadMerchantAccountCollectionDraftForUpdateAsync(id, paymentsDbContext, cancellationToken);
            if (draft is null) { failure = Results.NotFound(); return; }
            if (draft.Status != Draft) { failure = Results.Conflict(new { code = "transition-conflict", detail = "Only saved drafts can be sent for approval." }); return; }
            if (draft.DraftedBy != currentUser.UserId && LenseeRoles.Normalize(currentUser.Role) is not (LenseeRoles.Admin or LenseeRoles.ERPAdmin)) { failure = Results.Forbid(); return; }

            var now = clock.EgyptNow;
            draft.AssignedTo ??= await SelectLeastLoadedAccountantAsync(identityDbContext, paymentsDbContext, cancellationToken);
            draft.AssignedAt ??= draft.AssignedTo.HasValue ? now : null;
            draft.Status = PendingAdminReview;
            AddPaymentWorkflowAudit(paymentsDbContext, "MerchantAccountCollectionSubmitted", Draft, draft.Status, draft.Account.MerchantId, null, null, draft.Id, currentUser.UserId ?? Guid.Empty, now, draft.Amount, draft.PaymentMethod, null, null, null, null);
            await MerchantCollectionWorkspacePersistence.SaveAsync(paymentsDbContext, cancellationToken);
        }, cancellationToken, identityDbContext);
        return failure ?? Results.Ok(ToMerchantAccountCollectionDraftResponse(draft!));
    }

    private static async Task<IResult> ApproveMerchantAccountCollectionAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        FinanceDbContext financeDbContext,
        MerchantAccountService merchantAccountService,
        FinanceLedgerService financeLedgerService,
        PaymentIdempotencyService paymentIdempotencyService,
        ICurrentUser currentUser,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/merchant-account-collections/{id}/approve", new { id }, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (!IsCollectionReviewer(currentUser)) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Forbid());
        try
        {
            MerchantAccountCollectionDraft? draft = null;
            var now = clock.EgyptNow;
            var actorId = currentUser.UserId ?? Guid.Empty;
            await MerchantCollectionWorkspacePersistence.RunAsync(paymentsDbContext, async () =>
            {
                draft = await LoadMerchantAccountCollectionDraftForUpdateAsync(id, paymentsDbContext, cancellationToken);
                if (draft is null) return;
                if (draft.Status != PendingAdminReview) throw new InvalidOperationException("Only submitted account collections can be approved.");
                var allocations = string.IsNullOrWhiteSpace(draft.AllocationsJson)
                    ? null
                    : JsonSerializer.Deserialize<List<MerchantAllocationInput>>(draft.AllocationsJson);
                if (draft.FinanceAccountId is null)
                    throw new InvalidOperationException("A FinanceAccountId is required before approving a merchant collection.");
                if (paymentsDbContext.Database.IsRelational())
                {
                    await paymentsDbContext.Database.ExecuteSqlInterpolatedAsync($"select 1 from payments.merchant_receivable_accounts where \"Id\" = {draft.AccountId} for update", cancellationToken);
                    await paymentsDbContext.Entry(draft.Account).ReloadAsync(cancellationToken);
                }
                await merchantAccountService.GetOrCreateForUpdateAsync(draft.Account.MerchantId, actorId, now, cancellationToken);
                var approvalEffect = await merchantAccountService.PreviewAllocationsAsync(draft.Account.MerchantId, draft.Amount, cancellationToken);
                draft.ApprovalFifoEffectJson = JsonSerializer.Serialize(approvalEffect);
                await merchantAccountService.PostCollectionAsync(draft.Account.MerchantId, draft.Id, draft.Amount, draft.PaymentMethod, draft.TransactionReference, actorId, now, allocations, draft.Notes, cancellationToken, draft.SourceOperationId);
                await financeLedgerService.PostMovementAsync("MerchantCollection", draft.Id, "MerchantAccount", draft.PaymentMethod, draft.Amount, draft.FinanceAccountId, draft.TransactionReference, "MerchantCollection", FinanceLedgerService.Credit, actorId, DateOnly.FromDateTime(now), idempotencyKey, cancellationToken);
                // A merchant-account collection settles the merchant receivable ledger.
                // It must not mutate the operation's MainPaymentLog: that aggregate is
                // derived from installment sub-logs and its database constraint rejects
                // arbitrary merchant-account allocations. The merchant ledger entry and
                // allocation rows above are the canonical effect of this workflow.
                var previous = draft.Status;
                draft.Status = ConfirmedPayment;
                draft.ConfirmedBy = actorId;
                draft.ConfirmedAt = now;
                AddPaymentWorkflowAudit(paymentsDbContext, "MerchantAccountCollectionApproved", previous, draft.Status, draft.Account.MerchantId, draft.SourceOperationId, null, draft.Id, actorId, now, draft.Amount, draft.PaymentMethod, null, httpContext: null, idempotencyKey, new { draft.SourceOperationId });
                await MerchantCollectionWorkspacePersistence.SaveAsync(paymentsDbContext, cancellationToken);
            }, cancellationToken, financeDbContext);
            if (draft is null) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.NotFound());
            return await paymentIdempotencyService.CompleteAsync(idempotency, ToMerchantAccountCollectionDraftResponse(draft), StatusCodes.Status200OK, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { ["collection"] = [ex.Message] }));
        }
    }

    private static async Task<IResult> RejectMerchantAccountCollectionAsync(
        Guid id,
        CollectionRejectionRequest request,
        PaymentsDbContext paymentsDbContext,
        PaymentIdempotencyService paymentIdempotencyService,
        ICurrentUser currentUser,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/merchant-account-collections/{id}/reject", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (!IsCollectionReviewer(currentUser)) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Forbid());
        if (string.IsNullOrWhiteSpace(request.Reason)) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Reason)] = ["A rejection reason is required."] }));
        MerchantAccountCollectionDraft? draft = null;
        var now = clock.EgyptNow;
        try
        {
            await MerchantCollectionWorkspacePersistence.RunAsync(paymentsDbContext, async () =>
            {
                draft = await LoadMerchantAccountCollectionDraftForUpdateAsync(id, paymentsDbContext, cancellationToken);
                if (draft is null) return;
                if (draft.Status != PendingAdminReview) throw new InvalidOperationException("Only submitted account collections can be rejected.");
                var previous = draft.Status;
                draft.Status = "Rejected";
                draft.RejectionReason = request.Reason.Trim();
                draft.ConfirmedBy = currentUser.UserId;
                draft.ConfirmedAt = now;
                AddPaymentWorkflowAudit(paymentsDbContext, "MerchantAccountCollectionRejected", previous, draft.Status, draft.Account.MerchantId, null, null, draft.Id, currentUser.UserId ?? Guid.Empty, now, draft.Amount, draft.PaymentMethod, draft.RejectionReason, httpContext: null, idempotencyKey, null);
                await MerchantCollectionWorkspacePersistence.SaveAsync(paymentsDbContext, cancellationToken);
            }, cancellationToken);
            if (draft is null) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.NotFound());
            return await paymentIdempotencyService.CompleteAsync(idempotency, ToMerchantAccountCollectionDraftResponse(draft), StatusCodes.Status200OK, cancellationToken);
        }
        catch (InvalidOperationException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { ["collection"] = ["The collection could not be rejected in its current state."] }));
        }
        catch (DbUpdateConcurrencyException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "merchant-collection-rejection-concurrency-conflict", detail = "The collection changed during rejection. Refresh and try again." }));
        }
        catch (DbUpdateException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "merchant-collection-rejection-save-conflict", detail = "The collection rejection could not be saved." }));
        }
    }

    private static async Task<IResult> ListPaymentAuditAsync(
        Guid? merchantId,
        Guid? operationId,
        Guid? paymentLogId,
        Guid? actorId,
        string? action,
        string? status,
        DateTime? from,
        DateTime? to,
        int? page,
        int? pageSize,
        PaymentsDbContext paymentsDbContext,
        CrmDbContext crmDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        CancellationToken cancellationToken)
    {
        var query = paymentsDbContext.PaymentAuditEvents.AsNoTracking().AsQueryable();
        if (merchantId.HasValue) query = query.Where(value => value.MerchantId == merchantId.Value);
        if (operationId.HasValue) query = query.Where(value => value.OperationId == operationId.Value);
        if (paymentLogId.HasValue) query = query.Where(value => value.PaymentLogId == paymentLogId.Value);
        if (actorId.HasValue) query = query.Where(value => value.ActorId == actorId.Value);
        if (!string.IsNullOrWhiteSpace(action)) query = query.Where(value => value.Action == action.Trim());
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(value => value.NewStatus == status.Trim());
        if (from.HasValue) query = query.Where(value => value.OccurredAt >= from.Value);
        if (to.HasValue) query = query.Where(value => value.OccurredAt <= to.Value);
        var safePage = Math.Max(page ?? 1, 1);
        var safePageSize = Math.Clamp(pageSize ?? 50, 1, 200);
        var total = await query.CountAsync(cancellationToken);
        var events = await query.OrderByDescending(value => value.OccurredAt).ThenByDescending(value => value.Id)
            .Skip((safePage - 1) * safePageSize).Take(safePageSize)
            .ToListAsync(cancellationToken);
        var merchantIds = events.Where(value => value.MerchantId.HasValue).Select(value => value.MerchantId!.Value).Distinct().ToArray();
        var operationIds = events.Where(value => value.OperationId.HasValue).Select(value => value.OperationId!.Value).Distinct().ToArray();
        var actorIds = events.Where(value => value.ActorId != Guid.Empty).Select(value => value.ActorId).Distinct().ToArray();
        var draftIds = events.Where(value => value.CollectionDraftId.HasValue).Select(value => value.CollectionDraftId!.Value).Distinct().ToArray();
        var paymentLogIds = events.Where(value => value.PaymentLogId.HasValue).Select(value => value.PaymentLogId!.Value).Distinct().ToArray();
        var merchantNames = merchantIds.Length == 0 ? new Dictionary<Guid, string>() : await crmDbContext.Merchants.AsNoTracking()
            .Where(value => merchantIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, value => value.BusinessName, cancellationToken);
        var operations = operationIds.Length == 0 ? new Dictionary<Guid, PaymentAuditOperationContext>() : await operationsDbContext.OperationLogs.AsNoTracking()
            .Where(value => operationIds.Contains(value.Id)).Select(value => new PaymentAuditOperationContext(value.Id, value.OperationNumber, value.ClientName)).ToDictionaryAsync(value => value.Id, cancellationToken);
        var actors = actorIds.Length == 0 ? new Dictionary<Guid, PaymentAuditActorContext>() : await identityDbContext.Users.AsNoTracking()
            .Where(value => actorIds.Contains(value.Id)).Select(value => new PaymentAuditActorContext(value.Id, string.IsNullOrWhiteSpace(value.FullName) ? value.Username : value.FullName, value.Role)).ToDictionaryAsync(value => value.Id, cancellationToken);
        var drafts = draftIds.Length == 0 ? new Dictionary<Guid, (string Reference, string? ExternalReference)>() : await paymentsDbContext.MerchantAccountCollectionDrafts.AsNoTracking()
            .Where(value => draftIds.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, value => (value.Reference, PaymentReferenceService.FormatExternalTransactionReference(value.PaymentMethod, value.TransactionReference)), cancellationToken);
        var paymentLogRefs = paymentLogIds.Length == 0 ? new Dictionary<Guid, string>() : await paymentsDbContext.MainPaymentLogs.AsNoTracking()
            .Where(value => paymentLogIds.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, value => value.Reference, cancellationToken);
        var items = events.Select(value =>
        {
            var draftInfo = value.CollectionDraftId.HasValue && drafts.TryGetValue(value.CollectionDraftId.Value, out var d) ? d : ((string Reference, string? ExternalReference)?)null;
            return new PaymentAuditEventResponse(
                value.Id, value.Action, value.PreviousStatus, value.NewStatus, value.MerchantId, value.OperationId, value.PaymentLogId, value.CollectionDraftId,
                value.ActorId, value.OccurredAt, value.Amount, value.PaymentMethod, value.Reason, value.CorrelationId, value.IdempotencyKey, value.DataJson,
                merchantNames.GetValueOrDefault(value.MerchantId ?? Guid.Empty), operations.GetValueOrDefault(value.OperationId ?? Guid.Empty)?.OperationNumber,
                operations.GetValueOrDefault(value.OperationId ?? Guid.Empty)?.BuyerName, actors.GetValueOrDefault(value.ActorId)?.Name,
                actors.GetValueOrDefault(value.ActorId)?.Role, draftInfo?.ExternalReference,
                value.MerchantId.HasValue ? "MerchantAccount" : "OtherPayments",
                value.PaymentLogId.HasValue ? paymentLogRefs.GetValueOrDefault(value.PaymentLogId.Value) : null,
                draftInfo?.Reference);
        }).ToList();
        return Results.Ok(new PagedResult<PaymentAuditEventResponse>(items, safePage, safePageSize, total));
    }

    private static async Task<IResult> ListPaymentHistoryRecordsAsync(
        int? page,
        int? pageSize,
        PaymentsDbContext paymentsDbContext,
        CrmDbContext crmDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        MerchantAccountService merchantAccountService,
        CancellationToken cancellationToken)
    {
        var events = await paymentsDbContext.PaymentAuditEvents.AsNoTracking()
            .OrderByDescending(value => value.OccurredAt).ThenByDescending(value => value.Id)
            .ToListAsync(cancellationToken);
        var keyedEvents = events.Select(value => (Event: value, Key: PaymentHistoryRecordKey.Resolve(value))).ToList();
        var keys = keyedEvents.Select(value => value.Key).Distinct().ToArray();

        var mainRecords = await paymentsDbContext.MainPaymentLogs.AsNoTracking().Where(value => !value.IsDeleted)
            .Select(value => new { value.Id, value.OperationId, value.MerchantId, value.Reference, value.Status, value.TotalAmount, value.PaymentMethod, value.LastModifiedAt })
            .ToListAsync(cancellationToken);
        var mainOperationIds = mainRecords.Select(value => value.OperationId).Distinct().ToArray();
        var mainOperations = await operationsDbContext.OperationLogs.AsNoTracking()
            .Where(value => !value.IsDeleted && mainOperationIds.Contains(value.Id))
            .ToDictionaryAsync(value => value.Id, value => new { value.Status, value.ClientId }, cancellationToken);
        var entitlements = await PaymentReadState.LoadEntitlementsAsync(paymentsDbContext, mainOperationIds, cancellationToken);
        var resolvedStatuses = mainRecords.ToDictionary(value => value.Id, value => PaymentReadState.Resolve(
            value.Status, mainOperations.GetValueOrDefault(value.OperationId)?.Status, entitlements.GetValueOrDefault(value.OperationId)));
        var paymentLogIds = keys.Where(value => value.Type == "PaymentLog").Select(value => value.Id).ToArray();
        var subLogIds = keys.Where(value => value.Type == "Installment").Select(value => value.Id).ToArray();
        var cashRecordIds = keys.Where(value => value.Type == "CashRecord").Select(value => value.Id).ToArray();
        var adjustmentIds = keys.Where(value => value.Type == "Adjustment").Select(value => value.Id).ToArray();
        var collectionIds = keys.Where(value => value.Type == "Collection").Select(value => value.Id).ToArray();
        var referenceByKey = new Dictionary<PaymentHistoryRecordKey, string>();
        if (paymentLogIds.Length > 0)
            foreach (var item in await paymentsDbContext.MainPaymentLogs.AsNoTracking().Where(value => paymentLogIds.Contains(value.Id))
                         .Select(value => new { value.Id, value.Reference }).ToListAsync(cancellationToken))
                referenceByKey[new PaymentHistoryRecordKey("PaymentLog", item.Id)] = item.Reference;
        if (subLogIds.Length > 0)
            foreach (var item in await paymentsDbContext.InstallmentSubLogs.AsNoTracking().Where(value => subLogIds.Contains(value.Id))
                         .Select(value => new { value.Id, value.Reference }).ToListAsync(cancellationToken))
                referenceByKey[new PaymentHistoryRecordKey("Installment", item.Id)] = item.Reference;
        if (cashRecordIds.Length > 0)
            foreach (var item in await paymentsDbContext.CashRecords.AsNoTracking().Where(value => cashRecordIds.Contains(value.Id))
                         .Select(value => new { value.Id, value.Reference }).ToListAsync(cancellationToken))
                referenceByKey[new PaymentHistoryRecordKey("CashRecord", item.Id)] = item.Reference;
        if (adjustmentIds.Length > 0)
            foreach (var item in await paymentsDbContext.FinancialAdjustments.AsNoTracking().Where(value => adjustmentIds.Contains(value.Id))
                         .Select(value => new { value.Id, value.Reference }).ToListAsync(cancellationToken))
                referenceByKey[new PaymentHistoryRecordKey("Adjustment", item.Id)] = item.Reference;
        if (collectionIds.Length > 0)
            foreach (var item in await paymentsDbContext.MerchantAccountCollectionDrafts.AsNoTracking().Where(value => collectionIds.Contains(value.Id))
                         .Select(value => new { value.Id, value.Reference }).ToListAsync(cancellationToken))
                referenceByKey[new PaymentHistoryRecordKey("Collection", item.Id)] = item.Reference;

        var merchantIds = events.Where(value => value.MerchantId.HasValue).Select(value => value.MerchantId!.Value).Distinct().ToArray();
        var operationIds = events.Where(value => value.OperationId.HasValue).Select(value => value.OperationId!.Value).Distinct().ToArray();
        var actorIds = events.Where(value => value.ActorId != Guid.Empty).Select(value => value.ActorId).Distinct().ToArray();
        var merchantNames = merchantIds.Length == 0 ? new Dictionary<Guid, string>() : await crmDbContext.Merchants.AsNoTracking()
            .Where(value => merchantIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, value => value.BusinessName, cancellationToken);
        var operations = operationIds.Length == 0 ? new Dictionary<Guid, PaymentAuditOperationContext>() : await operationsDbContext.OperationLogs.AsNoTracking()
            .Where(value => operationIds.Contains(value.Id)).Select(value => new PaymentAuditOperationContext(value.Id, value.OperationNumber, value.ClientName)).ToDictionaryAsync(value => value.Id, cancellationToken);
        var actors = actorIds.Length == 0 ? new Dictionary<Guid, PaymentAuditActorContext>() : await identityDbContext.Users.AsNoTracking()
            .Where(value => actorIds.Contains(value.Id)).Select(value => new PaymentAuditActorContext(value.Id, string.IsNullOrWhiteSpace(value.FullName) ? value.Username : value.FullName, value.Role)).ToDictionaryAsync(value => value.Id, cancellationToken);

        var records = keyedEvents.GroupBy(value => value.Key).Select(group =>
        {
            var ordered = group.OrderByDescending(value => value.Event.OccurredAt).ThenByDescending(value => value.Event.Id).ToArray();
            var latest = ordered[0].Event;
            var context = operations.GetValueOrDefault(latest.OperationId ?? Guid.Empty);
            var recordType = group.Key.Type switch
            {
                "PaymentLog" => "paymentLog",
                "Installment" => "installment",
                "CashRecord" when ordered.Any(value => value.Event.Action.StartsWith("ReturnEntitlementSettlement", StringComparison.Ordinal)) => "returnSettlement",
                "CashRecord" when ordered.Any(value => value.Event.Action.StartsWith("CashRefund", StringComparison.Ordinal)) => "cashRefund",
                "CashRecord" when ordered.Any(value => value.Event.Action.StartsWith("CashReceipt", StringComparison.Ordinal)) => "cashReceipt",
                "CashRecord" => "cashRecord",
                "Adjustment" when ordered.Any(value => value.Event.Action.StartsWith("ReturnEntitlementSettlement", StringComparison.Ordinal)) => "returnSettlement",
                "Adjustment" => "adjustment",
                "Collection" => "collection",
                "ReturnWaiver" => "returnWaiver",
                _ => "paymentActivity"
            };
            var eventRows = ordered.Select(value =>
            {
                var item = value.Event;
                var operation = operations.GetValueOrDefault(item.OperationId ?? Guid.Empty);
                var actor = actors.GetValueOrDefault(item.ActorId);
                return new PaymentHistoryEventResponse(
                    item.Action, item.PreviousStatus, item.NewStatus, item.OccurredAt, item.Amount, item.PaymentMethod, item.Reason,
                    actor?.Name, actor?.Role, merchantNames.GetValueOrDefault(item.MerchantId ?? Guid.Empty), operation?.OperationNumber,
                    operation?.BuyerName, item.MerchantId.HasValue ? "MerchantAccount" : "OtherPayments", item.DataJson);
            }).ToList();
            return new PaymentHistoryRecordResponse(
                recordType,
                referenceByKey.GetValueOrDefault(group.Key) ?? context?.OperationNumber,
                (group.Key.Type == "PaymentLog" ? resolvedStatuses.GetValueOrDefault(group.Key.Id) : null)
                    ?? latest.NewStatus ?? latest.PreviousStatus,
                latest.Amount,
                latest.PaymentMethod,
                latest.OccurredAt,
                merchantNames.GetValueOrDefault(latest.MerchantId ?? Guid.Empty),
                context?.OperationNumber,
                context?.BuyerName,
                eventRows);
        }).OrderByDescending(value => value.LastActivityAt).ThenBy(value => value.RecordReference).ToList();

        // Older and manually migrated payment records may predate the append-only
        // event stream. Keep their current state visible without fabricating audit
        // entries; expanded rows will clearly show that no event trail was stored.
        var includedKeys = keyedEvents.Select(value => value.Key).ToHashSet();
        foreach (var item in mainRecords)
            AddPaymentHistorySnapshot(records, includedKeys, new PaymentHistoryRecordKey("PaymentLog", item.Id), "paymentLog", item.Reference, resolvedStatuses[item.Id] ?? item.Status, item.TotalAmount, item.PaymentMethod, item.LastModifiedAt);

        var installmentRecords = await paymentsDbContext.InstallmentSubLogs.AsNoTracking()
            .Select(value => new { value.Id, value.Reference, value.SubLogStatus, value.Amount, value.PaymentMethod, value.DraftedAt, value.ConfirmedAt })
            .ToListAsync(cancellationToken);
        foreach (var item in installmentRecords)
            AddPaymentHistorySnapshot(records, includedKeys, new PaymentHistoryRecordKey("Installment", item.Id), "installment", item.Reference, item.SubLogStatus, item.Amount, item.PaymentMethod, item.ConfirmedAt ?? item.DraftedAt);

        var cashRecords = await paymentsDbContext.CashRecords.AsNoTracking()
            .Select(value => new { value.Id, value.Reference, value.Status, value.Amount, PaymentMethod = value.SubType, value.PaymentDate, value.ConfirmedAt, value.PaymentType, value.ReturnEntitlementId })
            .ToListAsync(cancellationToken);
        foreach (var item in cashRecords)
            AddPaymentHistorySnapshot(records, includedKeys, new PaymentHistoryRecordKey("CashRecord", item.Id),
                item.ReturnEntitlementId.HasValue ? "returnSettlement" : item.PaymentType == CashRefund ? "cashRefund" : "cashReceipt",
                item.Reference, item.Status, item.Amount, item.PaymentMethod, item.ConfirmedAt ?? item.PaymentDate);

        var adjustmentRecords = await paymentsDbContext.FinancialAdjustments.AsNoTracking()
            .Select(value => new { value.Id, value.Reference, value.Status, value.Amount, value.AdjustmentType, value.CreatedAt, value.ReviewedAt, value.ReturnEntitlementId })
            .ToListAsync(cancellationToken);
        foreach (var item in adjustmentRecords)
            AddPaymentHistorySnapshot(records, includedKeys, new PaymentHistoryRecordKey("Adjustment", item.Id),
                item.ReturnEntitlementId.HasValue ? "returnSettlement" : "adjustment", item.Reference, item.Status, item.Amount, item.AdjustmentType, item.ReviewedAt ?? item.CreatedAt);

        var collectionRecords = await paymentsDbContext.MerchantAccountCollectionDrafts.AsNoTracking()
            .Select(value => new { value.Id, value.Reference, value.Status, value.Amount, value.PaymentMethod, value.DraftedAt, value.AssignedAt, value.ConfirmedAt })
            .ToListAsync(cancellationToken);
        foreach (var item in collectionRecords)
            AddPaymentHistorySnapshot(records, includedKeys, new PaymentHistoryRecordKey("Collection", item.Id), "collection", item.Reference, item.Status, item.Amount, item.PaymentMethod, item.ConfirmedAt ?? item.AssignedAt ?? item.DraftedAt);

        records = records.OrderByDescending(value => value.LastActivityAt).ThenBy(value => value.RecordReference).ToList();

        var safePage = Math.Max(page ?? 1, 1);
        var safePageSize = Math.Clamp(pageSize ?? 50, 1, 200);
        var items = records.Skip((safePage - 1) * safePageSize).Take(safePageSize).ToList();
        var pageReferences = items.Where(value => value.RecordType == "paymentLog").Select(value => value.RecordReference).ToHashSet();
        var merchantLogs = mainRecords.Where(value => !string.IsNullOrWhiteSpace(value.Reference) &&
                pageReferences.Contains(value.Reference) && resolvedStatuses[value.Id] is null)
            .Select(value => new { value.Reference, value.OperationId, value.Status, MerchantId = value.MerchantId ?? mainOperations.GetValueOrDefault(value.OperationId)?.ClientId })
            .Where(value => value.MerchantId.HasValue).ToDictionary(value => value.Reference);
        var merchantProjections = await merchantAccountService.GetSettlementProjectionsAsync(
            merchantLogs.Values.Select(value => value.MerchantId!.Value).Distinct().ToArray(), cancellationToken);
        items = items.Select(value =>
        {
            if (value.RecordType == "paymentLog" && value.RecordReference is { } reference &&
                merchantLogs.TryGetValue(reference, out var log) &&
                merchantProjections.TryGetValue(log.MerchantId!.Value, out var projection) &&
                projection.SettlementLiabilityByOperation.ContainsKey(log.OperationId) &&
                projection.RemainingByOperation.TryGetValue(log.OperationId, out var remaining))
            {
                return value with { MerchantFifoRemaining = remaining, RecordedWorkflowStatus = log.Status };
            }
            return value;
        }).ToList();
        return Results.Ok(new PagedResult<PaymentHistoryRecordResponse>(items, safePage, safePageSize, records.Count));
    }

    private static void AddPaymentHistorySnapshot(
        ICollection<PaymentHistoryRecordResponse> records,
        ISet<PaymentHistoryRecordKey> includedKeys,
        PaymentHistoryRecordKey key,
        string recordType,
        string reference,
        string? status,
        decimal? amount,
        string? paymentMethod,
        DateTime lastActivityAt)
    {
        if (!includedKeys.Add(key)) return;
        records.Add(new PaymentHistoryRecordResponse(recordType, reference, status, amount, paymentMethod, lastActivityAt, null, null, null, []));
    }

    private static async Task<IResult> RequestMerchantRefundAsync(
        Guid merchantId,
        MerchantRefundRequest request,
        PaymentsDbContext paymentsDbContext,
        MerchantAccountService merchantAccountService,
        PaymentIdempotencyService paymentIdempotencyService,
        ICurrentUser currentUser,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/merchant-accounts/{merchantId}/refund-requests", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (request.Amount <= 0) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["Amount must be greater than zero."] });
        var account = await merchantAccountService.GetOrCreateForUpdateAsync(merchantId, currentUser.UserId ?? Guid.Empty, clock.EgyptNow, cancellationToken);
        var snapshot = await merchantAccountService.GetSnapshotAsync(merchantId, cancellationToken);
        if (snapshot is null || request.Amount > snapshot.CreditAvailable) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["Refund amount exceeds available merchant credit."] });
        var reservation = new MerchantRefundReservation { Id = Guid.NewGuid(), AccountId = account.Id, Amount = request.Amount, Status = PendingApproval, CreatedBy = currentUser.UserId ?? Guid.Empty, CreatedAt = clock.EgyptNow, Notes = request.Notes?.Trim() };
        paymentsDbContext.MerchantRefundReservations.Add(reservation);
        await MerchantCollectionWorkspacePersistence.SaveAsync(paymentsDbContext, cancellationToken);
        return await paymentIdempotencyService.CompleteAsync(idempotency, reservation, StatusCodes.Status201Created, cancellationToken);
    }

    private static async Task<IResult> ApproveMerchantRefundAsync(Guid id, PaymentsDbContext paymentsDbContext, MerchantAccountService merchantAccountService, ICurrentUser currentUser, IClock clock, PaymentIdempotencyService paymentIdempotencyService, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/merchant-accounts/refund-requests/{id}/approve", new { id }, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        var reservationAccount = await paymentsDbContext.MerchantRefundReservations.AsNoTracking()
            .Where(value => value.Id == id)
            .Select(value => (Guid?)value.AccountId)
            .SingleOrDefaultAsync(cancellationToken);
        if (!reservationAccount.HasValue) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.NotFound());

        // Use the same lock order as payout: merchant account, then reservation.
        // This serializes approvals and rechecks credit after earlier approvals
        // become visible, preventing several pending requests from reserving the
        // same credit at once.
        var merchantId = await paymentsDbContext.MerchantReceivableAccounts.AsNoTracking()
            .Where(value => value.Id == reservationAccount.Value)
            .Select(value => (Guid?)value.MerchantId)
            .SingleOrDefaultAsync(cancellationToken);
        if (!merchantId.HasValue) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.NotFound());
        await merchantAccountService.GetOrCreateForUpdateAsync(merchantId.Value, currentUser.UserId ?? Guid.Empty, clock.EgyptNow, cancellationToken);

        var reservation = paymentsDbContext.Database.IsRelational()
            ? await paymentsDbContext.MerchantRefundReservations.FromSqlInterpolated($"select * from payments.merchant_refund_reservations where \"Id\" = {id} and account_id = {reservationAccount.Value} for update").SingleOrDefaultAsync(cancellationToken)
            : await paymentsDbContext.MerchantRefundReservations.SingleOrDefaultAsync(value => value.Id == id && value.AccountId == reservationAccount.Value, cancellationToken);
        if (reservation is null) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.NotFound());
        if (reservation.Status != PendingApproval) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "refund-not-pending", detail = "Only pending refund requests can be approved. Refresh the refund work list." }));
        var snapshot = await merchantAccountService.GetSnapshotAsync(merchantId.Value, cancellationToken);
        if (snapshot is null || reservation.Amount > snapshot.CreditAvailable)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new
            {
                code = "refund-credit-no-longer-available",
                detail = "Available merchant credit changed before approval. Review the account balance and adjust or reject this request."
            }));
        }
        reservation.Status = "Approved";
        reservation.ApprovedBy = currentUser.UserId;
        reservation.ApprovedAt = clock.EgyptNow;
        await MerchantCollectionWorkspacePersistence.SaveAsync(paymentsDbContext, cancellationToken);
        return await paymentIdempotencyService.CompleteAsync(idempotency, reservation, StatusCodes.Status200OK, cancellationToken);
    }

    private static async Task<IResult> PayoutMerchantRefundAsync(Guid id, MerchantRefundPayoutRequest request, PaymentsDbContext paymentsDbContext, FinanceDbContext financeDbContext, MerchantAccountService merchantAccountService, FinanceLedgerService financeLedgerService, ICurrentUser currentUser, IClock clock, PaymentIdempotencyService paymentIdempotencyService, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/merchant-accounts/refund-requests/{id}/payout", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        var reservation = await paymentsDbContext.MerchantRefundReservations.AsNoTracking().SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
        if (reservation is null) return Results.NotFound();
        var account = await paymentsDbContext.MerchantReceivableAccounts.AsNoTracking().SingleAsync(value => value.Id == reservation.AccountId, cancellationToken);
        if (request.Amount <= 0m) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["Refund payout amount must be greater than zero."] });
        var method = NormalizeMovementMethod(request.PaymentMethod);
        if (method is null) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.PaymentMethod)] = ["Payment method must be CashHandToHand, BankTransfer, or Wallet."] });
        if (MerchantAccountService.RequiresTransactionReference(method) && string.IsNullOrWhiteSpace(request.TransactionReference)) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransactionReference)] = ["An electronic payment requires a transaction reference."] });
        if (ValidateRefundTransferFee(method, request.TransferFeeAmount) is { } feeError) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransferFeeAmount)] = [feeError] });
        if (request.FinanceAccountId is null) return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.FinanceAccountId)] = ["A FinanceAccountId is required for a refund payout."] });
        try
        {
            var payoutId = Guid.TryParse(idempotencyKey, out var parsedPayoutId) && parsedPayoutId != Guid.Empty ? parsedPayoutId : throw new InvalidOperationException("A valid UUID Idempotency-Key is required for a refund payout.");
            MerchantAccountEntry? entry = null;
            await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
            {
                entry = await merchantAccountService.PostRefundPayoutAsync(account.MerchantId, id, payoutId, request.Amount, method, request.TransactionReference?.Trim(), currentUser.UserId ?? Guid.Empty, clock.EgyptNow, request.Notes, cancellationToken);
                await financeLedgerService.PostMovementAsync("RefundPayout", payoutId, "MerchantAccount", method, request.Amount, request.FinanceAccountId, request.TransactionReference, "RefundPayout", FinanceLedgerService.Debit, currentUser.UserId ?? Guid.Empty, DateOnly.FromDateTime(clock.EgyptNow), idempotencyKey, cancellationToken);
                if (request.TransferFeeAmount > 0m)
                    await financeLedgerService.PostMovementAsync("RefundTransferFee", payoutId, "CompanyCost", method, request.TransferFeeAmount.Value, request.FinanceAccountId, null, "TransferFee", FinanceLedgerService.Debit, currentUser.UserId ?? Guid.Empty, DateOnly.FromDateTime(clock.EgyptNow), idempotencyKey, cancellationToken);
            }, cancellationToken, financeDbContext);
            return await paymentIdempotencyService.CompleteAsync(idempotency, entry!, StatusCodes.Status200OK, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "refund-payout-concurrency-conflict", detail = "The refund reservation or merchant account changed during payout. Retry with a new request." }));
        }
        catch (DbUpdateException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "refund-payout-save-conflict", detail = "The refund payout could not be saved." }));
        }
        catch (InvalidOperationException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { ["refund"] = ["The refund could not be recorded in its current state."] }));
        }
    }

    private static async Task<IResult> GetMerchantAccountClassificationSettingsAsync(MerchantAccountService merchantAccountService, CancellationToken cancellationToken) =>
        Results.Ok(await merchantAccountService.GetClassificationSettingsAsync(cancellationToken));

    private static async Task<IResult> GetMerchantAccountClassificationHistoryAsync(Guid merchantId, MerchantAccountService merchantAccountService, CancellationToken cancellationToken) =>
        Results.Ok(await merchantAccountService.GetClassificationHistoryAsync(merchantId, cancellationToken));

    private static async Task<IResult> UpdateMerchantAccountClassificationSettingsAsync(MerchantAccountClassificationSettings request, SharedDbContext sharedDbContext, IClock clock, IAuditLogWriter auditLogWriter, CancellationToken cancellationToken)
    {
        if (!request.IsValid) return Results.ValidationProblem(new Dictionary<string, string[]> { ["settings"] = ["Classification weights, thresholds, and grade bands are invalid."] });
        var setting = await sharedDbContext.SystemSettings.SingleOrDefaultAsync(value => value.Key == MerchantAccountClassificationSettings.SettingKey, cancellationToken);
        if (setting is null)
        {
            setting = new SystemSetting { Key = MerchantAccountClassificationSettings.SettingKey, Description = "Merchant receivable account classification settings." };
            sharedDbContext.SystemSettings.Add(setting);
        }
        setting.Value = JsonSerializer.Serialize(request);
        setting.UpdatedAt = clock.EgyptNow;
        await MerchantCollectionWorkspacePersistence.SaveAsync(sharedDbContext, cancellationToken);
        await auditLogWriter.WriteAsync("SystemSetting", Guid.Empty, "Updated", new
        {
            Summary = "Updated merchant classification settings.",
            RecordName = "Merchant classification settings",
            Changes = new[] { new { Field = "Setting Key", Before = (string?)null, After = MerchantAccountClassificationSettings.SettingKey } }
        }, cancellationToken: cancellationToken);
        return Results.Ok(request);
    }

    private static async Task<IResult> ListPaymentLogsAsync(
        string? scope,
        HttpContext httpContext,
        string? status,
        Guid? merchantId,
        Guid? operationId,
        bool? openOnly,
        int? page,
        int? pageSize,
        string? search,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        CrmDbContext crmDbContext,
        IdentityDbContext identityDbContext,
        MerchantAccountService merchantAccountService,
        CancellationToken cancellationToken)
    {
        scope ??= httpContext.Request.Path.Value?.Contains("/other-payments", StringComparison.OrdinalIgnoreCase) == true
            ? "OtherPayments"
            : null;
        var isOtherPaymentsOnly = string.Equals(scope, "OtherPayments", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(scope, "DirectOperation", StringComparison.OrdinalIgnoreCase);
        var includeMerchantCollections = !isOtherPaymentsOnly;
        var request = new PageRequest(page ?? 1, pageSize ?? 25);
        var term = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var lower = term?.ToLowerInvariant();
        var resolved = term is null ? null : await PaymentReferenceService.ResolveRecordAsync(paymentsDbContext, term, cancellationToken);
        Guid[] matchedOpIdsForSearch = [];
        if (lower is not null)
        {
            var matchedOpIds = await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(op => !op.IsDeleted && op.OperationNumber.ToLower().Contains(lower))
                .Select(op => op.Id)
                .ToListAsync(cancellationToken);
            var cashOpIds = await paymentsDbContext.CashRecords.AsNoTracking()
                .Where(c => c.OperationId.HasValue && (c.Reference.ToLower().Contains(lower) || (c.TransactionReference != null && c.TransactionReference.ToLower().Contains(lower))))
                .Select(c => c.OperationId!.Value)
                .ToListAsync(cancellationToken);
            matchedOpIds.AddRange(cashOpIds);
            if (resolved is not null)
            {
                matchedOpIds.AddRange(await PaymentReferenceService.GetLinkedOperationIdsAsync(paymentsDbContext, resolved, cancellationToken));
            }
            matchedOpIdsForSearch = matchedOpIds.Distinct().ToArray();
        }

        // Model A: MainPaymentLogs in active listings are strictly OtherPayments (MerchantId == null).
        var otherLogs = new List<MainPaymentLog>();
        if (!merchantId.HasValue)
        {
            var query = paymentsDbContext.MainPaymentLogs
                .Include(log => log.InstallmentSubLogs)
                .Where(log => !log.IsDeleted && log.MerchantId == null)
                .AsQueryable();

            if (lower is not null)
            {
                var resolvedId = resolved?.Id;
                query = query.Where(log =>
                    (resolvedId.HasValue && log.Id == resolvedId.Value) ||
                    log.Reference.ToLower().Contains(lower) ||
                    matchedOpIdsForSearch.Contains(log.OperationId) ||
                    log.InstallmentSubLogs.Any(sub =>
                        sub.Reference.ToLower().Contains(lower) ||
                        (sub.TransactionReference != null && sub.TransactionReference.ToLower().Contains(lower))));
            }
            if (!string.IsNullOrWhiteSpace(status))
            {
                query = query.Where(log => log.Status == status.Trim());
            }
            if (openOnly == true)
            {
                query = query.Where(log => log.Status != PaymentCompleted && log.Status != Rejected);
            }
            if (operationId.HasValue)
            {
                query = query.Where(log => log.OperationId == operationId.Value);
            }
            if (isOtherPaymentsOnly)
            {
                var candidateOperationIds = await query.Select(log => log.OperationId).Distinct().ToArrayAsync(cancellationToken);
                var directOperationIds = candidateOperationIds.Length == 0
                    ? []
                    : await operationsDbContext.OperationLogs.AsNoTracking()
                        .Where(operation => !operation.IsDeleted && !operation.ClientId.HasValue && operation.OperationType == RetailSale && candidateOperationIds.Contains(operation.Id))
                        .Where(FinalizedSaleForPaymentsPredicate)
                        .Select(operation => operation.Id)
                        .ToArrayAsync(cancellationToken);
                query = query.Where(log => directOperationIds.Contains(log.OperationId));
            }

            otherLogs = await query.OrderByDescending(log => log.LastModifiedAt).ToListAsync(cancellationToken);
        }

        var merchantDrafts = new List<MerchantAccountCollectionDraft>();
        if (includeMerchantCollections)
        {
            var draftQuery = paymentsDbContext.MerchantAccountCollectionDrafts.AsNoTracking()
                .Include(draft => draft.Account)
                .AsQueryable();
            if (merchantId.HasValue)
            {
                draftQuery = draftQuery.Where(draft => draft.Account.MerchantId == merchantId.Value);
            }
            if (operationId.HasValue)
            {
                draftQuery = draftQuery.Where(draft => draft.SourceOperationId == operationId.Value);
            }
            if (!string.IsNullOrWhiteSpace(status))
            {
                draftQuery = draftQuery.Where(draft => draft.Status == status.Trim());
            }
            if (openOnly == true)
            {
                draftQuery = draftQuery.Where(draft => draft.Status == "Draft" || draft.Status == PendingAdminReview);
            }
            if (lower is not null)
            {
                var resolvedId = resolved?.Id;
                draftQuery = draftQuery.Where(draft =>
                    (resolvedId.HasValue && draft.Id == resolvedId.Value) ||
                    draft.Reference.ToLower().Contains(lower) ||
                    (draft.TransactionReference != null && draft.TransactionReference.ToLower().Contains(lower)) ||
                    (draft.SourceOperationId.HasValue && matchedOpIdsForSearch.Contains(draft.SourceOperationId.Value)));
            }
            merchantDrafts = await draftQuery
                .OrderByDescending(draft => draft.ConfirmedAt ?? draft.DraftedAt)
                .ToListAsync(cancellationToken);
        }

        var otherOperationIds = otherLogs.Select(row => row.OperationId).ToArray();
        var allOperationIds = otherOperationIds
            .Concat(merchantDrafts.Where(draft => draft.SourceOperationId.HasValue).Select(draft => draft.SourceOperationId!.Value))
            .Distinct()
            .ToArray();
        var logIds = otherLogs.Select(row => row.Id).ToArray();
        var cashRecords = otherOperationIds.Length == 0 ? [] : await paymentsDbContext.CashRecords
            .Where(record => record.OperationId.HasValue && otherOperationIds.Contains(record.OperationId.Value)).ToListAsync(cancellationToken);
        var adjustments = logIds.Length == 0 ? [] : await paymentsDbContext.FinancialAdjustments
            .Where(adjustment => adjustment.PaymentLogId.HasValue && logIds.Contains(adjustment.PaymentLogId.Value)).ToListAsync(cancellationToken);
        var cashByOperation = cashRecords.GroupBy(record => record.OperationId!.Value).ToDictionary(group => group.Key, group => (IReadOnlyList<CashRecord>)group.ToList());
        var adjustmentsByLog = adjustments.GroupBy(adjustment => adjustment.PaymentLogId!.Value).ToDictionary(group => group.Key, group => (IReadOnlyList<FinancialAdjustment>)group.ToList());

        var userIds = otherLogs
            .SelectMany(log => new Guid?[] { log.InitializedBy, log.AssignedTo, log.LastModifiedBy })
            .Concat(merchantDrafts.SelectMany(draft => new Guid?[] { draft.DraftedBy, draft.AssignedTo, draft.ConfirmedBy }))
            .Where(id => id.HasValue && id.Value != Guid.Empty)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();
        var userLookup = await LoadUserLookupAsync(identityDbContext, userIds, cancellationToken);
        var operationLookup = await LoadPaymentOperationLookupAsync(operationsDbContext, allOperationIds, cancellationToken);
        var merchantLookup = merchantDrafts.Count == 0
            ? new Dictionary<Guid, Lensee.Modules.CRM.Data.Merchant>()
            : await LoadMerchantLookupAsync(crmDbContext, merchantDrafts.Select(draft => draft.Account.MerchantId).Distinct().ToArray(), cancellationToken);

        var combined = new List<PaymentLogListResponse>(otherLogs.Count + merchantDrafts.Count);
        combined.AddRange(otherLogs.Select(log => ToListResponse(log, userLookup, operationLookup,
            cashByOperation.GetValueOrDefault(log.OperationId, []),
            adjustmentsByLog.GetValueOrDefault(log.Id, []))));
        combined.AddRange(merchantDrafts.Select(draft =>
        {
            PaymentOperationContext? sourceOp = draft.SourceOperationId.HasValue
                ? operationLookup.GetValueOrDefault(draft.SourceOperationId.Value)
                : null;
            var isConfirmed = string.Equals(draft.Status, ConfirmedPayment, StringComparison.OrdinalIgnoreCase);
            var isPending = draft.Status is "Draft" or PendingAdminReview;
            return new PaymentLogListResponse(
                draft.Id,
                draft.SourceOperationId ?? Guid.Empty,
                draft.Account.MerchantId,
                sourceOp?.OperationNumber,
                sourceOp?.OperationType ?? "MerchantCollection",
                merchantLookup.GetValueOrDefault(draft.Account.MerchantId)?.BusinessName,
                draft.Amount,
                isConfirmed ? draft.Amount : 0m,
                0m,
                draft.PaymentMethod,
                draft.Status,
                draft.AssignedTo,
                draft.ConfirmedAt ?? draft.DraftedAt,
                GetUserDisplayName(draft.DraftedBy, userLookup),
                GetUserDisplayName(draft.AssignedTo, userLookup),
                GetUserDisplayName(draft.ConfirmedBy ?? draft.DraftedBy, userLookup),
                0m,
                draft.Amount,
                0m,
                0m,
                isPending ? draft.Amount : 0m,
                0m)
            {
                Reference = draft.Reference,
                RecordKind = "MerchantCollection"
            };
        }));

        var ordered = combined.OrderByDescending(item => item.LastModifiedAt).ThenByDescending(item => item.Id).ToList();
        var total = ordered.Count;
        var pageItems = ordered.Skip(request.Skip).Take(request.PageSize).ToList();
        return Results.Ok(new PagedResult<PaymentLogListResponse>(pageItems, request.Page, request.PageSize, total));
    }

    private static async Task<IResult> GetPaymentLogAsync(Guid id, PaymentsDbContext paymentsDbContext, OperationsDbContext operationsDbContext, IdentityDbContext identityDbContext, MerchantAccountService merchantAccountService, CancellationToken cancellationToken)
    {
        var log = await paymentsDbContext.MainPaymentLogs
            .Include(value => value.InstallmentSubLogs.OrderByDescending(sub => sub.DraftedAt))
            .FirstOrDefaultAsync(value => value.Id == id && !value.IsDeleted, cancellationToken);
        if (log is null)
        {
            return Results.NotFound();
        }

        var cashRecords = await paymentsDbContext.CashRecords
            .Where(value => value.OperationId == log.OperationId)
            .OrderByDescending(value => value.PaymentDate)
            .ToListAsync(cancellationToken);
        var adjustments = await LoadAdjustmentsForLogAsync(paymentsDbContext, log, cancellationToken);

        var userIds = new Guid?[] { log.InitializedBy, log.AssignedTo, log.LastModifiedBy }
            .Concat(log.InstallmentSubLogs.Select(sub => (Guid?)sub.DraftedBy))
            .Concat(log.InstallmentSubLogs.Select(sub => sub.ConfirmedBy))
            .Concat(cashRecords.Select(record => (Guid?)record.CreatedBy))
            .Concat(adjustments.Select(adjustment => (Guid?)adjustment.CreatedBy))
            .Where(value => value.HasValue && value.Value != Guid.Empty)
            .Select(value => value!.Value);
        var userLookup = await LoadUserLookupAsync(identityDbContext, userIds, cancellationToken);
        var operationLookup = await LoadPaymentOperationLookupAsync(operationsDbContext, [log.OperationId], cancellationToken);
        var merchantPaymentProjections = await LoadMerchantPaymentProjectionsAsync([log], operationLookup, paymentsDbContext, merchantAccountService, cancellationToken);
        return Results.Ok(ToDetailResponse(log, cashRecords, adjustments, userLookup, operationLookup, merchantPaymentProjections.GetValueOrDefault(log.OperationId)));
    }

    private static async Task<IResult> ListPaymentHistoryAsync(
        string? scope,
        HttpContext httpContext,
        Guid? merchantId,
        Guid? operationId,
        int? page,
        int? pageSize,
        string? search,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        CrmDbContext crmDbContext,
        IdentityDbContext identityDbContext,
        CancellationToken cancellationToken)
    {
        scope ??= httpContext.Request.Path.Value?.Contains("/other-payments", StringComparison.OrdinalIgnoreCase) == true
            ? "OtherPayments"
            : null;
        var isOtherPaymentsOnly = string.Equals(scope, "OtherPayments", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(scope, "DirectOperation", StringComparison.OrdinalIgnoreCase);
        var request = new PageRequest(page ?? 1, pageSize ?? 100);
        var searchTerm = string.IsNullOrWhiteSpace(search) ? null : search.Trim();
        var resolvedSearch = searchTerm is null
            ? null
            : await PaymentReferenceService.ResolveRecordAsync(paymentsDbContext, searchTerm, cancellationToken);
        HashSet<Guid> resolvedColLinkedOpIds = resolvedSearch is { Kind: "COL" }
            ? [.. await PaymentReferenceService.GetLinkedOperationIdsAsync(paymentsDbContext, resolvedSearch, cancellationToken)]
            : [];

        // Model A: Exclude merchant shadow MainPaymentLogs; real merchant history comes from
        // MerchantAccountCollectionDrafts (COL-*), CashRecords, and FinancialAdjustments.
        var logsQuery = paymentsDbContext.MainPaymentLogs.AsNoTracking()
            .Include(log => log.InstallmentSubLogs)
            .Where(log => !log.IsDeleted && log.MerchantId == null)
            .AsQueryable();
        var cashQuery = paymentsDbContext.CashRecords.AsNoTracking().AsQueryable();
        var adjustmentsQuery = paymentsDbContext.FinancialAdjustments.AsNoTracking().AsQueryable();
        var collectionsQuery = paymentsDbContext.MerchantAccountCollectionDrafts.AsNoTracking()
            .Include(draft => draft.Account)
            .AsQueryable();

        if (merchantId.HasValue)
        {
            var merchantOperationIds = await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(operation => !operation.IsDeleted && operation.ClientId == merchantId.Value)
                .Select(operation => operation.Id)
                .ToArrayAsync(cancellationToken);
            logsQuery = logsQuery.Where(_ => false);
            cashQuery = cashQuery.Where(record => record.MerchantId == merchantId.Value ||
                (record.OperationId.HasValue && merchantOperationIds.Contains(record.OperationId.Value)));
            adjustmentsQuery = adjustmentsQuery.Where(adjustment => adjustment.MerchantId == merchantId.Value);
            collectionsQuery = collectionsQuery.Where(draft => draft.Account.MerchantId == merchantId.Value);
        }
        if (operationId.HasValue)
        {
            logsQuery = logsQuery.Where(log => log.OperationId == operationId.Value);
            cashQuery = cashQuery.Where(record => record.OperationId == operationId.Value);
            adjustmentsQuery = adjustmentsQuery.Where(adjustment => adjustment.OperationId == operationId.Value);
            collectionsQuery = collectionsQuery.Where(draft => draft.SourceOperationId == operationId.Value);
        }

        if (isOtherPaymentsOnly)
        {
            var eligibleOperationIds = await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(operation => !operation.IsDeleted && !operation.ClientId.HasValue && operation.OperationType == RetailSale)
                .Where(FinalizedSaleForPaymentsPredicate)
                .Select(operation => operation.Id)
                .ToArrayAsync(cancellationToken);
            logsQuery = logsQuery.Where(log => eligibleOperationIds.Contains(log.OperationId));
            collectionsQuery = collectionsQuery.Where(_ => false);
        }

        var historySourceWindow = request.Skip + request.PageSize;
        var logs = await logsQuery.OrderByDescending(log => log.LastModifiedAt).ThenByDescending(log => log.Id)
            .Take(historySourceWindow).ToListAsync(cancellationToken);
        var cashRecords = await cashQuery.OrderByDescending(record => record.PaymentDate).ThenByDescending(record => record.Id)
            .Take(historySourceWindow).ToListAsync(cancellationToken);
        var adjustments = await adjustmentsQuery.OrderByDescending(adjustment => adjustment.CreatedAt).ThenByDescending(adjustment => adjustment.Id)
            .Take(historySourceWindow).ToListAsync(cancellationToken);
        var collectionDrafts = await collectionsQuery
            .OrderByDescending(draft => draft.ConfirmedAt ?? draft.DraftedAt)
            .ThenByDescending(draft => draft.Id)
            .Take(historySourceWindow)
            .ToListAsync(cancellationToken);

        var operationIds = logs.Select(log => log.OperationId)
            .Concat(cashRecords.Where(record => record.OperationId.HasValue).Select(record => record.OperationId!.Value))
            .Concat(adjustments.Where(adjustment => adjustment.OperationId.HasValue).Select(adjustment => adjustment.OperationId!.Value))
            .Concat(collectionDrafts.Where(draft => draft.SourceOperationId.HasValue).Select(draft => draft.SourceOperationId!.Value))
            .Distinct()
            .ToArray();
        var operationLookup = await LoadPaymentOperationLookupAsync(operationsDbContext, operationIds, cancellationToken);

        var merchantIds = operationLookup.Values.Select(operation => operation.MerchantId)
            .Concat(adjustments.Select(adjustment => (Guid?)adjustment.MerchantId))
            .Concat(collectionDrafts.Select(draft => (Guid?)draft.Account.MerchantId))
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();
        var merchantLookup = await LoadMerchantLookupAsync(crmDbContext, merchantIds, cancellationToken);

        var userIds = logs
            .SelectMany(log => new Guid?[] { log.InitializedBy, log.LastModifiedBy, log.AssignedTo }
                .Concat(log.InstallmentSubLogs.Select(sub => (Guid?)sub.DraftedBy))
                .Concat(log.InstallmentSubLogs.Select(sub => sub.ConfirmedBy)))
            .Concat(cashRecords.Select(record => (Guid?)record.CreatedBy))
            .Concat(adjustments.Select(adjustment => (Guid?)adjustment.CreatedBy))
            .Concat(collectionDrafts.SelectMany(draft => new Guid?[] { draft.DraftedBy, draft.ConfirmedBy }))
            .Where(id => id.HasValue && id.Value != Guid.Empty)
            .Select(id => id!.Value)
            .Distinct()
            .ToArray();
        var userLookup = await LoadUserLookupAsync(identityDbContext, userIds, cancellationToken);

        var rows = new List<PaymentHistoryResponse>();
        rows.AddRange(BuildHistoryRowsFromLogs(logs, operationLookup, merchantLookup, userLookup));
        rows.AddRange(BuildHistoryRowsFromCashRecords(cashRecords, operationLookup, merchantLookup, userLookup));
        rows.AddRange(BuildHistoryRowsFromAdjustments(adjustments, operationLookup, merchantLookup, userLookup));
        rows.AddRange(collectionDrafts.Select(draft =>
        {
            PaymentOperationContext? sourceOp = draft.SourceOperationId.HasValue
                ? operationLookup.GetValueOrDefault(draft.SourceOperationId.Value)
                : null;
            var merchantName = merchantLookup.GetValueOrDefault(draft.Account.MerchantId)?.BusinessName;
            return new PaymentHistoryResponse(
                draft.Id,
                "MerchantCollection",
                draft.SourceOperationId,
                sourceOp?.OperationNumber,
                sourceOp?.OperationType ?? "MerchantCollection",
                draft.Account.MerchantId,
                merchantName,
                merchantName,
                draft.PaymentMethod,
                draft.Amount,
                draft.Status,
                draft.ConfirmedAt ?? draft.DraftedAt,
                GetUserDisplayName(draft.ConfirmedBy ?? draft.DraftedBy, userLookup),
                draft.Notes)
            {
                Reference = draft.Reference,
                TransactionReference = PaymentReferenceService.FormatExternalTransactionReference(draft.PaymentMethod, draft.TransactionReference)
            };
        }));

        var scopedRows = rows.AsEnumerable();
        if (isOtherPaymentsOnly)
        {
            scopedRows = scopedRows.Where(row => !row.MerchantId.HasValue && string.Equals(row.OperationType, RetailSale, StringComparison.OrdinalIgnoreCase));
        }
        if (searchTerm is not null)
        {
            scopedRows = scopedRows.Where(row =>
                (resolvedSearch is not null && (
                    row.Id == resolvedSearch.Id ||
                    row.PaymentLogId == resolvedSearch.Id ||
                    (row.OperationId.HasValue && resolvedColLinkedOpIds.Contains(row.OperationId.Value)))) ||
                (!string.IsNullOrWhiteSpace(row.Reference) && row.Reference.Contains(searchTerm, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(row.OperationNumber) && row.OperationNumber.Contains(searchTerm, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(row.TransactionReference) && row.TransactionReference.Contains(searchTerm, StringComparison.OrdinalIgnoreCase)));
        }
        var ordered = scopedRows
            .GroupBy(row => row.RecordType is "MerchantCollection" or "FinancialAdjustment" || !row.OperationId.HasValue
                ? $"record:{row.RecordType}:{row.Id:D}"
                : $"operation:{row.OperationId.Value:D}", StringComparer.Ordinal)
            .Select(group => group
                .OrderByDescending(row => resolvedSearch is not null && row.Id == resolvedSearch.Id)
                .ThenByDescending(row => row.HappenedAt)
                .ThenByDescending(row => row.RecordType, StringComparer.Ordinal)
                .ThenByDescending(row => row.Id)
                .First())
            .OrderByDescending(row => row.HappenedAt)
            .ThenByDescending(row => row.Id)
            .ToList();
        var pageItems = ordered
            .Skip(request.Skip)
            .Take(request.PageSize)
            .ToList();

        return Results.Ok(new PagedResult<PaymentHistoryResponse>(pageItems, request.Page, request.PageSize, ordered.Count));
    }

    private static async Task<IResult> AssignPaymentLogAsync(
        Guid id,
        AssignPaymentRequest request,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        HttpContext httpContext,
        ICurrentUser currentUser,
        IAppEventPublisher eventPublisher,
        PaymentIdempotencyService paymentIdempotencyService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/{id}/assign", request, cancellationToken);
        if (idempotency.Result is not null)
        {
            return idempotency.Result;
        }
        if (!IsCollectionReviewer(currentUser))
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Forbid());
        }

        MainPaymentLog? log = null;
        IResult? transactionResult = null;
        await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            log = await LoadPaymentLogForUpdateAsync(id, paymentsDbContext, cancellationToken);
            if (log is null)
            {
                transactionResult = Results.NotFound();
                return;
            }

            if (log.MerchantId.HasValue || string.Equals(log.Scope, "MerchantAccount", StringComparison.OrdinalIgnoreCase))
            {
                transactionResult = Results.Conflict(new { code = "merchant-payment-log-readonly", detail = "Legacy merchant payment logs are read-only; manage merchant collections through the Merchant Account workflow." });
                return;
            }

            if (log.Status == PaymentCompleted)
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["Completed payment logs cannot be assigned or reassigned."] });
                return;
            }

            var accountantUserId = request.AccountantUserId == Guid.Empty ? null : request.AccountantUserId;
            if (accountantUserId.HasValue &&
                !await identityDbContext.Users.AnyAsync(
                    user => user.Id == accountantUserId.Value &&
                        user.IsActive &&
                        user.Role == LenseeRoles.Accountant,
                    cancellationToken))
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.AccountantUserId)] = ["Assigned user must be an active Accountant."] });
                return;
            }

            var now = clock.EgyptNow;
            log.AssignedTo = accountantUserId;
            log.AssignedAt = now;
            log.Status = PendingAccountant;
            log.LastModifiedAt = now;
            log.LastModifiedBy = currentUser.UserId;
            await AddPaymentAuditAsync(identityDbContext, currentUser, httpContext, "PaymentAssigned", log.Id, new { log.AssignedTo }, now, cancellationToken);
            AddPaymentWorkflowAudit(paymentsDbContext, "PaymentReassigned", null, log.Status, log.MerchantId, log.OperationId, log.Id, null, currentUser.UserId ?? Guid.Empty, now, null, log.PaymentMethod, null, httpContext, idempotencyKey, new { log.AssignedTo });
            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
            await PersistenceBoundary.CommitAsync(identityDbContext, cancellationToken);
            await eventPublisher.PublishAsync(new PaymentWorkflowChangedEvent(
                log.Id,
                log.MerchantId,
                log.OperationId,
                "PaymentAssigned",
                $"Payment {log.Reference} was assigned to accountant workflow.",
                log.AssignedTo,
                log.AssignedTo.HasValue ? null : LenseeRoles.Accountant,
                now),
                cancellationToken);
        }, cancellationToken, identityDbContext, sharedDbContext);

        if (transactionResult is not null)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, transactionResult);
        }

        var userLookup = await LoadUserLookupAsync(identityDbContext, [log!], cancellationToken);
        var operationLookup = await LoadPaymentOperationLookupAsync(operationsDbContext, [log!.OperationId], cancellationToken);
        var cashRecords = await LoadCashRecordsForLogAsync(paymentsDbContext, log!, cancellationToken);
        var adjustments = await LoadAdjustmentsForLogAsync(paymentsDbContext, log!, cancellationToken);
        return await paymentIdempotencyService.CompleteAsync(idempotency, ToDetailResponse(log!, cashRecords, adjustments, userLookup, operationLookup), StatusCodes.Status200OK, cancellationToken);
    }

    private static async Task<IResult> DraftSubLogAsync(
        Guid id,
        PaymentSubLogRequest request,
        FinanceDbContext financeDbContext,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        HttpContext httpContext,
        ICurrentUser currentUser,
        MerchantAccountService merchantAccountService,
        IAppEventPublisher eventPublisher,
        PaymentIdempotencyService paymentIdempotencyService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/{id}/sub-logs", request, cancellationToken);
        if (idempotency.Result is not null)
        {
            return idempotency.Result;
        }

        if (request.Amount <= 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["Amount must be greater than zero."] });
        }

        var paymentMethod = NormalizeMovementMethod(request.PaymentMethod);
        if (paymentMethod is null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.PaymentMethod)] = ["Payment method is required and must be CashHandToHand, BankTransfer, or Wallet."] });
        }
        if (MerchantAccountService.RequiresTransactionReference(paymentMethod) && string.IsNullOrWhiteSpace(request.TransactionReference))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransactionReference)] = ["An electronic payment requires a transaction reference."] });
        }
        var accountError = await ValidateReceivingAccountAsync(financeDbContext, request.FinanceAccountId, paymentMethod, cancellationToken);
        if (accountError is not null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.FinanceAccountId)] = [accountError] });
        }

        MainPaymentLog? log = null;
        Guid? effectiveMerchantId = null;
        IResult? transactionResult = null;
        await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            log = await LoadPaymentLogForUpdateAsync(id, paymentsDbContext, cancellationToken);
            if (log is null)
            {
                transactionResult = Results.NotFound();
                return;
            }
            effectiveMerchantId = log.MerchantId ?? await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(value => value.Id == log.OperationId && !value.IsDeleted)
                .Select(value => value.ClientId)
                .SingleOrDefaultAsync(cancellationToken);
            if (effectiveMerchantId.HasValue || string.Equals(log.Scope, "MerchantAccount", StringComparison.OrdinalIgnoreCase))
            {
                transactionResult = Results.Conflict(new { code = "merchant-payment-log-readonly", detail = "Registered-merchant collections must use the merchant-account approval workflow; legacy merchant payment logs are read-only." });
                return;
            }
            if (string.Equals(currentUser.Role, LenseeRoles.Accountant, StringComparison.OrdinalIgnoreCase) &&
                log.AssignedTo.HasValue &&
                log.AssignedTo != currentUser.UserId)
            {
                transactionResult = Results.Forbid();
                return;
            }
            if (log.Status == PaymentCompleted)
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["Completed payment logs cannot accept new draft entries."] });
                return;
            }

            var cashRecords = await paymentsDbContext.CashRecords
                .Where(record => record.OperationId == log.OperationId)
                .ToListAsync(cancellationToken);
            var adjustments = await paymentsDbContext.FinancialAdjustments
                .Where(adjustment => adjustment.PaymentLogId == log.Id)
                .ToListAsync(cancellationToken);
            var paymentBalance = PaymentBalanceCalculator.Calculate(log, adjustments, cashRecords);
            var remaining = Math.Max(paymentBalance.RemainingAmount - paymentBalance.PendingCollections, 0m);
            if (request.Amount > remaining)
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = [$"Amount exceeds remaining payable amount ({remaining:0.####})."] });
                return;
            }

            var now = clock.EgyptNow;
            if (!log.AssignedTo.HasValue)
            {
                log.AssignedTo = await SelectLeastLoadedAccountantAsync(identityDbContext, paymentsDbContext, cancellationToken);
                log.AssignedAt = log.AssignedTo.HasValue ? now : null;
            }
            var subLog = new InstallmentSubLog
            {
                Id = Guid.NewGuid(),
                MainLogId = log.Id,
                Amount = request.Amount,
                PaymentMethod = paymentMethod,
                TransactionReference = request.TransactionReference?.Trim(),
                FinanceAccountId = request.FinanceAccountId,
                DateReceived = request.DateReceived ?? DateOnly.FromDateTime(now),
                SubLogStatus = request.SubmitForReview ? PendingAdminReview : Draft,
                DraftedBy = currentUser.UserId ?? Guid.Empty,
                DraftedAt = now,
                Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim()
            };
            paymentsDbContext.InstallmentSubLogs.Add(subLog);
            log.PendingAmount += subLog.Amount;
            log.Status = request.SubmitForReview ? PendingAdminReview : PendingAccountant;
            log.LastModifiedBy = currentUser.UserId;
            log.LastModifiedAt = now;

            var auditAction = request.SubmitForReview ? "PaymentSubLogSubmittedForApproval" : "PaymentSubLogDrafted";
            await AddPaymentAuditAsync(identityDbContext, currentUser, httpContext, auditAction, log.Id, new { subLog.Id, request.Amount, paymentMethod }, now, cancellationToken);
            AddPaymentWorkflowAudit(paymentsDbContext, auditAction, null, subLog.SubLogStatus, log.MerchantId, log.OperationId, log.Id, null, currentUser.UserId ?? Guid.Empty, now, subLog.Amount, paymentMethod, null, httpContext, idempotencyKey, new { subLog.Id, log.AssignedTo });
            if (request.SubmitForReview)
            {
                await eventPublisher.PublishAsync(new PaymentWorkflowChangedEvent(
                    log.Id, log.MerchantId, log.OperationId, "PaymentSubLogDrafted",
                    $"A payment sub-log for {request.Amount:#,##0.00} is awaiting Admin review.", null, LenseeRoles.Admin, now), cancellationToken);
            }
            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
            await PersistenceBoundary.CommitAsync(identityDbContext, cancellationToken);
        }, cancellationToken, identityDbContext, sharedDbContext);

        if (transactionResult is not null)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, transactionResult);
        }

        var userLookup = await LoadUserLookupAsync(identityDbContext, [log!], cancellationToken);
        var operationLookup = await LoadPaymentOperationLookupAsync(operationsDbContext, [log!.OperationId], cancellationToken);
        var cashRecords = await LoadCashRecordsForLogAsync(paymentsDbContext, log!, cancellationToken);
        var adjustments = await LoadAdjustmentsForLogAsync(paymentsDbContext, log!, cancellationToken);
        return await paymentIdempotencyService.CompleteAsync(idempotency, ToDetailResponse(log!, cashRecords, adjustments, userLookup, operationLookup), StatusCodes.Status201Created, cancellationToken);
    }

    private static Task<IResult> ApproveSubLogAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        FinanceDbContext financeDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        MerchantAccountService merchantAccountService,
        HttpContext httpContext,
        ICurrentUser currentUser,
        IAppEventPublisher eventPublisher,
        PaymentIdempotencyService paymentIdempotencyService,
        FinanceLedgerService financeLedgerService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken) =>
        SetSubLogStatusAsync(id, ConfirmedPayment, null, paymentsDbContext, financeDbContext, operationsDbContext, identityDbContext, sharedDbContext, merchantAccountService, httpContext, currentUser, eventPublisher, paymentIdempotencyService, financeLedgerService, clock, idempotencyKey, cancellationToken);

    private static Task<IResult> RejectSubLogAsync(
        Guid id,
        RejectionRequest request,
        PaymentsDbContext paymentsDbContext,
        FinanceDbContext financeDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        MerchantAccountService merchantAccountService,
        HttpContext httpContext,
        ICurrentUser currentUser,
        IAppEventPublisher eventPublisher,
        PaymentIdempotencyService paymentIdempotencyService,
        FinanceLedgerService financeLedgerService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken) =>
        SetSubLogStatusAsync(id, Rejected, request.Reason, paymentsDbContext, financeDbContext, operationsDbContext, identityDbContext, sharedDbContext, merchantAccountService, httpContext, currentUser, eventPublisher, paymentIdempotencyService, financeLedgerService, clock, idempotencyKey, cancellationToken);

    private static async Task<IResult> SubmitSubLogAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        IdentityDbContext identityDbContext,
        ICurrentUser currentUser,
        IClock clock,
        CancellationToken cancellationToken)
    {
        var mainLogId = await paymentsDbContext.InstallmentSubLogs.AsNoTracking()
            .Where(value => value.Id == id).Select(value => (Guid?)value.MainLogId).SingleOrDefaultAsync(cancellationToken);
        if (!mainLogId.HasValue) return Results.NotFound();
        InstallmentSubLog? subLog = null;
        MainPaymentLog? log = null;
        IResult? failure = null;
        await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            log = await LoadPaymentLogForUpdateAsync(mainLogId.Value, paymentsDbContext, cancellationToken);
            subLog = log?.InstallmentSubLogs.SingleOrDefault(value => value.Id == id);
            if (subLog is null || log is null) { failure = Results.NotFound(); return; }
            if (subLog.SubLogStatus != Draft) { failure = Results.Conflict(new { code = "transition-conflict", detail = "Only saved drafts can be sent for approval." }); return; }
            if (subLog.DraftedBy != currentUser.UserId && LenseeRoles.Normalize(currentUser.Role) is not (LenseeRoles.Admin or LenseeRoles.ERPAdmin)) { failure = Results.Forbid(); return; }

            var now = clock.EgyptNow;
            log.AssignedTo ??= await SelectLeastLoadedAccountantAsync(identityDbContext, paymentsDbContext, cancellationToken);
            log.AssignedAt ??= log.AssignedTo.HasValue ? now : null;
            subLog.SubLogStatus = PendingAdminReview;
            log.Status = PendingAdminReview;
            log.LastModifiedBy = currentUser.UserId;
            log.LastModifiedAt = now;
            AddPaymentWorkflowAudit(paymentsDbContext, "PaymentSubLogSubmittedForApproval", Draft, PendingAdminReview, log.MerchantId, log.OperationId, log.Id, null, currentUser.UserId ?? Guid.Empty, now, subLog.Amount, subLog.PaymentMethod, null, null, null, new { subLog.Id });
            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
        }, cancellationToken, identityDbContext);
        return failure ?? Results.Ok(new { Id = subLog!.Id, status = subLog.SubLogStatus, MainLogId = subLog.MainLogId, AssignedTo = log!.AssignedTo });
    }

    private static async Task<IResult> ApproveCashReceiptAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        FinanceDbContext financeDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        MerchantAccountService merchantAccountService,
        HttpContext httpContext,
        ICurrentUser currentUser,
        IAppEventPublisher eventPublisher,
        PaymentIdempotencyService paymentIdempotencyService,
        FinanceLedgerService financeLedgerService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken,
        Guid? cashRecordId = null)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/cash-receipts/{id}/approve", new { id }, cancellationToken);
        if (idempotency.Result is not null)
        {
            return idempotency.Result;
        }
        if (!IsCollectionReviewer(currentUser))
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Forbid());
        }

        MainPaymentLog? log = null;
        Guid? effectiveMerchantId = null;
        IResult? transactionResult = null;
        await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            var parentLogId = cashRecordId.HasValue
                ? await paymentsDbContext.CashRecords.AsNoTracking()
                    .Where(value => value.Id == cashRecordId.Value && value.PaymentType != null)
                    .Join(paymentsDbContext.MainPaymentLogs.Where(value => !value.IsDeleted), value => value.OperationId, value => value.OperationId, (_, parent) => (Guid?)parent.Id)
                    .SingleOrDefaultAsync(cancellationToken)
                : id;
            log = parentLogId.HasValue
                ? await LoadPaymentLogForUpdateAsync(parentLogId.Value, paymentsDbContext, cancellationToken)
                : null;
            if (log is null)
            {
                transactionResult = Results.NotFound();
                return;
            }
            effectiveMerchantId = log.MerchantId ?? await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(value => value.Id == log.OperationId && !value.IsDeleted)
                .Select(value => value.ClientId)
                .SingleOrDefaultAsync(cancellationToken);
            var cashRecord = await paymentsDbContext.CashRecords
                .FirstOrDefaultAsync(value => (cashRecordId.HasValue ? value.Id == cashRecordId.Value : value.OperationId == log.OperationId) &&
                                              (value.PaymentType == CashReceived || value.PaymentType == CashRefund) &&
                                              (value.Status == PendingAccountant || value.Status == PendingAdminReview), cancellationToken);
            if (cashRecord is null)
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { ["cashRecord"] = ["The cash receipt record was not found."] });
                return;
            }
            if (cashRecord.Status is not (PendingAccountant or PendingAdminReview))
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["This cash receipt was already changed by another user."] });
                return;
            }
            var isReturnSettlement = cashRecord.PaymentType == CashRefund && cashRecord.ReturnEntitlementId.HasValue;
            if (isReturnSettlement && !IsReturnEntitlementFinanceActor(currentUser))
            {
                transactionResult = Results.Forbid();
                return;
            }
            if (log.Status == PaymentCompleted && !isReturnSettlement)
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { ["status"] = ["This cash receipt is already approved."] });
                return;
            }

            ReturnEntitlement? returnEntitlement = null;
            if (cashRecord.ReturnEntitlementId is { } entitlementId)
            {
                returnEntitlement = await LoadReturnEntitlementForUpdateAsync(entitlementId, paymentsDbContext, cancellationToken);
                if (returnEntitlement is null || returnEntitlement.Status != "Reserved" || cashRecord.Amount > returnEntitlement.ReservedAmount ||
                    !string.Equals(returnEntitlement.ReservedScope, cashRecord.ReturnSettlementScope, StringComparison.Ordinal))
                {
                    transactionResult = Results.Conflict(new { code = "return-entitlement-reservation-mismatch", detail = "The linked return entitlement is no longer reserved for this payout scope." });
                    return;
                }
            }

            var now = clock.EgyptNow;
            if (!MerchantAccountService.IsMovementMethod(cashRecord.SubType) ||
                (MerchantAccountService.RequiresTransactionReference(cashRecord.SubType) && string.IsNullOrWhiteSpace(cashRecord.TransactionReference)))
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { ["paymentMethod"] = ["The cash receipt has no valid movement method or electronic reference and must be reconciled before approval."] });
                return;
            }
            if (cashRecord.PaymentType == CashRefund && ValidateRefundTransferFee(cashRecord.SubType!, cashRecord.TransferFeeAmount) is { } feeError)
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(cashRecord.TransferFeeAmount)] = [feeError] });
                return;
            }
            if (cashRecord.PaymentType == CashRefund)
            {
                if (log.MerchantId.HasValue || effectiveMerchantId.HasValue)
                {
                    transactionResult = Results.Conflict(new { code = "merchant-refund-workflow-required", detail = "Merchant refunds must use the merchant refund approval and payout workflow." });
                    return;
                }
                decimal refundCapacity;
                if (returnEntitlement is { OriginalSaleOperationId: null, BeneficiaryKind: "Anonymous" })
                {
                    // An unlinked return has no source-payment balance to
                    // reconcile. Its amount was capped and atomically reserved
                    // when the settlement request was created, regardless of
                    // whether that amount came from normal value or a recorded
                    // valuation. Re-reading only valuations here made a valid
                    // normal-value reservation impossible to approve.
                    refundCapacity = cashRecord.Amount;
                }
                else
                {
                    refundCapacity = isReturnSettlement
                        ? await GetReturnRefundCapacityAsync(paymentsDbContext, log, cashRecord.Id, cancellationToken)
                        : await GetNonMerchantRefundCapacityAsync(paymentsDbContext, log, cashRecord.Id, cancellationToken);
                }
                if (cashRecord.Amount > refundCapacity)
                {
                    transactionResult = Results.Conflict(new { code = "refund-cap-exceeded", detail = $"Refund exceeds the current refundable balance ({refundCapacity:0.##})." });
                    return;
                }
            }
            if (cashRecord.FinanceAccountId is null)
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(cashRecord.FinanceAccountId)] = ["A FinanceAccountId is required before approving a cash receipt."] });
                return;
            }
            cashRecord.Status = PaymentCompleted;
            cashRecord.ConfirmedBy = currentUser.UserId;
            cashRecord.ConfirmedAt = now;
            if (returnEntitlement is not null)
                ApplyReturnEntitlementSettlement(returnEntitlement, cashRecord.Amount, cashRecord.ReturnSettlementScope, now, currentUser.UserId ?? Guid.Empty);
            if (!isReturnSettlement)
            {
                var cashRecords = await paymentsDbContext.CashRecords
                    .Where(record => record.OperationId == log.OperationId)
                    .ToListAsync(cancellationToken);
                var adjustments = await paymentsDbContext.FinancialAdjustments
                    .Where(adjustment => adjustment.PaymentLogId == log.Id)
                    .ToListAsync(cancellationToken);
                var balance = PaymentBalanceCalculator.Calculate(log, adjustments, cashRecords);
                log.AmountPaid = balance.ConfirmedCollections;
                log.PendingAmount = balance.PendingCollections;
                log.Status = balance.RemainingAmount == 0m && balance.RefundDue == 0m
                    ? PaymentCompleted
                    : PendingAccountant;
            }
            if (cashRecord.PaymentType == CashReceived && effectiveMerchantId is { } merchantId)
            {
                await merchantAccountService.PostCollectionAsync(merchantId, cashRecord.Id, cashRecord.Amount, cashRecord.SubType!, cashRecord.TransactionReference, currentUser.UserId ?? Guid.Empty, now, null, cashRecord.Notes, cancellationToken);
            }
            var refund = cashRecord.PaymentType == CashRefund;
            await financeLedgerService.PostMovementAsync("CashRecord", cashRecord.Id, "OtherPayments", cashRecord.SubType!, cashRecord.Amount, cashRecord.FinanceAccountId, cashRecord.TransactionReference, refund ? "CashRefund" : "CashReceipt", refund ? FinanceLedgerService.Debit : FinanceLedgerService.Credit, currentUser.UserId ?? Guid.Empty, DateOnly.FromDateTime(now), idempotencyKey, cancellationToken);
            if (refund && cashRecord.TransferFeeAmount > 0m)
                await financeLedgerService.PostMovementAsync("RefundTransferFee", cashRecord.Id, "CompanyCost", cashRecord.SubType!, cashRecord.TransferFeeAmount.Value, cashRecord.FinanceAccountId, null, "TransferFee", FinanceLedgerService.Debit, currentUser.UserId ?? Guid.Empty, DateOnly.FromDateTime(now), idempotencyKey, cancellationToken);
            if (!isReturnSettlement)
            {
                log.LastModifiedBy = currentUser.UserId;
                log.LastModifiedAt = now;
            }
            else if (returnEntitlement is not null)
            {
                FailedDeliveryReturnFinanceRepairService.CloseLogAfterSettlement(paymentsDbContext, log, returnEntitlement, now, currentUser.UserId ?? Guid.Empty);
            }

            var approvalAction = refund ? "CashRefundApproved" : "CashReceiptApproved";
            await AddPaymentAuditAsync(identityDbContext, currentUser, httpContext, approvalAction, log.Id, new { cashRecord.Id, cashRecord.Amount }, now, cancellationToken);
            AddPaymentWorkflowAudit(paymentsDbContext, approvalAction, PendingAccountant, PaymentCompleted, effectiveMerchantId, log.OperationId, log.Id, null, currentUser.UserId ?? Guid.Empty, now, cashRecord.Amount, cashRecord.SubType, null, httpContext, idempotencyKey, new { cashRecord.Id });
            await eventPublisher.PublishAsync(new PaymentWorkflowChangedEvent(
                log.Id,
                log.MerchantId,
                log.OperationId,
                approvalAction,
                $"{(refund ? "Cash refund" : "Cash receipt")} {log.Reference} was approved.",
                null,
                null,
                now), cancellationToken);
            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
            await PersistenceBoundary.CommitAsync(identityDbContext, cancellationToken);
        }, cancellationToken, identityDbContext, sharedDbContext, financeDbContext);

        if (transactionResult is not null)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, transactionResult);
        }

        var userLookup = await LoadUserLookupAsync(identityDbContext, [log!], cancellationToken);
        var operationLookup = await LoadPaymentOperationLookupAsync(operationsDbContext, [log!.OperationId], cancellationToken);
        var cashRecords = await LoadCashRecordsForLogAsync(paymentsDbContext, log!, cancellationToken);
        var adjustments = await LoadAdjustmentsForLogAsync(paymentsDbContext, log!, cancellationToken);
        return await paymentIdempotencyService.CompleteAsync(idempotency, ToDetailResponse(log!, cashRecords, adjustments, userLookup, operationLookup), StatusCodes.Status200OK, cancellationToken);
    }

    private static async Task<IResult> RejectCashReceiptAsync(
        Guid id,
        RejectionRequest request,
        PaymentsDbContext paymentsDbContext,
        PaymentIdempotencyService paymentIdempotencyService,
        ICurrentUser currentUser,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken,
        Guid? cashRecordId = null)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/cash-receipts/{id}/reject", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (!IsCollectionReviewer(currentUser)) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Forbid());
        if (string.IsNullOrWhiteSpace(request.Reason)) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Reason)] = ["Rejection reason is required."] }));

        MainPaymentLog? log = null;
        CashRecord? record = null;
        IResult? rejectionFailure = null;
        try
        {
            await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            var parentLogId = cashRecordId.HasValue
                ? await paymentsDbContext.CashRecords.AsNoTracking()
                    .Where(value => value.Id == cashRecordId.Value && (value.PaymentType == CashReceived || value.PaymentType == CashRefund))
                    .Join(paymentsDbContext.MainPaymentLogs.Where(value => !value.IsDeleted), value => value.OperationId, value => value.OperationId, (_, parent) => (Guid?)parent.Id)
                    .SingleOrDefaultAsync(cancellationToken)
                : id;
            log = parentLogId.HasValue
                ? await LoadPaymentLogForUpdateAsync(parentLogId.Value, paymentsDbContext, cancellationToken)
                : null;
            if (log is null) return;
            record = await paymentsDbContext.CashRecords
                .FirstOrDefaultAsync(value => (cashRecordId.HasValue ? value.Id == cashRecordId.Value : value.OperationId == log.OperationId) && (value.PaymentType == CashReceived || value.PaymentType == CashRefund) && (value.Status == PendingAccountant || value.Status == PendingAdminReview), cancellationToken);
            if (record is null) return;
            var isReturnSettlement = record.PaymentType == CashRefund && record.ReturnEntitlementId.HasValue;
            if (isReturnSettlement && !IsReturnEntitlementFinanceActor(currentUser))
            {
                rejectionFailure = Results.Forbid();
                return;
            }

            // The status check and cancellation must be serialized with approval.
            // Without a row lock two reviewers can both observe a pending receipt
            // and one can overwrite the other's final state.
            if (paymentsDbContext.Database.IsRelational())
                await paymentsDbContext.Database.ExecuteSqlInterpolatedAsync($"select 1 from payments.cash_records where id = {record.Id} for update", cancellationToken);

            var now = clock.EgyptNow;
            record.Status = "Cancelled";
            record.ConfirmedBy = currentUser.UserId;
            record.ConfirmedAt = now;
            record.Notes = string.IsNullOrWhiteSpace(record.Notes)
                ? $"Rejected: {request.Reason.Trim()}"
                : $"{record.Notes}\nRejected: {request.Reason.Trim()}";
            if (record.ReturnEntitlementId is { } entitlementId)
            {
                var entitlement = await LoadReturnEntitlementForUpdateAsync(entitlementId, paymentsDbContext, cancellationToken);
                if (entitlement is not null && entitlement.Status == "Reserved")
                {
                    entitlement.ReservedAmount = Math.Max(0m, entitlement.ReservedAmount - record.Amount);
                    entitlement.Status = entitlement.ExceptionAmount > 0m || entitlement.OriginalSaleOperationId is null ? "PendingValuation" : "Held";
                    entitlement.UpdatedBy = currentUser.UserId;
                    entitlement.UpdatedAt = now;
                }
            }
            if (!isReturnSettlement)
            {
                var cashRecords = await paymentsDbContext.CashRecords.Where(value => value.OperationId == log.OperationId).ToListAsync(cancellationToken);
                var adjustments = await paymentsDbContext.FinancialAdjustments.Where(value => value.PaymentLogId == log.Id).ToListAsync(cancellationToken);
                var balance = PaymentBalanceCalculator.Calculate(log, adjustments, cashRecords);
                log.AmountPaid = balance.ConfirmedCollections;
                log.PendingAmount = balance.PendingCollections;
                log.Status = PendingAccountant;
                log.LastModifiedBy = currentUser.UserId;
                log.LastModifiedAt = now;
            }
            var rejectedRefund = record.PaymentType == CashRefund;
            AddPaymentWorkflowAudit(paymentsDbContext, rejectedRefund ? "CashRefundRejected" : "CashReceiptRejected", PendingAccountant, Rejected, log.MerchantId, log.OperationId, log.Id, null, currentUser.UserId ?? Guid.Empty, now, record.Amount, record.SubType, request.Reason.Trim(), null, idempotencyKey, new { record.Id });
            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
        }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "cash-receipt-rejection-concurrency-conflict", detail = "The cash receipt changed during rejection. Refresh and try again." }));
        }
        catch (DbUpdateException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "cash-receipt-rejection-save-conflict", detail = "The cash receipt rejection could not be saved." }));
        }

        if (rejectionFailure is not null) return await PaymentIdempotencyService.AbortAsync(idempotency, rejectionFailure);
        if (log is null) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.NotFound());
        if (record is null) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "transition-conflict", detail = "No cash receipt is waiting for review." }));
        return await paymentIdempotencyService.CompleteAsync(idempotency, new { record.Id, status = Rejected, record.ConfirmedBy, record.ConfirmedAt, rejectionReason = request.Reason.Trim() }, StatusCodes.Status200OK, cancellationToken);
    }

    private static async Task<IResult> SetSubLogStatusAsync(
        Guid id,
        string status,
        string? rejectionReason,
        PaymentsDbContext paymentsDbContext,
        FinanceDbContext financeDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        MerchantAccountService merchantAccountService,
        HttpContext httpContext,
        ICurrentUser currentUser,
        IAppEventPublisher eventPublisher,
        PaymentIdempotencyService paymentIdempotencyService,
        FinanceLedgerService financeLedgerService,
        IClock clock,
        string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/sub-logs/{id}/{(status == ConfirmedPayment ? "approve" : "reject")}", new { id, status, rejectionReason }, cancellationToken);
        if (idempotency.Result is not null)
        {
            return idempotency.Result;
        }

        if (!IsCollectionReviewer(currentUser))
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Forbid());
        }

        if (status == Rejected && string.IsNullOrWhiteSpace(rejectionReason))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(rejectionReason)] = ["Rejection reason is required."] });
        }

        InstallmentSubLog? subLog = null;
        MainPaymentLog? log = null;
        Guid? effectiveMerchantId = null;
        IResult? transactionResult = null;
        await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            subLog = await paymentsDbContext.InstallmentSubLogs
                .Include(value => value.MainLog)
                .FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
            if (subLog is null)
            {
                transactionResult = Results.NotFound();
                return;
            }

            if (subLog.MainLog is not null)
            {
                paymentsDbContext.Entry(subLog.MainLog).State = EntityState.Detached;
            }
            paymentsDbContext.Entry(subLog).State = EntityState.Detached;
            log = await LoadPaymentLogForUpdateAsync(subLog.MainLogId, paymentsDbContext, cancellationToken);
            if (log is null)
            {
                transactionResult = Results.NotFound();
                return;
            }
            subLog = log.InstallmentSubLogs.Single(value => value.Id == id);
            effectiveMerchantId = log.MerchantId ?? await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(value => value.Id == log.OperationId && !value.IsDeleted)
                .Select(value => value.ClientId)
                .SingleOrDefaultAsync(cancellationToken);
            if (subLog.SubLogStatus != PendingAdminReview)
            {
                transactionResult = Results.Conflict(new { code = "transition-conflict", detail = "Only submitted sub-logs can be approved or rejected." });
                return;
            }

            var previousLogStatus = log.Status;
            RecalculateInstallmentAggregates(log);
            if (status == ConfirmedPayment && log.AmountPaid + log.PendingAmount > log.TotalAmount)
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { ["amount"] = ["Approving this entry would overpay the payment log."] });
                return;
            }
            if (status == ConfirmedPayment && effectiveMerchantId.HasValue &&
                await paymentsDbContext.MerchantAccountCollectionDrafts.AnyAsync(value =>
                    value.SourceOperationId == log.OperationId && value.Status == ConfirmedPayment, cancellationToken))
            {
                transactionResult = Results.Conflict(new { code = "collection-already-posted", detail = "A collection for this registered-merchant sale has already been approved." });
                return;
            }
            if (status == ConfirmedPayment && subLog.FinanceAccountId is null)
            {
                transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(subLog.FinanceAccountId)] = ["A FinanceAccountId is required before approving a payment."] });
                return;
            }

            var now = clock.EgyptNow;
            subLog.SubLogStatus = status;
            subLog.ConfirmedBy = currentUser.UserId;
            subLog.ConfirmedAt = now;
            subLog.RejectionReason = status == Rejected ? rejectionReason?.Trim() : null;

            RecalculateInstallmentAggregates(log);
            if (status == ConfirmedPayment && effectiveMerchantId is { } merchantId)
            {
                await merchantAccountService.PostCollectionAsync(merchantId, subLog.Id, subLog.Amount, subLog.PaymentMethod!, subLog.TransactionReference, currentUser.UserId ?? Guid.Empty, now, null, subLog.Notes, cancellationToken);
            }
            if (status == ConfirmedPayment)
            {
                await financeLedgerService.PostMovementAsync("InstallmentSubLog", subLog.Id, effectiveMerchantId.HasValue ? "MerchantAccount" : "OtherPayments", subLog.PaymentMethod!, subLog.Amount, subLog.FinanceAccountId, subLog.TransactionReference, "InstallmentCollection", FinanceLedgerService.Credit, currentUser.UserId ?? Guid.Empty, DateOnly.FromDateTime(now), idempotencyKey, cancellationToken);
            }
            log.LastModifiedBy = currentUser.UserId;
            log.LastModifiedAt = now;

            await AddPaymentAuditAsync(identityDbContext, currentUser, httpContext, status == ConfirmedPayment ? "PaymentSubLogApproved" : "PaymentSubLogRejected", log.Id, new { subLog.Id, subLog.Amount, status }, now, cancellationToken);
            AddPaymentWorkflowAudit(paymentsDbContext, status == ConfirmedPayment ? "PaymentSubLogApproved" : "PaymentSubLogRejected", PendingAdminReview, status, effectiveMerchantId, log.OperationId, log.Id, null, currentUser.UserId ?? Guid.Empty, now, subLog.Amount, subLog.PaymentMethod, subLog.RejectionReason, httpContext, idempotencyKey, new { subLog.Id });
            await eventPublisher.PublishAsync(new PaymentWorkflowChangedEvent(
                log.Id,
                log.MerchantId,
                log.OperationId,
                status == ConfirmedPayment ? "PaymentSubLogApproved" : "PaymentSubLogRejected",
                status == ConfirmedPayment
                    ? $"A payment sub-log for {subLog.Amount:0.####} was approved."
                    : $"A payment sub-log for {subLog.Amount:0.####} was rejected.",
                subLog.DraftedBy,
                null,
                now),
                cancellationToken);
            if (log.Status == PaymentCompleted)
            {
                if (previousLogStatus != PaymentCompleted)
                {
                    AddPaymentWorkflowAudit(
                        paymentsDbContext,
                        "PaymentCompleted",
                        previousLogStatus,
                        PaymentCompleted,
                        effectiveMerchantId,
                        log.OperationId,
                        log.Id,
                        null,
                        currentUser.UserId ?? Guid.Empty,
                        now,
                        log.AmountPaid,
                        subLog.PaymentMethod,
                        "Completed: all payment sub-logs confirmed.",
                        httpContext,
                        idempotencyKey,
                        null);
                }
                await eventPublisher.PublishAsync(new PaymentWorkflowChangedEvent(
                    log.Id,
                    log.MerchantId,
                    log.OperationId,
                    "PaymentCompleted",
                    $"Payment {log.Reference} is completed.",
                    null,
                    LenseeRoles.Admin,
                    now),
                    cancellationToken);
            }

            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
            await PersistenceBoundary.CommitAsync(identityDbContext, cancellationToken);
        }, cancellationToken, identityDbContext, sharedDbContext, financeDbContext);

        if (transactionResult is not null)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, transactionResult);
        }

        var userLookup = await LoadUserLookupAsync(identityDbContext, [log!], cancellationToken);
        var operationLookup = await LoadPaymentOperationLookupAsync(operationsDbContext, [log!.OperationId], cancellationToken);
        var cashRecords = await LoadCashRecordsForLogAsync(paymentsDbContext, log!, cancellationToken);
        var adjustments = await LoadAdjustmentsForLogAsync(paymentsDbContext, log!, cancellationToken);
        return await paymentIdempotencyService.CompleteAsync(idempotency, ToDetailResponse(log!, cashRecords, adjustments, userLookup, operationLookup), StatusCodes.Status200OK, cancellationToken);
    }

    private static async Task<IResult> CreateCashRecordAsync(
        CashRecordRequest request,
        FinanceDbContext financeDbContext,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        MerchantAccountService merchantAccountService,
        HttpContext httpContext,
        ICurrentUser currentUser,
        PaymentIdempotencyService paymentIdempotencyService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, "POST /api/v1/payments/cash-records", request, cancellationToken);
        if (idempotency.Result is not null)
        {
            return idempotency.Result;
        }

        if (request.Amount <= 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["Amount must be greater than zero."] });
        }
        if (NormalizeCashType(request.PaymentType) is not { } paymentType)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.PaymentType)] = ["Payment type must be CashReceived or CashRefund."] });
        }
        var paymentMethod = NormalizeMovementMethod(request.PaymentMethod ?? request.SubType);
        if (paymentMethod is null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.PaymentMethod)] = ["Payment method is required and must be CashHandToHand, BankTransfer, or Wallet."] });
        }
        if (MerchantAccountService.RequiresTransactionReference(paymentMethod) && string.IsNullOrWhiteSpace(request.TransactionReference))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransactionReference)] = ["An electronic payment requires a transaction reference."] });
        }
        var accountError = await ValidateReceivingAccountAsync(financeDbContext, request.FinanceAccountId, paymentMethod, cancellationToken);
        if (accountError is not null)
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.FinanceAccountId)] = [accountError] });
        var operation = await ResolveOperationReferenceAsync(operationsDbContext, request.OperationId, cancellationToken);
        if (operation is null)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.OperationId)] = ["Operation must exist. Use the full operation ID or operation code."] });
        }
        if (operation.OperationType == Return)
            return Results.Conflict(new { code = "return-entitlement-required", detail = "A refund must be recorded from the confirmed return's Payments entitlement, not from a generic Return operation reference." });
        if (!IsPaymentEligible(operation))
        {
            return Results.Conflict(new { code = "payment-ineligible", detail = "Cash receipts require a finalized eligible operation." });
        }
        if (paymentType == CashReceived && IsDeliveredOnlineSale(operation) && !string.Equals(operation.PaymentStatus, "DueOnDelivery", StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new { code = "online-payment-not-due-on-delivery", detail = "A delivered online order can record a cash receipt only when its confirmed payment track is COD." });
        }

        var now = clock.EgyptNow;
        var record = new CashRecord
        {
            Id = Guid.NewGuid(),
            OperationId = operation.Id,
            PaymentType = paymentType,
            SubType = paymentMethod,
            TransactionReference = paymentMethod == "CashHandToHand" ? $"CASH-{Guid.NewGuid():N}" : request.TransactionReference!.Trim(),
            FinanceAccountId = request.FinanceAccountId,
            Amount = request.Amount,
            Status = PendingAccountant,
            PaymentDate = now,
            CreatedBy = currentUser.UserId ?? Guid.Empty,
            Notes = request.Notes
        };
        IResult? cashResult = null;
        await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            var lockedOperation = await LoadOperationForUpdateAsync(operation.Id, operationsDbContext, cancellationToken);
            if (lockedOperation is null || !IsPaymentEligible(lockedOperation))
            {
                cashResult = Results.Conflict(new { code = "payment-ineligible", detail = "Cash receipts require a finalized eligible operation." });
                return;
            }
            if (paymentType == CashRefund && lockedOperation.ClientId.HasValue)
            {
                cashResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.PaymentType)] = ["Merchant refunds must use the merchant refund approval workflow."] });
                return;
            }
            if (lockedOperation.ClientId.HasValue)
            {
                cashResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.OperationId)] = ["Registered-merchant collections must be submitted through the merchant-account approval workflow."] });
                return;
            }

            var mainLogId = await paymentsDbContext.MainPaymentLogs
                .Where(value => value.OperationId == lockedOperation.Id && !value.IsDeleted)
                .Select(value => (Guid?)value.Id)
                .SingleOrDefaultAsync(cancellationToken);
            if (mainLogId is null)
            {
                cashResult = Results.Conflict(new { code = "payment-ineligible", detail = "Initialize the operation payment log before recording cash." });
                return;
            }
            var mainLog = await LoadPaymentLogForUpdateAsync(mainLogId.Value, paymentsDbContext, cancellationToken);
            if (mainLog is null)
            {
                cashResult = Results.Conflict(new { code = "payment-ineligible", detail = "The operation payment log is no longer active." });
                return;
            }
            var effectiveMerchantId = mainLog.MerchantId ?? lockedOperation.ClientId;
            if (paymentType == CashRefund && effectiveMerchantId.HasValue)
            {
                cashResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.PaymentType)] = ["Merchant refunds must use the merchant refund approval workflow."] });
                return;
            }
            if (effectiveMerchantId.HasValue)
            {
                cashResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.OperationId)] = ["Registered-merchant collections must be submitted through the merchant-account approval workflow."] });
                return;
            }
            if (!mainLog.AssignedTo.HasValue)
            {
                mainLog.AssignedTo = await SelectLeastLoadedAccountantAsync(identityDbContext, paymentsDbContext, cancellationToken);
                mainLog.AssignedAt = mainLog.AssignedTo.HasValue ? now : null;
            }
            decimal capacity;
            if (paymentType == CashRefund)
            {
                capacity = await GetNonMerchantRefundCapacityAsync(paymentsDbContext, mainLog, excludingCashRecordId: null, cancellationToken);
            }
            else
            {
                var completedReceived = await PaymentFinancialCapacity.CompletedCashReceivedAsync(paymentsDbContext, mainLog, cancellationToken);
                var completedRefunded = await PaymentFinancialCapacity.CompletedCashRefundedAsync(paymentsDbContext, mainLog, cancellationToken);
                var confirmedInstallments = await PaymentFinancialCapacity.CompletedInstallmentsAsync(paymentsDbContext, mainLog, cancellationToken);
                var pendingInstallments = await PaymentFinancialCapacity.PendingInstallmentsAsync(paymentsDbContext, mainLog, cancellationToken);
                var pendingCash = await PaymentFinancialCapacity.PendingCashReceivedAsync(paymentsDbContext, mainLog, cancellationToken);
                capacity = CalculatePaymentTotal(lockedOperation) - (confirmedInstallments + completedReceived + pendingInstallments + pendingCash - completedRefunded);
            }
            if (record.Amount > Math.Max(0m, capacity))
            {
                cashResult = Results.Conflict(new { code = paymentType == CashRefund ? "refund-cap-exceeded" : "payment-cap-exceeded", detail = paymentType == CashRefund ? $"Refund exceeds the current refundable balance ({Math.Max(0m, capacity):0.##})." : "The receipt exceeds the finalized operation liability." });
                return;
            }
            paymentsDbContext.CashRecords.Add(record);
            mainLog.PendingAmount += record.Amount;
            mainLog.Status = PendingAdminReview;
            mainLog.LastModifiedBy = currentUser.UserId;
            mainLog.LastModifiedAt = now;
            var submitAction = paymentType == CashRefund ? "CashRefundSubmittedForApproval" : "CashReceiptSubmittedForApproval";
            await AddPaymentAuditAsync(identityDbContext, currentUser, httpContext, submitAction, record.Id, new { record.OperationId, record.Amount, record.Status }, record.PaymentDate, cancellationToken);
            AddPaymentWorkflowAudit(paymentsDbContext, submitAction, null, PendingAdminReview, mainLog.MerchantId, mainLog.OperationId, mainLog.Id, null, currentUser.UserId ?? Guid.Empty, now, record.Amount, paymentMethod, null, httpContext, idempotencyKey, new { record.Id, record.TransactionReference, mainLog.AssignedTo });
            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
            await PersistenceBoundary.CommitAsync(identityDbContext, cancellationToken);
        }, cancellationToken, operationsDbContext, identityDbContext, sharedDbContext);
        if (cashResult is not null) return await PaymentIdempotencyService.AbortAsync(idempotency, cashResult);

        var userLookup = await LoadUserLookupAsync(identityDbContext, [record], cancellationToken);
        return await paymentIdempotencyService.CompleteAsync(idempotency, ToCashResponse(record, userLookup), StatusCodes.Status201Created, cancellationToken);
    }

    private static async Task<OperationLog?> ResolveOperationReferenceAsync(
        OperationsDbContext operationsDbContext,
        string? operationReference,
        CancellationToken cancellationToken)
    {
        var reference = operationReference?.Trim();
        if (string.IsNullOrWhiteSpace(reference))
        {
            return null;
        }

        if (Guid.TryParse(reference, out var operationId))
        {
            return await operationsDbContext.OperationLogs
                .FirstOrDefaultAsync(value => value.Id == operationId && !value.IsDeleted, cancellationToken);
        }

        return await operationsDbContext.OperationLogs
            .FirstOrDefaultAsync(value => value.OperationNumber == reference && !value.IsDeleted, cancellationToken);
    }

    private static async Task<IResult> ResolvePaymentReferenceAsync(
        string reference,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        CrmDbContext crmDbContext,
        CancellationToken cancellationToken)
    {
        var resolved = await PaymentReferenceService.ResolveRecordAsync(paymentsDbContext, reference, cancellationToken);
        if (resolved is null) return Results.NotFound();

        PaymentReferenceLookupDetails? details = resolved.Kind switch
        {
            "PAY" => await paymentsDbContext.MainPaymentLogs.AsNoTracking()
                .Where(value => value.Id == resolved.Id && !value.IsDeleted)
                .Select(value => new PaymentReferenceLookupDetails(
                    value.TotalAmount, value.Status, value.PaymentMethod, null,
                    value.OperationId, value.MerchantId, value.Id, value.LastModifiedAt))
                .FirstOrDefaultAsync(cancellationToken),
            "COL" => await paymentsDbContext.MerchantAccountCollectionDrafts.AsNoTracking()
                .Include(value => value.Account)
                .Where(value => value.Id == resolved.Id)
                .Select(value => new PaymentReferenceLookupDetails(
                    value.Amount, value.Status, value.PaymentMethod, value.TransactionReference,
                    value.SourceOperationId, value.Account.MerchantId, null, value.DraftedAt))
                .FirstOrDefaultAsync(cancellationToken),
            "SUB" => await paymentsDbContext.InstallmentSubLogs.AsNoTracking()
                .Include(value => value.MainLog)
                .Where(value => value.Id == resolved.Id && !value.MainLog.IsDeleted)
                .Select(value => new PaymentReferenceLookupDetails(
                    value.Amount, value.SubLogStatus, value.PaymentMethod, value.TransactionReference,
                    value.MainLog.OperationId, value.MainLog.MerchantId, value.MainLogId, value.DraftedAt))
                .FirstOrDefaultAsync(cancellationToken),
            "CASH" or "REF" => await paymentsDbContext.CashRecords.AsNoTracking()
                .Where(value => value.Id == resolved.Id)
                .Select(value => new PaymentReferenceLookupDetails(
                    value.Amount, value.Status, value.SubType, value.TransactionReference,
                    value.OperationId, value.MerchantId, null, value.PaymentDate))
                .FirstOrDefaultAsync(cancellationToken),
            "ADJ" => await paymentsDbContext.FinancialAdjustments.AsNoTracking()
                .Where(value => value.Id == resolved.Id)
                .Select(value => new PaymentReferenceLookupDetails(
                    value.Amount, value.Status, value.RefundPaymentMethod ?? value.AdjustmentType, value.RefundTransactionReference,
                    value.OperationId, value.MerchantId, value.PaymentLogId, value.CreatedAt))
                .FirstOrDefaultAsync(cancellationToken),
            _ => null
        };
        if (details is null) return Results.NotFound();

        var effectiveOperationId = details.OperationId;
        if (!effectiveOperationId.HasValue && resolved.Kind == "COL")
        {
            var colLinkedOps = await PaymentReferenceService.GetLinkedOperationIdsAsync(paymentsDbContext, resolved, cancellationToken);
            if (colLinkedOps.Count == 1) effectiveOperationId = colLinkedOps[0];
        }

        string? operationNumber = null;
        Guid? effectiveMerchantId = details.MerchantId;
        if (effectiveOperationId is { } opId)
        {
            var op = await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(value => value.Id == opId && !value.IsDeleted)
                .Select(value => new { value.OperationNumber, value.ClientId })
                .FirstOrDefaultAsync(cancellationToken);
            operationNumber = op?.OperationNumber;
            effectiveMerchantId ??= op?.ClientId;
        }
        var merchantName = effectiveMerchantId is { } merchId
            ? await crmDbContext.Merchants.AsNoTracking()
                .Where(value => value.Id == merchId && !value.IsDeleted)
                .Select(value => value.BusinessName)
                .FirstOrDefaultAsync(cancellationToken)
            : null;
        var externalRef = PaymentReferenceService.FormatExternalTransactionReference(details.PaymentMethod, details.TransactionReference);
        var receiptReportType = resolved.Kind == "CASH"
            || string.Equals(details.PaymentMethod, "CashHandToHand", StringComparison.OrdinalIgnoreCase)
            ? "cash-receipt"
            : "payment-receipt";

        return Results.Ok(new
        {
            kind = resolved.Kind,
            id = resolved.Id,
            reference = resolved.Reference,
            matchedAlias = resolved.MatchedAlias,
            amount = details.Amount,
            status = details.Status,
            paymentMethod = details.PaymentMethod,
            transactionReference = externalRef,
            operationId = effectiveOperationId,
            operationNumber,
            merchantId = effectiveMerchantId,
            merchantName,
            paymentLogId = details.PaymentLogId,
            happenedAt = details.HappenedAt,
            receiptReportType
        });
    }

    private sealed record PaymentReferenceLookupDetails(
        decimal Amount,
        string Status,
        string? PaymentMethod,
        string? TransactionReference,
        Guid? OperationId,
        Guid? MerchantId,
        Guid? PaymentLogId,
        DateTime HappenedAt);

    private static async Task<IResult> ResolvePaymentOperationAsync(
        string? reference,
        OperationsDbContext operationsDbContext,
        PaymentsDbContext paymentsDbContext,
        MerchantAccountService merchantAccountService,
        CancellationToken cancellationToken)
    {
        var operation = await ResolveOperationReferenceAsync(operationsDbContext, reference, cancellationToken);
        if (operation is null && !string.IsNullOrWhiteSpace(reference))
        {
            var resolved = await PaymentReferenceService.ResolveRecordAsync(paymentsDbContext, reference, cancellationToken);
            if (resolved is not null)
            {
                var linkedOperationIds = await PaymentReferenceService.GetLinkedOperationIdsAsync(paymentsDbContext, resolved, cancellationToken);
                if (linkedOperationIds.Count == 1)
                {
                    var linkedOpId = linkedOperationIds[0];
                    operation = await operationsDbContext.OperationLogs
                        .FirstOrDefaultAsync(value => value.Id == linkedOpId && !value.IsDeleted, cancellationToken);
                }
            }
        }
        if (operation is null)
        {
            return Results.NotFound(new { code = "operation-not-found", detail = "Operation must exist. Use the full operation ID or operation code." });
        }

        var paymentLogId = await paymentsDbContext.MainPaymentLogs.AsNoTracking()
            .Where(value => value.OperationId == operation.Id && !value.IsDeleted)
            .OrderByDescending(value => value.LastModifiedAt)
            .Select(value => (Guid?)value.Id)
            .FirstOrDefaultAsync(cancellationToken);
        decimal? settlementAmount = null;
        decimal? remainingAmount = null;
        if (operation.ClientId.HasValue)
        {
            var capacity = await merchantAccountService.GetOperationCollectionCapacityAsync(
                operation.ClientId.Value, operation.Id, cancellationToken);
            if (capacity is not null)
            {
                settlementAmount = capacity.OriginalAmount;
                remainingAmount = capacity.RemainingAmount;
            }
        }
        var permittedNextActions = IsFinalizedSaleForPayments(operation) && (!operation.ClientId.HasValue || remainingAmount > 0m)
            ? new[] { "record-collection" }
            : [];
        return Results.Ok(new PaymentOperationResolutionResponse(
            operation.Id,
            operation.OperationNumber,
            operation.ClientId,
            operation.ClientName,
            operation.OperationType,
            "Operation",
            operation.Id,
            operation.ClientId.HasValue ? "MerchantAccount" : "OtherPayments",
            paymentLogId.HasValue ? await paymentsDbContext.MainPaymentLogs.AsNoTracking().Where(value => value.Id == paymentLogId.Value).Select(value => value.Reference).FirstOrDefaultAsync(cancellationToken) : null,
            operation.Status,
            permittedNextActions,
            settlementAmount,
            settlementAmount.HasValue && remainingAmount.HasValue ? Math.Max(settlementAmount.Value - remainingAmount.Value, 0m) : null,
            remainingAmount));
    }

    private static async Task<List<CashRecord>> LoadCashRecordsForLogAsync(
        PaymentsDbContext paymentsDbContext,
        MainPaymentLog log,
        CancellationToken cancellationToken) =>
        await paymentsDbContext.CashRecords
            .Where(value => value.OperationId == log.OperationId)
            .OrderByDescending(value => value.PaymentDate)
            .ToListAsync(cancellationToken);

    private static async Task<List<FinancialAdjustment>> LoadAdjustmentsForLogAsync(
        PaymentsDbContext paymentsDbContext,
        MainPaymentLog log,
        CancellationToken cancellationToken) =>
        await paymentsDbContext.FinancialAdjustments
            .Where(value => log.MerchantId.HasValue &&
                value.MerchantId == log.MerchantId.Value &&
                (!value.OperationId.HasValue || value.OperationId == log.OperationId))
            .OrderByDescending(value => value.CreatedAt)
            .ToListAsync(cancellationToken);

    private static async Task<IResult> ListFinancialAdjustmentsAsync(
        Guid? merchantId,
        Guid? operationId,
        PaymentsDbContext paymentsDbContext,
        IdentityDbContext identityDbContext,
        OperationsDbContext operationsDbContext,
        CancellationToken cancellationToken,
        bool? pendingOnly = null,
        bool? actionableOnly = null)
    {
        var query = paymentsDbContext.FinancialAdjustments.AsQueryable();
        if (merchantId.HasValue)
        {
            query = query.Where(adjustment => adjustment.MerchantId == merchantId.Value);
        }
        if (operationId.HasValue)
        {
            query = query.Where(adjustment => adjustment.OperationId == operationId.Value);
        }
        if (pendingOnly == true)
        {
            query = query.Where(adjustment => adjustment.Status == PendingApproval);
        }
        if (actionableOnly == true)
        {
            // Approval inboxes must retain approved return cash refunds until
            // their payout is recorded.  Filtering only PendingApproval made
            // a valid approved refund disappear with no UI path to finish it.
            query = query.Where(adjustment => adjustment.Status == PendingApproval ||
                (adjustment.AdjustmentType == CashRefund && adjustment.Status == "Approved"));
        }

        var rows = await query
            .OrderByDescending(adjustment => adjustment.CreatedAt)
            .Take(200)
            .ToListAsync(cancellationToken);
        var operationIds = rows.Where(value => value.OperationId.HasValue).Select(value => value.OperationId!.Value).Distinct().ToArray();
        var operationNumbers = operationIds.Length == 0
            ? new Dictionary<Guid, string>()
            : await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(value => operationIds.Contains(value.Id))
                .ToDictionaryAsync(value => value.Id, value => value.OperationNumber, cancellationToken);
        var userLookup = await LoadUserLookupAsync(identityDbContext, rows, cancellationToken);
        var responses = rows.Select(adjustment => ToAdjustmentResponse(adjustment, userLookup,
            adjustment.OperationId is { } linkedId ? operationNumbers.GetValueOrDefault(linkedId) : null)).ToList();

        return Results.Ok(responses);
    }

    private static async Task<IResult> ListReturnEntitlementsAsync(
        string? status,
        Guid? merchantId,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        IdentityDbContext identityDbContext,
        CancellationToken cancellationToken)
    {
        var query = paymentsDbContext.ReturnEntitlements.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(value => value.Status == status.Trim());
        if (merchantId.HasValue)
            query = query.Where(value => value.MerchantId == merchantId.Value);

        var entitlements = await query.OrderBy(value => value.Status).ThenByDescending(value => value.CreatedAt).ToListAsync(cancellationToken);
        var returnOpIds = entitlements.Select(value => value.ReturnOperationId).Distinct().ToArray();
        var changeOperationIds = returnOpIds.Length == 0
            ? new HashSet<Guid>()
            : (await operationsDbContext.OperationLogs.AsNoTracking()
                .Where(op => returnOpIds.Contains(op.Id) && op.OperationType == "Change")
                .Select(op => op.Id)
                .ToListAsync(cancellationToken)).ToHashSet();
        if (changeOperationIds.Count > 0)
            entitlements = entitlements.Where(value => !changeOperationIds.Contains(value.ReturnOperationId)).ToList();
        var entitlementIds = entitlements.Select(value => value.Id).ToArray();
        var waiverRows = entitlementIds.Length == 0
            ? []
            : await paymentsDbContext.ReturnEntitlementWaivers.AsNoTracking()
                .Where(value => entitlementIds.Contains(value.ReturnEntitlementId))
                .OrderBy(value => value.RequestedAt)
                .ToListAsync(cancellationToken);
        var approvedRefundsAwaitingPayout = entitlementIds.Length == 0
            ? new Dictionary<Guid, decimal>()
            : await paymentsDbContext.FinancialAdjustments.AsNoTracking()
                .Where(value => value.ReturnEntitlementId.HasValue && entitlementIds.Contains(value.ReturnEntitlementId.Value) &&
                    value.AdjustmentType == CashRefund && value.Status == "Approved")
                .GroupBy(value => value.ReturnEntitlementId!.Value)
                .Select(group => new { ReturnEntitlementId = group.Key, Amount = group.Sum(value => value.Amount) })
                .ToDictionaryAsync(value => value.ReturnEntitlementId, value => value.Amount, cancellationToken);
        var userIds = waiverRows.SelectMany(value => new Guid?[] { value.RequestedBy, value.ReviewedBy }).Where(value => value.HasValue).Select(value => value!.Value).Distinct().ToArray();
        var userNames = userIds.Length == 0 ? new Dictionary<Guid, string>() : await identityDbContext.Users.AsNoTracking()
            .Where(value => userIds.Contains(value.Id)).ToDictionaryAsync(value => value.Id, value => value.FullName ?? value.Username ?? value.Id.ToString(), cancellationToken);
        var sourceOperationIds = entitlements.Where(value => value.OriginalSaleOperationId.HasValue)
            .Select(value => value.OriginalSaleOperationId!.Value).Distinct().ToArray();
        var paymentStates = sourceOperationIds.Length == 0
            ? new Dictionary<Guid, (string Status, decimal TotalAmount, decimal AmountPaid)>()
            : await paymentsDbContext.MainPaymentLogs.AsNoTracking()
                .Where(value => sourceOperationIds.Contains(value.OperationId) && !value.IsDeleted)
                .Select(value => new { value.OperationId, value.Status, value.TotalAmount, value.AmountPaid })
                .ToDictionaryAsync(value => value.OperationId, value => (value.Status, value.TotalAmount, value.AmountPaid), cancellationToken);
        var rows = entitlements.Select(value =>
        {
            (string Status, decimal TotalAmount, decimal AmountPaid)? paymentState = null;
            if (value.OriginalSaleOperationId is { } sourceId && paymentStates.TryGetValue(sourceId, out var sourcePaymentState))
                paymentState = sourcePaymentState;
            // Do not infer a value for genuinely value-less legacy records.  A
            // recorded return value, however, is payable in its normal return
            // settlement scope; it must not be converted into a separate
            // valuation workflow merely because the return is unlinked.
            var normalAmount = value.NormalAmount;
            var sourceSettled = value.SourceSettledAmount;
            var valuationScope = value.BeneficiaryKind == "Merchant" ? "MerchantAccount" : "OtherPayments";
            var accountSettled = valuationScope == "MerchantAccount" ? value.MerchantAccountSettledAmount : value.OtherPaymentsSettledAmount;
            var recordedAmount = Math.Max(0m, normalAmount + value.ExceptionAmount);
            var approvedWaivers = waiverRows.Where(row => row.ReturnEntitlementId == value.Id && row.Status == "Approved").ToList();
            var sourceWaived = approvedWaivers.Where(row => row.Scope == "SourceOperation").Sum(row => row.Amount);
            var accountWaived = approvedWaivers.Where(row => row.Scope == valuationScope).Sum(row => row.Amount);
            var sourceReserved = value.ReservedScope == "SourceOperation" ? value.ReservedAmount : 0m;
            var accountReserved = value.ReservedScope == valuationScope ? value.ReservedAmount : 0m;
            var hasUnambiguousAmount = recordedAmount > 0m && !IsLegacyReturnEntitlementAmbiguous(value);
            var thisEntitlementWaivers = waiverRows.Where(row => row.ReturnEntitlementId == value.Id).ToList();
            var totalSettled = sourceSettled + value.MerchantAccountSettledAmount + value.OtherPaymentsSettledAmount;
            var totalWaived = approvedWaivers.Sum(row => row.Amount);
            var available = hasUnambiguousAmount && value.Status != "Cancelled"
                ? Math.Max(0m, recordedAmount - totalSettled - totalWaived - value.ReservedAmount)
                : 0m;
            var sourceAvailable = value.OriginalSaleOperationId.HasValue ? available : 0m;
            // Both merchant scopes draw from the same remaining entitlement.
            // Account-level reduction can include the merchant opening balance.
            var scopeAvailable = value.BeneficiaryKind == "Merchant" || !value.OriginalSaleOperationId.HasValue ? available : 0m;
            var unvaluedException = 0m;
            return new ReturnEntitlementResponse(
                value.Id, value.ReturnOperationId, value.OriginalSaleOperationId, value.MerchantId,
                value.BeneficiaryKind, value.BuyerName, value.PaymentTrack, value.OriginalPaymentReference,
                normalAmount, value.ExceptionAmount, value.ReservedAmount, value.SettledAmount,
                available,
                PaymentReadState.EffectiveReturnEntitlementStatus(value), value.Notes, value.CreatedAt,
                sourceAvailable, unvaluedException,
                paymentState?.Status,
                paymentState.HasValue ? Math.Max(0m, paymentState.Value.TotalAmount - paymentState.Value.AmountPaid) : null,
                sourceAvailable, scopeAvailable, scopeAvailable, unvaluedException,
                sourceAvailable, scopeAvailable, sourceReserved + accountReserved, totalSettled,
                totalWaived, waiverRows.Where(row => row.ReturnEntitlementId == value.Id && row.Status == "PendingReview").Sum(row => row.Amount),
                value.ReservedScope,
                thisEntitlementWaivers.Select(row => new ReturnEntitlementWaiverResponse(row.Id, row.Scope, row.Amount, row.Reason, row.Status,
                    row.RequestedBy, userNames.GetValueOrDefault(row.RequestedBy), row.RequestedAt, row.ReviewedBy,
                    row.ReviewedBy.HasValue ? userNames.GetValueOrDefault(row.ReviewedBy.Value) : null, row.ReviewedAt, row.RejectionReason)).ToList(),
                !hasUnambiguousAmount,
                sourceSettled, accountSettled, sourceWaived, accountWaived,
                approvedRefundsAwaitingPayout.GetValueOrDefault(value.Id),
                PaymentReadState.RemainingSettlement(value, totalWaived));
        }).ToList();
        return Results.Ok(rows);
    }

    private static async Task<IResult> RecordFailedDeliveryGatewayRefundAsync(
        Guid id,
        FailedDeliveryGatewayRefundRequest request,
        PaymentsDbContext paymentsDbContext,
        PaymentIdempotencyService paymentIdempotencyService,
        ICurrentUser currentUser,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(
            idempotencyKey, $"POST /api/v1/payments/return-entitlements/{id}/gateway-refunds", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (!IsReturnEntitlementFinanceActor(currentUser))
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Forbid());

        var refundReference = request.RefundReference?.Trim();
        var validationErrors = new Dictionary<string, string[]>();
        if (request.Amount <= 0m) validationErrors[nameof(request.Amount)] = ["Refund amount must be greater than zero."];
        if (string.IsNullOrWhiteSpace(refundReference)) validationErrors[nameof(request.RefundReference)] = ["The provider refund reference is required."];
        if (validationErrors.Count > 0)
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(validationErrors));

        ReturnEntitlement? entitlement = null;
        IResult? failure = null;
        var now = clock.EgyptNow;
        var actorId = currentUser.UserId ?? Guid.Empty;
        var settledStatus = "Held";
        await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            entitlement = await LoadReturnEntitlementForUpdateAsync(id, paymentsDbContext, cancellationToken);
            if (entitlement is null) { failure = Results.NotFound(); return; }
            if (entitlement.PaymentTrack != FailedDeliveryReturnFinanceRepairService.GatewayRefundReviewPaymentTrack ||
                !entitlement.OriginalSaleOperationId.HasValue || string.IsNullOrWhiteSpace(entitlement.OriginalPaymentReference))
            {
                failure = Results.Conflict(new { code = "gateway-refund-review-required", detail = "This record is not a verified failed-delivery gateway refund review." });
                return;
            }
            if (PaymentReadState.EffectiveReturnEntitlementStatus(entitlement) is "Cancelled" or "Settled" or "NoSettlementRequired")
            {
                failure = Results.Conflict(new { code = "gateway-refund-already-closed", detail = "This gateway refund review is already closed." });
                return;
            }
            if (await paymentsDbContext.PaymentAuditEvents.AnyAsync(value =>
                    value.Action == "FailedDeliveryGatewayRefundRecorded" && value.CorrelationId == refundReference,
                    cancellationToken))
            {
                failure = Results.Conflict(new { code = "gateway-refund-reference-already-recorded", detail = "This provider refund reference is already recorded." });
                return;
            }

            var activeWaivers = await paymentsDbContext.ReturnEntitlementWaivers.AsNoTracking()
                .Where(value => value.ReturnEntitlementId == entitlement.Id && (value.Status == "Approved" || value.Status == "PendingReview"))
                .SumAsync(value => (decimal?)value.Amount, cancellationToken) ?? 0m;
            var available = Math.Max(0m,
                entitlement.NormalAmount + entitlement.ExceptionAmount - entitlement.SettledAmount - entitlement.ReservedAmount - activeWaivers);
            if (request.Amount > available)
            {
                failure = Results.Conflict(new { code = "gateway-refund-cap-exceeded", availableAmount = available });
                return;
            }

            var previousStatus = entitlement.Status;
            entitlement.SettledAmount += request.Amount;
            entitlement.SourceSettledAmount += request.Amount;
            settledStatus = entitlement.SettledAmount >= entitlement.NormalAmount + entitlement.ExceptionAmount ? "Settled" : "Held";
            entitlement.Status = settledStatus;
            entitlement.UpdatedBy = actorId;
            entitlement.UpdatedAt = now;
            var refundEventId = Guid.NewGuid();
            paymentsDbContext.PaymentAuditEvents.Add(new PaymentAuditEvent
            {
                Id = refundEventId,
                Action = "FailedDeliveryGatewayRefundRecorded",
                PreviousStatus = previousStatus,
                NewStatus = settledStatus,
                MerchantId = entitlement.MerchantId,
                OperationId = entitlement.OriginalSaleOperationId,
                ActorId = actorId,
                OccurredAt = now,
                Amount = request.Amount,
                PaymentMethod = "GatewayRefund",
                Reason = request.Notes?.Trim(),
                CorrelationId = refundReference,
                IdempotencyKey = idempotencyKey?.Trim(),
                DataJson = JsonSerializer.Serialize(new
                {
                    entitlementId = entitlement.Id,
                    originalPaymentReference = entitlement.OriginalPaymentReference,
                    refundReference,
                    amount = request.Amount
                })
            });
            if (settledStatus == "Settled" && entitlement.OriginalSaleOperationId is { } gatewaySaleId)
            {
                var saleLogId = await paymentsDbContext.MainPaymentLogs.AsNoTracking()
                    .Where(value => value.OperationId == gatewaySaleId && !value.IsDeleted)
                    .Select(value => (Guid?)value.Id)
                    .FirstOrDefaultAsync(cancellationToken);
                var saleLog = saleLogId.HasValue ? await LoadPaymentLogForUpdateAsync(saleLogId.Value, paymentsDbContext, cancellationToken) : null;
                if (saleLog is not null)
                    FailedDeliveryReturnFinanceRepairService.CloseLogAfterSettlement(paymentsDbContext, saleLog, entitlement, now, actorId);
            }
            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
        }, cancellationToken);

        if (failure is not null) return await PaymentIdempotencyService.AbortAsync(idempotency, failure);
        var response = new ReturnEntitlementSettlementResponse(
            entitlement!.Id, settledStatus, entitlement.ReservedAmount, entitlement.SettledAmount, null, null, settledStatus);
        return await paymentIdempotencyService.CompleteAsync(idempotency, response, StatusCodes.Status201Created, cancellationToken);
    }

    private static async Task<IResult> ReserveReturnEntitlementAsync(
        Guid id,
        ReturnEntitlementReservationRequest request,
        PaymentsDbContext paymentsDbContext,
        ICurrentUser currentUser,
        IClock clock,
        CancellationToken cancellationToken)
    {
        if (!IsReturnEntitlementFinanceActor(currentUser)) return Results.Forbid();
        // A reservation without a linked reviewed Payments record is not a
        // settlement workflow. Keep the legacy route closed to prevent callers
        // from treating a held amount as paid.
        return Results.Conflict(new { code = "return-entitlement-settlement-link-required", detail = "Create a settlement from the return entitlement so it enters the existing Finance review and payout workflow." });
    }

    private static async Task<IResult> ValueReturnEntitlementAsync(Guid id, ReturnEntitlementValuationRequest request, PaymentsDbContext paymentsDbContext, IdentityDbContext identityDbContext, PaymentIdempotencyService paymentIdempotencyService, ICurrentUser currentUser, IClock clock, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/return-entitlements/{id}/valuations", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (!IsReturnEntitlementFinanceActor(currentUser)) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Forbid());
        if (request.Amount <= 0m || string.IsNullOrWhiteSpace(request.VerbalPrincipalName) || string.IsNullOrWhiteSpace(request.Notes) || NormalizeReturnSettlementScope(request.Scope) is null)
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["A positive valuation amount, explicit scope, principal name, and note are required."] }));
        var actorId = currentUser.UserId ?? Guid.Empty;
        ReturnEntitlementValuation? valuation = null;
        IResult? failure = null;
        await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            // The entitlement row lock remains held through cap calculation and
            // insert, serializing concurrent valuation requests for this return.
            var entitlement = await LoadReturnEntitlementForUpdateAsync(id, paymentsDbContext, cancellationToken);
            if (entitlement is null) { failure = Results.NotFound(); return; }
            if (entitlement.NormalAmount <= 0m || IsLegacyReturnEntitlementAmbiguous(entitlement))
            {
                failure = Results.Conflict(new { code = "return-entitlement-legacy-review-required", detail = "This legacy return has no unambiguous recorded value and is held for Finance review." });
                return;
            }
            var valuationScope = NormalizeReturnSettlementScope(request.Scope)!;
            if ((valuationScope == "MerchantAccount" && (entitlement.BeneficiaryKind != "Merchant" || !entitlement.MerchantId.HasValue)) ||
                (valuationScope == "OtherPayments" && entitlement.BeneficiaryKind != "Anonymous") || valuationScope == "SourceOperation")
            {
                failure = Results.Conflict(new { code = "return-entitlement-valuation-scope-invalid", detail = "MerchantAccount valuation is for merchant returns; OtherPayments valuation is for anonymous returns." });
                return;
            }
            var maximum = entitlement.OriginalSaleOperationId.HasValue ? entitlement.ExceptionAmount : entitlement.NormalAmount + entitlement.ExceptionAmount;
            var valued = await paymentsDbContext.ReturnEntitlementValuations.AsNoTracking().Where(value => value.ReturnEntitlementId == entitlement.Id && value.Scope == valuationScope).SumAsync(value => (decimal?)value.Amount, cancellationToken) ?? 0m;
            var reservedOrWaived = await paymentsDbContext.ReturnEntitlementWaivers.AsNoTracking()
                .Where(value => value.ReturnEntitlementId == entitlement.Id && value.Scope == valuationScope && (value.Status == "Approved" || value.Status == "PendingReview"))
                .SumAsync(value => (decimal?)value.Amount, cancellationToken) ?? 0m;
            if (request.Amount > maximum - valued - reservedOrWaived)
            {
                failure = Results.Conflict(new { code = "return-entitlement-valuation-cap-exceeded", detail = "The valuation exceeds the remaining return amount for this scope." });
                return;
            }
            var actor = await identityDbContext.Users.AsNoTracking().Where(value => value.Id == actorId).Select(value => new { value.FullName, value.Username }).SingleOrDefaultAsync(cancellationToken);
            var principalName = string.IsNullOrWhiteSpace(actor?.FullName) ? actor?.Username : actor.FullName;
            if (!string.Equals(principalName, request.VerbalPrincipalName.Trim(), StringComparison.Ordinal))
            {
                failure = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.VerbalPrincipalName)] = ["Verbal principal name must match the signed-in Finance actor."] });
                return;
            }
            valuation = new ReturnEntitlementValuation { Id = Guid.NewGuid(), ReturnEntitlementId = entitlement.Id, Scope = valuationScope, Amount = request.Amount, PrincipalName = principalName!, Note = request.Notes.Trim(), ActorId = actorId, ValuedAt = clock.EgyptNow, IdempotencyKey = idempotencyKey?.Trim() };
            paymentsDbContext.ReturnEntitlementValuations.Add(valuation);
            entitlement.UpdatedAt = valuation.ValuedAt;
            entitlement.UpdatedBy = actorId;
            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
        }, cancellationToken);
        if (failure is not null) return await PaymentIdempotencyService.AbortAsync(idempotency, failure);
        return await paymentIdempotencyService.CompleteAsync(idempotency, valuation, StatusCodes.Status201Created, cancellationToken);
    }

    private static async Task<IResult> RequestReturnEntitlementWaiverAsync(Guid id, ReturnEntitlementWaiverRequest request,
        PaymentsDbContext paymentsDbContext, ICurrentUser currentUser, PaymentIdempotencyService idempotencyService,
        HttpContext httpContext, IClock clock, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await idempotencyService.StartAsync(idempotencyKey,
            $"POST /api/v1/payments/return-entitlements/{id}/waivers", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (!IsReturnEntitlementFinanceActor(currentUser)) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Forbid());
        var scope = NormalizeReturnSettlementScope(request.Scope);
        if (request.Amount <= 0m || string.IsNullOrWhiteSpace(request.Reason) || scope is null)
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["A positive amount, explicit scope, and reason are required."] }));
        var actorId = currentUser.UserId ?? Guid.Empty;
        IResult? failure = null;
        ReturnEntitlementWaiver? waiver = null;
        var now = clock.EgyptNow;
        await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            var entitlement = await LoadReturnEntitlementForUpdateAsync(id, paymentsDbContext, cancellationToken);
            if (entitlement is null) { failure = Results.NotFound(); return; }
            if (entitlement.NormalAmount <= 0m) { failure = Results.Conflict(new { code = "return-entitlement-legacy-review-required", detail = "This legacy return has no unambiguous recorded value and is held for Finance review." }); return; }
            if (!IsReturnEntitlementScopeValid(entitlement, scope)) { failure = Results.Conflict(new { code = "return-entitlement-scope-invalid", scope, detail = "The selected waiver scope is not available for this return." }); return; }
            var available = await GetReturnEntitlementScopeAvailableAsync(entitlement, scope, paymentsDbContext, cancellationToken);
            if (request.Amount > available) { failure = Results.Conflict(new { code = "return-entitlement-waiver-cap-exceeded", scope, availableAmount = available }); return; }
            waiver = new ReturnEntitlementWaiver
            {
                Id = Guid.NewGuid(),
                ReturnEntitlementId = id,
                Scope = scope,
                Amount = request.Amount,
                Reason = request.Reason.Trim(),
                Status = "PendingReview",
                RequestedBy = actorId,
                RequestedAt = now,
                IdempotencyKey = idempotencyKey?.Trim()
            };
            paymentsDbContext.ReturnEntitlementWaivers.Add(waiver);
            entitlement.UpdatedBy = actorId;
            entitlement.UpdatedAt = now;
            AddPaymentWorkflowAudit(paymentsDbContext, "ReturnEntitlementWaiverRequested", entitlement.Status, "WaiverPendingReview",
                entitlement.MerchantId, entitlement.ReturnOperationId, null, waiver.Id, actorId, now, request.Amount, scope,
                request.Reason.Trim(), httpContext, idempotencyKey, new { entitlementId = entitlement.Id, waiverId = waiver.Id, scope });
            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
        }, cancellationToken);
        if (failure is not null) return await PaymentIdempotencyService.AbortAsync(idempotency, failure);
        return await idempotencyService.CompleteAsync(idempotency, waiver, StatusCodes.Status201Created, cancellationToken);
    }

    private static async Task<IResult> ApproveReturnEntitlementWaiverAsync(Guid waiverId, PaymentsDbContext paymentsDbContext,
        ICurrentUser currentUser, PaymentIdempotencyService idempotencyService, HttpContext httpContext, IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey, CancellationToken cancellationToken)
    {
        await using var idempotency = await idempotencyService.StartAsync(idempotencyKey,
            $"POST /api/v1/payments/return-entitlement-waivers/{waiverId}/approve", new { waiverId }, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (!IsReturnEntitlementWaiverReviewer(currentUser)) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Forbid());
        var actorId = currentUser.UserId ?? Guid.Empty;
        ReturnEntitlementWaiver? waiver = null;
        IResult? failure = null;
        var now = clock.EgyptNow;
        await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            waiver = paymentsDbContext.Database.IsRelational()
                ? await paymentsDbContext.ReturnEntitlementWaivers.FromSqlInterpolated($"select * from payments.return_entitlement_waivers where id = {waiverId} for update").SingleOrDefaultAsync(cancellationToken)
                : await paymentsDbContext.ReturnEntitlementWaivers.SingleOrDefaultAsync(value => value.Id == waiverId, cancellationToken);
            if (waiver is null) { failure = Results.NotFound(); return; }
            var entitlement = await LoadReturnEntitlementForUpdateAsync(waiver.ReturnEntitlementId, paymentsDbContext, cancellationToken);
            if (entitlement is null) { failure = Results.NotFound(); return; }
            if (waiver.Status != "PendingReview") { failure = Results.Conflict(new { code = "return-entitlement-waiver-already-decided", status = waiver.Status }); return; }
            if (waiver.RequestedBy == actorId && LenseeRoles.Normalize(currentUser.Role) != LenseeRoles.Accountant) { failure = Results.Forbid(); return; }
            var available = await GetReturnEntitlementScopeAvailableAsync(entitlement, waiver.Scope, paymentsDbContext, cancellationToken, waiver.Id);
            if (waiver.Amount > available) { failure = Results.Conflict(new { code = "return-entitlement-waiver-cap-changed", scope = waiver.Scope, availableAmount = available }); return; }
            waiver.Status = "Approved";
            waiver.ReviewedBy = actorId;
            waiver.ReviewedAt = now;
            entitlement.UpdatedBy = actorId;
            entitlement.UpdatedAt = now;
            AddPaymentWorkflowAudit(paymentsDbContext, "ReturnEntitlementWaiverApproved", "PendingReview", "Approved", entitlement.MerchantId,
                entitlement.ReturnOperationId, null, waiver.Id, actorId, now, waiver.Amount, waiver.Scope, null, httpContext, idempotencyKey,
                new { entitlementId = entitlement.Id, waiverId = waiver.Id, waiver.Scope, requesterId = waiver.RequestedBy });
            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
        }, cancellationToken);
        if (failure is not null) return await PaymentIdempotencyService.AbortAsync(idempotency, failure);
        return await idempotencyService.CompleteAsync(idempotency, waiver, StatusCodes.Status200OK, cancellationToken);
    }

    private static async Task<IResult> RejectReturnEntitlementWaiverAsync(Guid waiverId, ReturnEntitlementWaiverDecisionRequest request,
        PaymentsDbContext paymentsDbContext, ICurrentUser currentUser, PaymentIdempotencyService idempotencyService,
        HttpContext httpContext, IClock clock, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await idempotencyService.StartAsync(idempotencyKey,
            $"POST /api/v1/payments/return-entitlement-waivers/{waiverId}/reject", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (!IsReturnEntitlementWaiverReviewer(currentUser)) return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Forbid());
        if (string.IsNullOrWhiteSpace(request.Reason)) return await PaymentIdempotencyService.AbortAsync(idempotency,
            Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Reason)] = ["A rejection reason is required."] }));
        var actorId = currentUser.UserId ?? Guid.Empty;
        ReturnEntitlementWaiver? waiver = null;
        IResult? failure = null;
        var now = clock.EgyptNow;
        await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
        {
            waiver = paymentsDbContext.Database.IsRelational()
                ? await paymentsDbContext.ReturnEntitlementWaivers.FromSqlInterpolated($"select * from payments.return_entitlement_waivers where id = {waiverId} for update").SingleOrDefaultAsync(cancellationToken)
                : await paymentsDbContext.ReturnEntitlementWaivers.SingleOrDefaultAsync(value => value.Id == waiverId, cancellationToken);
            if (waiver is null) { failure = Results.NotFound(); return; }
            var entitlement = await LoadReturnEntitlementForUpdateAsync(waiver.ReturnEntitlementId, paymentsDbContext, cancellationToken);
            if (entitlement is null) { failure = Results.NotFound(); return; }
            if (waiver.Status != "PendingReview") { failure = Results.Conflict(new { code = "return-entitlement-waiver-already-decided", status = waiver.Status }); return; }
            if (waiver.RequestedBy == actorId && LenseeRoles.Normalize(currentUser.Role) != LenseeRoles.Accountant) { failure = Results.Forbid(); return; }
            waiver.Status = "Rejected";
            waiver.ReviewedBy = actorId;
            waiver.ReviewedAt = now;
            waiver.RejectionReason = request.Reason.Trim();
            entitlement.UpdatedBy = actorId;
            entitlement.UpdatedAt = now;
            AddPaymentWorkflowAudit(paymentsDbContext, "ReturnEntitlementWaiverRejected", "PendingReview", "Rejected", entitlement.MerchantId,
                entitlement.ReturnOperationId, null, waiver.Id, actorId, now, waiver.Amount, waiver.Scope, request.Reason.Trim(), httpContext,
                idempotencyKey, new { entitlementId = entitlement.Id, waiverId = waiver.Id, waiver.Scope, requesterId = waiver.RequestedBy });
            await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
        }, cancellationToken);
        if (failure is not null) return await PaymentIdempotencyService.AbortAsync(idempotency, failure);
        return await idempotencyService.CompleteAsync(idempotency, waiver, StatusCodes.Status200OK, cancellationToken);
    }

    private static bool IsReturnEntitlementScopeValid(ReturnEntitlement entitlement, string scope) => scope switch
    {
        "SourceOperation" => entitlement.OriginalSaleOperationId.HasValue,
        "MerchantAccount" => entitlement.BeneficiaryKind == "Merchant" && entitlement.MerchantId.HasValue,
        "OtherPayments" => entitlement.BeneficiaryKind == "Anonymous",
        _ => false
    };

    private static bool IsLegacyReturnEntitlementAmbiguous(ReturnEntitlement entitlement) =>
        PaymentReadState.IsLegacyReturnEntitlementAmbiguous(entitlement);

    private static async Task<decimal> GetReturnEntitlementScopeAvailableAsync(ReturnEntitlement entitlement, string scope,
        PaymentsDbContext paymentsDbContext, CancellationToken cancellationToken, Guid? excludingPendingWaiverId = null)
    {
        var valuations = await paymentsDbContext.ReturnEntitlementValuations.AsNoTracking()
            .Where(value => value.ReturnEntitlementId == entitlement.Id).ToListAsync(cancellationToken);
        var waiverQuery = paymentsDbContext.ReturnEntitlementWaivers.AsNoTracking()
            .Where(value => value.ReturnEntitlementId == entitlement.Id);
        if (excludingPendingWaiverId.HasValue) waiverQuery = waiverQuery.Where(value => value.Id != excludingPendingWaiverId.Value);
        var waivers = await waiverQuery.ToListAsync(cancellationToken);
        return BuildReturnEntitlementScopeAvailable(entitlement, scope, valuations, waivers);
    }

    private static decimal BuildReturnEntitlementScopeAvailable(ReturnEntitlement entitlement, string scope,
        IReadOnlyCollection<ReturnEntitlementValuation> valuations, IReadOnlyCollection<ReturnEntitlementWaiver> waivers)
    {
        if (entitlement.NormalAmount <= 0m || IsLegacyReturnEntitlementAmbiguous(entitlement) || !IsReturnEntitlementScopeValid(entitlement, scope)) return 0m;
        var pool = scope == "SourceOperation" ? entitlement.NormalAmount : valuations.Where(value => value.Scope == scope).Sum(value => value.Amount);
        var settled = scope switch
        {
            "SourceOperation" => entitlement.SourceSettledAmount,
            "MerchantAccount" => entitlement.MerchantAccountSettledAmount,
            _ => entitlement.OtherPaymentsSettledAmount
        };
        var waived = waivers.Where(value => value.Scope == scope && value.Status is "Approved" or "PendingReview").Sum(value => value.Amount);
        var reserved = entitlement.ReservedScope == scope ? entitlement.ReservedAmount : 0m;
        return Math.Max(0m, pool - settled - waived - reserved);
    }

    private static async Task<IResult> CreateReturnEntitlementSettlementAsync(
        Guid id,
        ReturnEntitlementSettlementRequest request,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        FinanceDbContext financeDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        MerchantAccountService merchantAccountService,
        PaymentIdempotencyService paymentIdempotencyService,
        ICurrentUser currentUser,
        HttpContext httpContext,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(
            idempotencyKey, $"POST /api/v1/payments/return-entitlements/{id}/settlements", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (!IsReturnEntitlementFinanceActor(currentUser)) return Results.Forbid();
        if (request.Amount <= 0m)
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["Settlement amount must be greater than zero."] }));

        var method = NormalizeReturnSettlementMethod(request.SettlementMethod);
        if (method is null)
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.SettlementMethod)] = ["Choose BalanceReduction, CashRefund, CashHandToHand, BankTransfer, or Wallet."] }));
        var settlementScope = NormalizeReturnSettlementScope(request.SettlementScope);
        if (settlementScope is null)
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.SettlementScope)] = ["An explicit scope is required: SourceOperation, MerchantAccount, or OtherPayments."] }));

        if (method is "CashHandToHand" or "BankTransfer" or "Wallet")
        {
            var accountError = await ValidateReceivingAccountAsync(financeDbContext, request.FinanceAccountId, method, cancellationToken);
            if (accountError is not null)
                return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.FinanceAccountId)] = [accountError] }));
            if (MerchantAccountService.RequiresTransactionReference(method) && string.IsNullOrWhiteSpace(request.TransactionReference))
                return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransactionReference)] = ["An electronic payout requires its transaction reference."] }));
            if (ValidateRefundTransferFee(method, request.TransferFeeAmount) is { } feeError)
                return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransferFeeAmount)] = [feeError] }));
        }
        if (method == CashRefund)
        {
            var refundMethod = NormalizeMovementMethod(request.RefundPaymentMethod);
            if (refundMethod is null)
                return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.RefundPaymentMethod)] = ["Choose CashHandToHand, BankTransfer, or Wallet for the cash refund."] }));
            var accountError = await ValidateReceivingAccountAsync(financeDbContext, request.FinanceAccountId, refundMethod, cancellationToken);
            if (accountError is not null)
                return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.FinanceAccountId)] = [accountError.Replace("collection form", "cash refund")] }));
            if (MerchantAccountService.RequiresTransactionReference(refundMethod) && string.IsNullOrWhiteSpace(request.TransactionReference))
                return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransactionReference)] = ["An electronic cash refund requires its transaction reference."] }));
            if (ValidateRefundTransferFee(refundMethod, request.TransferFeeAmount) is { } feeError)
                return await PaymentIdempotencyService.AbortAsync(idempotency, Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransferFeeAmount)] = [feeError] }));
        }

        ReturnEntitlement? entitlement = null;
        FinancialAdjustment? adjustment = null;
        CashRecord? cashRecord = null;
        IResult? failure = null;
        var now = clock.EgyptNow;
        var actorId = currentUser.UserId ?? Guid.Empty;
        try
        {
            await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
            {
                entitlement = paymentsDbContext.Database.IsRelational()
                    ? await paymentsDbContext.ReturnEntitlements.FromSqlInterpolated($"select * from payments.return_entitlements where id = {id} for update").SingleOrDefaultAsync(cancellationToken)
                    : await paymentsDbContext.ReturnEntitlements.SingleOrDefaultAsync(value => value.Id == id, cancellationToken);
                if (entitlement is null) { failure = Results.NotFound(); return; }
                if (PaymentReadState.EffectiveReturnEntitlementStatus(entitlement) is "Settled" or "Cancelled" or "NoSettlementRequired")
                {
                    failure = Results.Conflict(new { code = "return-entitlement-not-available", detail = "This return entitlement already has an active settlement or is closed." });
                    return;
                }
                if (entitlement.NormalAmount + entitlement.ExceptionAmount <= 0m || IsLegacyReturnEntitlementAmbiguous(entitlement))
                {
                    failure = Results.Conflict(new { code = "return-entitlement-legacy-review-required", detail = "This legacy return has no unambiguous recorded value and is held for Finance review." });
                    return;
                }
                var validScope = settlementScope switch
                {
                    "SourceOperation" => entitlement.OriginalSaleOperationId.HasValue,
                    "MerchantAccount" => entitlement.BeneficiaryKind == "Merchant" && entitlement.MerchantId.HasValue,
                    "OtherPayments" => entitlement.BeneficiaryKind == "Anonymous",
                    _ => false
                };
                if (!validScope)
                {
                    failure = Results.Conflict(new { code = "return-entitlement-scope-invalid", detail = "The selected settlement scope is not available for this return beneficiary/source." });
                    return;
                }
                // Preserve legacy SourceOperation payloads, but merchant money
                // always posts to the shared account FIFO projection. The source
                // sale remains in entitlement/audit references only.
                if (entitlement.BeneficiaryKind == "Merchant" && entitlement.MerchantId.HasValue)
                    settlementScope = "MerchantAccount";
                var isGatewayRefundReview = string.Equals(entitlement.PaymentTrack, FailedDeliveryReturnFinanceRepairService.GatewayRefundReviewPaymentTrack, StringComparison.Ordinal);
                if (isGatewayRefundReview)
                {
                    failure = Results.Conflict(new { code = "failed-delivery-gateway-refund-review-required", detail = "This failed delivery was paid through a gateway or wallet. Process the reversal against the original payment reference; a generic cash payout is not permitted." });
                    return;
                }
                var waiverQuery = paymentsDbContext.ReturnEntitlementWaivers.AsNoTracking()
                    .Where(value => value.ReturnEntitlementId == entitlement.Id);
                var waived = await waiverQuery.Where(value => value.Status == "Approved" || value.Status == "PendingReview")
                    .SumAsync(value => (decimal?)value.Amount, cancellationToken) ?? 0m;
                var settled = entitlement.SourceSettledAmount + entitlement.MerchantAccountSettledAmount + entitlement.OtherPaymentsSettledAmount;
                var recordedAmount = entitlement.NormalAmount + entitlement.ExceptionAmount;
                // Every pending leg reserves its own portion.  The old model
                // only remembered one reservation, which made a 40/60 refund
                // and reduction impossible even though the return still had
                // available value.
                var eligible = Math.Max(0m, recordedAmount - settled - waived - entitlement.ReservedAmount);
                if (request.Amount > eligible)
                {
                    failure = Results.Conflict(new { code = "return-entitlement-scope-cap-exceeded", scope = settlementScope, availableAmount = eligible, detail = $"Only {eligible:0.####} remains payable for this return." });
                    return;
                }
                var source = entitlement.OriginalSaleOperationId is { } originalSaleOperationId
                    ? await LoadOperationForUpdateAsync(originalSaleOperationId, operationsDbContext, cancellationToken)
                    : null;
                var isFailedDeliveryRefundReview = entitlement.PaymentTrack is FailedDeliveryReturnFinanceRepairService.RefundReviewPaymentTrack or FailedDeliveryReturnFinanceRepairService.GatewayRefundReviewPaymentTrack;
                if (entitlement.OriginalSaleOperationId.HasValue && (source is null || source.IsDeleted ||
                    (!IsFinalizedSaleForPayments(source) && !(isFailedDeliveryRefundReview && source.Status == "FailedDelivery"))))
                {
                    failure = Results.Conflict(new { code = "return-entitlement-source-ineligible", detail = "The original sale is not a completed eligible sale." });
                    return;
                }

                MainPaymentLog? log = null;
                if (entitlement.BeneficiaryKind == "Anonymous")
                {
                    if (source is null)
                    {
                        if (settlementScope != "OtherPayments")
                        {
                            failure = Results.Conflict(new { code = "return-entitlement-scope-required", detail = "An unlinked return must use the nonmerchant payout scope." });
                            return;
                        }
                        log = await paymentsDbContext.MainPaymentLogs
                            .FirstOrDefaultAsync(value => value.OperationId == entitlement.ReturnOperationId && !value.IsDeleted, cancellationToken);
                        if (log is null)
                        {
                            log = new MainPaymentLog
                            {
                                Id = Guid.NewGuid(),
                                OperationId = entitlement.ReturnOperationId,
                                TotalAmount = entitlement.NormalAmount + entitlement.ExceptionAmount,
                                AmountPaid = 0m,
                                PaymentMethod = method,
                                Status = PendingAdminReview,
                                InitializedBy = actorId,
                                InitializedAt = now,
                                LastModifiedBy = actorId,
                                LastModifiedAt = now,
                                Notes = "Created from an unlinked return payout request. No source sale or payment was inferred."
                            };
                            paymentsDbContext.MainPaymentLogs.Add(log);
                        }
                    }
                    else
                    {
                        var sourcePaymentLog = await paymentsDbContext.MainPaymentLogs.AsNoTracking()
                            .FirstOrDefaultAsync(value => value.OperationId == source.Id && !value.IsDeleted, cancellationToken);
                        if (sourcePaymentLog is null)
                        {
                            failure = Results.Conflict(new { code = "return-entitlement-payment-source-missing", detail = "The original sale has no Payments record to anchor this payout." });
                            return;
                        }
                        log = await LoadPaymentLogForUpdateAsync(sourcePaymentLog.Id, paymentsDbContext, cancellationToken);
                        if (log is null)
                        {
                            failure = Results.Conflict(new { code = "return-entitlement-payment-source-missing", detail = "The original sale has no Payments record to anchor this payout." });
                            return;
                        }
                        if (entitlement.PaymentTrack == "GatewayOrWallet" && log.Status != PaymentCompleted)
                        {
                            failure = Results.Conflict(new { code = "original-payment-not-reconciled", detail = "Reconcile the original gateway or wallet payment before settling its return." });
                            return;
                        }
                        if (entitlement.PaymentTrack == "COD" && log.Status != PaymentCompleted)
                        {
                            failure = Results.Conflict(new { code = "cod-collection-not-confirmed", detail = "Record and confirm the cash-on-delivery collection before issuing a refund." });
                            return;
                        }
                    }
                }

                if (entitlement.BeneficiaryKind == "Merchant")
                {
                    if (!entitlement.MerchantId.HasValue || settlementScope is not ("SourceOperation" or "MerchantAccount") || method is not ("BalanceReduction" or "CashRefund"))
                    {
                        failure = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.SettlementMethod)] = ["Merchant entitlements use BalanceReduction or CashRefund."] });
                        return;
                    }
                    if (isFailedDeliveryRefundReview && method == CashRefund)
                    {
                        var capacity = await GetFailedDeliveryRefundCapacityAsync(paymentsDbContext, source!.Id, null, cancellationToken);
                        if (request.Amount > Math.Min(eligible, capacity))
                        {
                            failure = Results.Conflict(new { code = "return-entitlement-payment-cap-exceeded", detail = "The requested refund exceeds the confirmed collection for the original failed delivery." });
                            return;
                        }
                    }
                    adjustment = new FinancialAdjustment
                    {
                        // Merchant reductions are obligations against the sold
                        // order, never the physical return document.
                        Id = Guid.NewGuid(),
                        MerchantId = entitlement.MerchantId.Value,
                        OperationId = settlementScope == "SourceOperation" ? entitlement.OriginalSaleOperationId : null,
                        ReturnEntitlementId = entitlement.Id,
                        ReturnSettlementScope = settlementScope,
                        AdjustmentType = method,
                        Amount = request.Amount,
                        Status = PendingApproval,
                        RefundFinanceAccountId = method == CashRefund ? request.FinanceAccountId : null,
                        RefundPaymentMethod = method == CashRefund ? NormalizeMovementMethod(request.RefundPaymentMethod) : null,
                        RefundTransactionReference = method == CashRefund ? request.TransactionReference?.Trim() : null,
                        RefundTransferFeeAmount = method == CashRefund ? request.TransferFeeAmount : null,
                        Notes = request.Notes?.Trim(),
                        CreatedBy = actorId,
                        CreatedAt = now,
                        LineageKind = "SourceLinked"
                    };
                    paymentsDbContext.FinancialAdjustments.Add(adjustment);
                }
                else
                {
                    if (settlementScope is not ("SourceOperation" or "OtherPayments") || method is "BalanceReduction" or "CashRefund" or "GatewayRefund")
                    {
                        failure = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.SettlementMethod)] = ["Anonymous returns require an outgoing cash, bank, or wallet payout method. Gateway refunds are not supported by the current provider integration and remain held."] });
                        return;
                    }
                    if (MerchantAccountService.RequiresTransactionReference(method) && string.IsNullOrWhiteSpace(request.TransactionReference))
                    {
                        failure = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransactionReference)] = ["An electronic payout requires its transaction reference."] });
                        return;
                    }
                    var capacity = source is null
                        ? eligible
                        : isFailedDeliveryRefundReview
                            ? await GetFailedDeliveryRefundCapacityAsync(paymentsDbContext, source.Id, null, cancellationToken)
                            : await GetReturnRefundCapacityAsync(paymentsDbContext, log!, null, cancellationToken);
                    if (request.Amount > Math.Min(eligible, capacity))
                    {
                        failure = Results.Conflict(new { code = "return-entitlement-payment-cap-exceeded", detail = "The requested payout exceeds the normal entitlement or the original sale's refundable payment capacity." });
                        return;
                    }
                    log!.AssignedTo ??= await SelectLeastLoadedAccountantAsync(identityDbContext, paymentsDbContext, cancellationToken);
                    log.AssignedAt ??= log.AssignedTo.HasValue ? now : null;
                    cashRecord = new CashRecord
                    {
                        Id = Guid.NewGuid(),
                        OperationId = source?.Id ?? entitlement.ReturnOperationId,
                        ReturnEntitlementId = entitlement.Id,
                        ReturnSettlementScope = settlementScope,
                        PaymentType = CashRefund,
                        SubType = method,
                        TransactionReference = method == "CashHandToHand" ? $"CASH-{Guid.NewGuid():N}" : request.TransactionReference!.Trim(),
                        FinanceAccountId = request.FinanceAccountId,
                        Amount = request.Amount,
                        TransferFeeAmount = request.TransferFeeAmount,
                        // Cash records use their own workflow constraint; unlike a
                        // main payment log they cannot be PendingAdminReview.
                        // PendingAccountant remains reviewable by the existing
                        // approve/reject endpoint and satisfies chk_cash_status.
                        Status = PendingAccountant,
                        PaymentDate = now,
                        CreatedBy = actorId,
                        Notes = request.Notes?.Trim()
                    };
                    paymentsDbContext.CashRecords.Add(cashRecord);
                    // Keep the original sale payment complete while the separate
                    // return payout is held for review.
                }

                entitlement.ReservedAmount += request.Amount;
                // Kept only as a backward-compatible display hint.  Multiple
                // outstanding legs can legitimately have different scopes.
                entitlement.ReservedScope = entitlement.ReservedScope is null || entitlement.ReservedScope == settlementScope ? settlementScope : "Multiple";
                entitlement.Status = "Reserved";
                entitlement.UpdatedBy = actorId;
                entitlement.UpdatedAt = now;
                entitlement.Notes = string.IsNullOrWhiteSpace(request.Notes) ? entitlement.Notes : request.Notes.Trim();
                AddPaymentWorkflowAudit(paymentsDbContext, "ReturnEntitlementSettlementRequested", "Held", "Reserved", entitlement.MerchantId,
                    source?.Id ?? entitlement.ReturnOperationId, log?.Id, null, actorId, now, request.Amount, method, null, httpContext, idempotencyKey,
                    new { entitlement.Id, adjustmentId = adjustment?.Id, cashRecordId = cashRecord?.Id });
                await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
                await PersistenceBoundary.CommitAsync(identityDbContext, cancellationToken);
            }, cancellationToken, operationsDbContext, financeDbContext, identityDbContext, sharedDbContext);

            if (failure is not null) return await PaymentIdempotencyService.AbortAsync(idempotency, failure);
            var response = new ReturnEntitlementSettlementResponse(
                entitlement!.Id, entitlement.Status, entitlement.ReservedAmount, entitlement.SettledAmount,
                adjustment?.Id, cashRecord?.Id, adjustment?.Status ?? cashRecord?.Status ?? entitlement!.Status);
            return await paymentIdempotencyService.CompleteAsync(idempotency, response, StatusCodes.Status201Created, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "return-entitlement-settlement-concurrency-conflict", detail = "The return entitlement or original payment changed during settlement creation. Reload and retry." }));
        }
        catch (DbUpdateException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "return-entitlement-settlement-save-conflict", detail = "A settlement is already linked or could not be saved." }));
        }
    }

    private static async Task<IResult> CreateFinancialAdjustmentAsync(
        FinancialAdjustmentRequest request,
        PaymentsDbContext paymentsDbContext,
        OperationsDbContext operationsDbContext,
        CrmDbContext crmDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        HttpContext httpContext,
        ICurrentUser currentUser,
        MerchantAccountService merchantAccountService,
        PaymentIdempotencyService paymentIdempotencyService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, "POST /api/v1/payments/adjustments", request, cancellationToken);
        if (idempotency.Result is not null)
        {
            return idempotency.Result;
        }

        if (request.Amount <= 0)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["Amount must be greater than zero."] });
        }
        if (NormalizeAdjustmentType(request.AdjustmentType) is not { } adjustmentType)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.AdjustmentType)] = ["Adjustment type must be AdditionalCharge, BalanceReduction, or CashRefund."] });
        }
        if (adjustmentType == AdditionalCharge && string.IsNullOrWhiteSpace(request.Notes))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Notes)] = ["An additional charge requires a reason."] });
        }
        if (!await crmDbContext.Merchants.AnyAsync(merchant => merchant.Id == request.MerchantId && !merchant.IsDeleted, cancellationToken))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.MerchantId)] = ["Merchant must exist."] });
        }

        var operationReference = request.OperationId?.Trim();
        OperationLog? operation = null;
        if (!string.IsNullOrWhiteSpace(operationReference))
        {
            operation = await ResolveOperationReferenceAsync(operationsDbContext, operationReference, cancellationToken);
            if (operation is null)
                return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.OperationId)] = ["Operation must exist. Use the full operation ID or operation code."] });
            if (operation.ClientId != request.MerchantId)
                return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.OperationId)] = ["Operation must belong to the selected merchant."] });
            if (operation.OperationType is Change or Reserve)
                return Results.Json(new { code = "operation-type-retired", detail = "Historical Change and representative-reserve operations cannot receive new financial adjustments." }, statusCode: StatusCodes.Status410Gone);
            if (operation.OperationType == Return)
                return Results.Conflict(new { code = "return-entitlement-required", detail = "A return adjustment must be created from its held Payments return entitlement, never from a generic Return operation reference." });
        }
        else
        {
            var snapshot = await merchantAccountService.GetSnapshotAsync(request.MerchantId, cancellationToken);
            if (adjustmentType == BalanceReduction && (snapshot is null || request.Amount > snapshot.AmountDue))
                return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["A merchant-level reduction cannot exceed the remaining amount owed."] });
        }

        MainPaymentLog? paymentLog = null;
        IResult? transactionResult = null;
        FinancialAdjustment? adjustment = null;
        var now = clock.EgyptNow;
        var userId = currentUser.UserId ?? Guid.Empty;
        try
        {
            await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
            {
                if (operation is not null)
                {
                    var isConfirmedMerchantReturn = operation.ClientId == request.MerchantId &&
                        operation.Status == Confirmed && operation.OperationType == Return;
                    var hasObligation = await paymentsDbContext.MerchantOperationObligations.AsNoTracking()
                        .AnyAsync(value => value.OperationId == operation.Id, cancellationToken);
                    paymentLog = await paymentsDbContext.MainPaymentLogs
                        .Include(log => log.InstallmentSubLogs)
                        .FirstOrDefaultAsync(log => log.OperationId == operation.Id && log.MerchantId == request.MerchantId && !log.IsDeleted, cancellationToken);
                    if (!hasObligation && !isConfirmedMerchantReturn && paymentLog is null)
                    {
                        transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.OperationId)] = ["The linked order does not have a merchant obligation yet."] });
                        return;
                    }
                    // Model A: Merchant adjustments are account-level (PaymentLogId = null; OperationId is trace reference only).
                    paymentLog = null;
                    if (adjustmentType == BalanceReduction)
                    {
                        var snapshot = await merchantAccountService.GetSnapshotAsync(request.MerchantId, cancellationToken);
                        var accountDue = snapshot?.AmountDue ?? 0m;
                        if (request.Amount > accountDue)
                        {
                            transactionResult = Results.Conflict(new { code = "payment-cap-exceeded", detail = $"Adjustment exceeds the merchant's remaining amount owed ({accountDue:0.####})." });
                            return;
                        }
                    }
                    else if (adjustmentType == CashRefund)
                    {
                        var capacity = await CalculateUnlinkedCashRefundCapacityAsync(paymentsDbContext, merchantAccountService, request.MerchantId, null, cancellationToken);
                        if (request.Amount > capacity)
                        {
                            transactionResult = Results.Conflict(new { code = "refund-cap-exceeded", detail = $"Adjustment exceeds the merchant's available account credit ({capacity:0.####})." });
                            return;
                        }
                    }
                }

                adjustment = new FinancialAdjustment
                {
                    Id = Guid.NewGuid(),
                    MerchantId = request.MerchantId,
                    OperationId = operation?.Id,
                    PaymentLogId = paymentLog?.Id,
                    AdjustmentType = adjustmentType,
                    Amount = request.Amount,
                    Status = PendingApproval,
                    Notes = request.Notes,
                    CreatedBy = userId,
                    CreatedAt = now,
                    LineageKind = operation is null ? "MerchantAccount" : "SourceLinked"
                };
                paymentsDbContext.FinancialAdjustments.Add(adjustment);
                await AddPaymentAuditAsync(identityDbContext, currentUser, httpContext, "FinancialAdjustmentRequested", paymentLog?.Id ?? adjustment.Id, new { adjustment.Id, adjustmentType, request.Amount, adjustment.LineageKind }, now, cancellationToken);
                AddPaymentWorkflowAudit(paymentsDbContext, "FinancialAdjustmentRequested", null, adjustment.Status, adjustment.MerchantId, adjustment.OperationId, paymentLog?.Id, null, userId, now, adjustment.Amount, null, null, httpContext, idempotencyKey, new { adjustment.Id, adjustment.AdjustmentType, adjustment.LineageKind });
                await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
                await PersistenceBoundary.CommitAsync(identityDbContext, cancellationToken);
            }, cancellationToken, identityDbContext, sharedDbContext);

            if (transactionResult is not null)
            {
                return await PaymentIdempotencyService.AbortAsync(idempotency, transactionResult);
            }

            var userLookup = await LoadUserLookupAsync(identityDbContext, [adjustment!], cancellationToken);
            return await paymentIdempotencyService.CompleteAsync(idempotency, ToAdjustmentResponse(adjustment!, userLookup), StatusCodes.Status201Created, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "financial-adjustment-creation-concurrency-conflict", detail = "The payment source changed while creating the adjustment. Refresh and try again." }));
        }
        catch (DbUpdateException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "financial-adjustment-creation-save-conflict", detail = "The financial adjustment could not be saved." }));
        }
    }

    private static async Task<IResult> ApproveFinancialAdjustmentAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        FinanceDbContext financeDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        HttpContext httpContext,
        ICurrentUser currentUser,
        MerchantAccountService merchantAccountService,
        FinanceLedgerService financeLedgerService,
        PaymentIdempotencyService paymentIdempotencyService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/adjustments/{id}/approve", new { id }, cancellationToken);
        if (idempotency.Result is not null)
        {
            return idempotency.Result;
        }
        if (!IsAdjustmentReviewer(currentUser))
        {
            return Results.Forbid();
        }

        FinancialAdjustment? adjustment = null;
        IResult? transactionResult = null;
        try
        {
            await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
            {
                adjustment = await LoadFinancialAdjustmentForUpdateAsync(id, paymentsDbContext, cancellationToken);
                if (adjustment is null)
                {
                    transactionResult = Results.NotFound();
                    return;
                }
                if (adjustment.ReturnEntitlementId.HasValue && !IsReturnEntitlementFinanceActor(currentUser))
                {
                    transactionResult = Results.Forbid();
                    return;
                }
                if (adjustment.Status != PendingApproval)
                {
                    transactionResult = Results.Conflict(new { code = "transition-conflict", detail = "Only pending adjustment requests can be approved." });
                    return;
                }
                ReturnEntitlement? returnEntitlement = null;
                if (adjustment.ReturnEntitlementId is { } linkedEntitlementId)
                {
                    returnEntitlement = await LoadReturnEntitlementForUpdateAsync(linkedEntitlementId, paymentsDbContext, cancellationToken);
                    if (returnEntitlement is null || returnEntitlement.Status != "Reserved" || adjustment.Amount > returnEntitlement.ReservedAmount)
                    {
                        transactionResult = Results.Conflict(new { code = "return-entitlement-reservation-mismatch", detail = "The linked return entitlement is no longer reserved for this adjustment." });
                        return;
                    }
                }
                string? returnPayoutMethod = null;
                if (returnEntitlement is not null && adjustment.AdjustmentType == CashRefund)
                {
                    var existingReservation = await paymentsDbContext.MerchantRefundReservations
                        .AnyAsync(value => value.FinancialAdjustmentId == adjustment.Id, cancellationToken);
                    if (existingReservation)
                    {
                        transactionResult = Results.Conflict(new { code = "return-refund-reservation-exists", detail = "This return refund already has an account reservation." });
                        return;
                    }
                    returnPayoutMethod = NormalizeMovementMethod(adjustment.RefundPaymentMethod);
                    if (returnPayoutMethod is null)
                    {
                        transactionResult = Results.ValidationProblem(new Dictionary<string, string[]>
                        {
                            [nameof(adjustment.RefundPaymentMethod)] = ["The return settlement is missing its payout method. Recreate the settlement with complete payout details."]
                        });
                        return;
                    }
                    var accountError = await ValidateReceivingAccountAsync(financeDbContext, adjustment.RefundFinanceAccountId, returnPayoutMethod, cancellationToken);
                    if (accountError is not null)
                    {
                        transactionResult = Results.ValidationProblem(new Dictionary<string, string[]>
                        {
                            [nameof(adjustment.RefundFinanceAccountId)] = [accountError.Replace("collection form", "cash refund")]
                        });
                        return;
                    }
                    if (MerchantAccountService.RequiresTransactionReference(returnPayoutMethod) && string.IsNullOrWhiteSpace(adjustment.RefundTransactionReference))
                    {
                        transactionResult = Results.ValidationProblem(new Dictionary<string, string[]>
                        {
                            [nameof(adjustment.RefundTransactionReference)] = ["An electronic cash refund requires its transaction reference."]
                        });
                        return;
                    }
                    if (ValidateRefundTransferFee(returnPayoutMethod, adjustment.RefundTransferFeeAmount) is { } feeError)
                    {
                        transactionResult = Results.ValidationProblem(new Dictionary<string, string[]>
                        {
                            [nameof(adjustment.RefundTransferFeeAmount)] = [feeError]
                        });
                        return;
                    }
                }
                MainPaymentLog? paymentLog = null;
                if (adjustment.PaymentLogId is { } paymentLogId)
                {
                    paymentLog = await LoadPaymentLogForUpdateAsync(paymentLogId, paymentsDbContext, cancellationToken);
                    if (paymentLog is null)
                    {
                        transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { ["paymentLog"] = ["The source payment log no longer exists."] });
                        return;
                    }
                    var cap = await CalculateAdjustmentCapAsync(paymentsDbContext, merchantAccountService, paymentLog, adjustment.AdjustmentType, adjustment.Id, cancellationToken);
                    if (cap.HasValue && adjustment.Amount > cap.Value)
                    {
                        transactionResult = Results.Conflict(new { code = "payment-cap-exceeded", detail = $"Adjustment exceeds the remaining source cap ({cap.Value:0.####})." });
                        return;
                    }
                }
                else if (adjustment.AdjustmentType == CashRefund && returnEntitlement is null)
                {
                    var capacity = await CalculateUnlinkedCashRefundCapacityAsync(paymentsDbContext, merchantAccountService, adjustment.MerchantId, adjustment.Id, cancellationToken);
                    if (adjustment.Amount > capacity)
                    {
                        transactionResult = Results.Conflict(new { code = "refund-cap-exceeded", detail = $"Refund exceeds the merchant's available account credit ({capacity:0.####})." });
                        return;
                    }
                }

                var now = clock.EgyptNow;
                adjustment.Status = adjustment.AdjustmentType == CashRefund ? "Approved" : PaymentCompleted;
                var approvalStatus = adjustment.Status;
                adjustment.ReviewedBy = currentUser.UserId;
                adjustment.ReviewedAt = now;

                if (adjustment.AdjustmentType == AdditionalCharge)
                {
                    await merchantAccountService.PostDebitForSourceAsync(adjustment.MerchantId, adjustment.Id, adjustment.OperationId, adjustment.Amount, "AdditionalCharge", currentUser.UserId ?? Guid.Empty, now, adjustment.Notes, cancellationToken);
                }
                else if (adjustment.AdjustmentType == BalanceReduction)
                {
                    await merchantAccountService.GetOrCreateForUpdateAsync(adjustment.MerchantId, currentUser.UserId ?? Guid.Empty, now, cancellationToken);
                    var merchantSnapshot = await merchantAccountService.GetSnapshotAsync(adjustment.MerchantId, cancellationToken);
                    if (merchantSnapshot is null || adjustment.Amount > merchantSnapshot.AmountDue)
                    {
                        transactionResult = Results.Conflict(new { code = "merchant-balance-reduction-exceeds-due", detail = "The adjustment exceeds the merchant's current outstanding balance." });
                        return;
                    }
                    await merchantAccountService.PostCreditForSourceAsync(adjustment.MerchantId, adjustment.Id, adjustment.OperationId, adjustment.Amount, "BalanceReduction", currentUser.UserId ?? Guid.Empty, now, adjustment.Notes, cancellationToken);
                    if (returnEntitlement is not null)
                        ApplyReturnEntitlementSettlement(returnEntitlement, adjustment.Amount, adjustment.ReturnSettlementScope, now, currentUser.UserId ?? Guid.Empty);
                }
                else if (adjustment.AdjustmentType == CashRefund && returnEntitlement is not null)
                {
                    // Approval turns the accepted return value into merchant
                    // credit and reserves it for this cash refund. The return
                    // entitlement, not unrelated prior credit, authorizes payout.
                    var account = await merchantAccountService.GetOrCreateForUpdateAsync(adjustment.MerchantId, currentUser.UserId ?? Guid.Empty, now, cancellationToken);
                    await merchantAccountService.PostCreditForSourceAsync(adjustment.MerchantId, adjustment.Id,
                        adjustment.OperationId, adjustment.Amount, "ReturnCredit", currentUser.UserId ?? Guid.Empty,
                        now, adjustment.Notes, cancellationToken);
                    var reservation = new MerchantRefundReservation
                    {
                        Id = Guid.NewGuid(),
                        FinancialAdjustmentId = adjustment.Id,
                        AccountId = account.Id,
                        Amount = adjustment.Amount,
                        PaidAmount = 0m,
                        Status = "Approved",
                        CreatedBy = adjustment.CreatedBy,
                        CreatedAt = adjustment.CreatedAt,
                        ApprovedBy = currentUser.UserId,
                        ApprovedAt = now,
                        Notes = adjustment.Notes
                    };
                    paymentsDbContext.MerchantRefundReservations.Add(reservation);

                    // Return settlement requests already capture the payout
                    // method, Finance account, reference, and fee. Approval is
                    // therefore the final review step: post the payout and
                    // close the reserved entitlement atomically with approval.
                    var payout = new CashRecord
                    {
                        Id = Guid.NewGuid(),
                        OperationId = adjustment.OperationId,
                        MerchantId = adjustment.MerchantId,
                        ReturnEntitlementId = returnEntitlement.Id,
                        ReturnSettlementScope = adjustment.ReturnSettlementScope,
                        PaymentType = CashRefund,
                        SubType = returnPayoutMethod!,
                        TransactionReference = returnPayoutMethod == "CashHandToHand"
                            ? $"CASH-{Guid.NewGuid():N}"
                            : adjustment.RefundTransactionReference!.Trim(),
                        Amount = adjustment.Amount,
                        TransferFeeAmount = adjustment.RefundTransferFeeAmount,
                        Status = PaymentCompleted,
                        PaymentDate = now,
                        CreatedBy = currentUser.UserId ?? Guid.Empty,
                        ConfirmedBy = currentUser.UserId,
                        ConfirmedAt = now,
                        Notes = adjustment.Notes,
                        FinancialAdjustmentId = adjustment.Id,
                        FinanceAccountId = adjustment.RefundFinanceAccountId
                    };
                    paymentsDbContext.CashRecords.Add(payout);
                    await paymentsDbContext.SaveChangesAsync(cancellationToken);
                    ApplyReturnEntitlementSettlement(returnEntitlement, adjustment.Amount, adjustment.ReturnSettlementScope, now, currentUser.UserId ?? Guid.Empty);
                    await merchantAccountService.PostRefundPayoutAsync(adjustment.MerchantId, reservation.Id, payout.Id,
                        adjustment.Amount, returnPayoutMethod!, payout.TransactionReference, currentUser.UserId ?? Guid.Empty,
                        now, payout.Notes, cancellationToken);
                    await financeLedgerService.PostMovementAsync("RefundPayout", payout.Id, "MerchantAccount", returnPayoutMethod!,
                        payout.Amount, adjustment.RefundFinanceAccountId, payout.TransactionReference, "RefundPayout",
                        FinanceLedgerService.Debit, currentUser.UserId ?? Guid.Empty, DateOnly.FromDateTime(now), idempotencyKey, cancellationToken);
                    if (payout.TransferFeeAmount > 0m)
                        await financeLedgerService.PostMovementAsync("RefundTransferFee", payout.Id, "CompanyCost", returnPayoutMethod!,
                            payout.TransferFeeAmount.Value, adjustment.RefundFinanceAccountId, null, "TransferFee",
                            FinanceLedgerService.Debit, currentUser.UserId ?? Guid.Empty, DateOnly.FromDateTime(now), idempotencyKey, cancellationToken);
                    adjustment.Status = PaymentCompleted;
                    adjustment.ReviewedAt = now;
                    await AddPaymentAuditAsync(identityDbContext, currentUser, httpContext, "CashRefundPaidOut", adjustment.Id,
                        new { adjustment.Id, payout.Amount, remaining = 0m, merchantLevel = adjustment.OperationId is null }, now, cancellationToken);
                    AddPaymentWorkflowAudit(paymentsDbContext, "CashRefundPaidOut", "Approved", PaymentCompleted,
                        adjustment.MerchantId, adjustment.OperationId, null, null, currentUser.UserId ?? Guid.Empty, now,
                        payout.Amount, returnPayoutMethod, null, httpContext, idempotencyKey,
                        new { AdjustmentId = adjustment.Id, PayoutId = payout.Id, remaining = 0m, merchantLevel = adjustment.OperationId is null });
                }

                await AddPaymentAuditAsync(identityDbContext, currentUser, httpContext, "FinancialAdjustmentApproved", paymentLog?.Id ?? adjustment.Id, new { adjustment.Id, adjustment.AdjustmentType, adjustment.Amount, adjustment.LineageKind }, now, cancellationToken);
                AddPaymentWorkflowAudit(paymentsDbContext, "FinancialAdjustmentApproved", PendingApproval, approvalStatus, adjustment.MerchantId, adjustment.OperationId, paymentLog?.Id, null, currentUser.UserId ?? Guid.Empty, now, adjustment.Amount, null, null, httpContext, idempotencyKey, new { adjustment.Id, adjustment.AdjustmentType, adjustment.LineageKind });
                await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
                await PersistenceBoundary.CommitAsync(identityDbContext, cancellationToken);
            }, cancellationToken, identityDbContext, sharedDbContext, financeDbContext);

            if (transactionResult is not null)
            {
                return await PaymentIdempotencyService.AbortAsync(idempotency, transactionResult);
            }

            var userLookup = await LoadUserLookupAsync(identityDbContext, [adjustment!], cancellationToken);
            return await paymentIdempotencyService.CompleteAsync(idempotency, ToAdjustmentResponse(adjustment!, userLookup), StatusCodes.Status200OK, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "financial-adjustment-approval-concurrency-conflict", detail = "The adjustment changed during approval. Refresh and try again." }));
        }
        catch (DbUpdateException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "financial-adjustment-approval-save-conflict", detail = "The adjustment approval could not be saved." }));
        }
        catch (InvalidOperationException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "financial-adjustment-approval-transition-conflict", detail = "The adjustment could not be approved in its current state." }));
        }
    }

    private static async Task<IResult> PayoutCashRefundAsync(
        Guid id,
        CashRefundPayoutRequest request,
        PaymentsDbContext paymentsDbContext,
        FinanceDbContext financeDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        HttpContext httpContext,
        ICurrentUser currentUser,
        MerchantAccountService merchantAccountService,
        FinanceLedgerService financeLedgerService,
        PaymentIdempotencyService paymentIdempotencyService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/adjustments/{id}/payout", request, cancellationToken);
        if (idempotency.Result is not null) return idempotency.Result;
        if (!IsAdjustmentPayoutActor(currentUser) && LenseeRoles.Normalize(currentUser.Role) != LenseeRoles.Accountant) return Results.Forbid();
        if (request.Amount <= 0m)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Amount)] = ["Payout amount must be greater than zero."] });
        }
        FinancialAdjustment? adjustment = null;
        string? paymentMethod = null;
        Guid? financeAccountId = null;
        string? transactionReference = null;
        decimal? transferFeeAmount = null;
        IResult? transactionResult = null;
        try
        {
            await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
            {
                adjustment = await LoadFinancialAdjustmentForUpdateAsync(id, paymentsDbContext, cancellationToken);
                if (adjustment is null)
                {
                    transactionResult = Results.NotFound();
                    return;
                }
                if ((!adjustment.ReturnEntitlementId.HasValue && !IsAdjustmentPayoutActor(currentUser)) ||
                    (adjustment.ReturnEntitlementId.HasValue && !IsReturnEntitlementFinanceActor(currentUser)))
                {
                    transactionResult = Results.Forbid();
                    return;
                }
                if (adjustment.AdjustmentType != CashRefund || adjustment.Status != "Approved")
                {
                    transactionResult = Results.Conflict(new { code = "transition-conflict", detail = "Only an approved cash refund can be paid out." });
                    return;
                }
                // New refund legs persist their payout instructions at request time.
                // The request values remain a fallback for historical approvals.
                paymentMethod = NormalizeMovementMethod(request.PaymentMethod ?? adjustment.RefundPaymentMethod);
                financeAccountId = request.FinanceAccountId ?? adjustment.RefundFinanceAccountId;
                transactionReference = request.TransactionReference?.Trim() ?? adjustment.RefundTransactionReference;
                transferFeeAmount = request.TransferFeeAmount ?? adjustment.RefundTransferFeeAmount;
                if (paymentMethod is null)
                {
                    transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.PaymentMethod)] = ["Choose CashHandToHand, BankTransfer, or Wallet for this refund payout."] });
                    return;
                }
                var accountError = await ValidateReceivingAccountAsync(financeDbContext, financeAccountId, paymentMethod, cancellationToken);
                if (accountError is not null)
                {
                    transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.FinanceAccountId)] = [accountError.Replace("collection form", "cash refund")] });
                    return;
                }
                if (MerchantAccountService.RequiresTransactionReference(paymentMethod) && string.IsNullOrWhiteSpace(transactionReference))
                {
                    transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransactionReference)] = ["An electronic payment requires a transaction reference."] });
                    return;
                }
                if (ValidateRefundTransferFee(paymentMethod, transferFeeAmount) is { } feeError)
                {
                    transactionResult = Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.TransferFeeAmount)] = [feeError] });
                    return;
                }

                var alreadyPaid = await paymentsDbContext.CashRecords
                    .Where(record => record.FinancialAdjustmentId == adjustment.Id && record.Status == PaymentCompleted)
                    .SumAsync(record => record.Amount, cancellationToken);
                var due = adjustment.Amount - alreadyPaid;
                if (request.Amount > due)
                {
                    transactionResult = Results.Conflict(new { code = "refund-cap-exceeded", detail = $"Payout exceeds the remaining approved refund ({due:0.####})." });
                    return;
                }
                ReturnEntitlement? returnEntitlement = null;
                if (adjustment.ReturnEntitlementId is { } linkedEntitlementId)
                {
                    returnEntitlement = await LoadReturnEntitlementForUpdateAsync(linkedEntitlementId, paymentsDbContext, cancellationToken);
                    if (returnEntitlement is null || returnEntitlement.Status != "Reserved" || request.Amount > returnEntitlement.ReservedAmount)
                    {
                        transactionResult = Results.Conflict(new { code = "return-entitlement-reservation-mismatch", detail = "The linked return entitlement is no longer reserved for this payout." });
                        return;
                    }
                    if (returnEntitlement.PaymentTrack == FailedDeliveryReturnFinanceRepairService.RefundReviewPaymentTrack &&
                        returnEntitlement.OriginalSaleOperationId is { } failedDeliverySourceId)
                    {
                        var capacity = await GetFailedDeliveryRefundCapacityAsync(paymentsDbContext, failedDeliverySourceId, adjustment.Id, cancellationToken);
                        if (request.Amount > capacity)
                        {
                            transactionResult = Results.Conflict(new { code = "failed-delivery-refund-cap-exceeded", detail = "Payout exceeds the confirmed collection remaining for the original failed delivery." });
                            return;
                        }
                    }
                }
                if (adjustment.PaymentLogId is null && returnEntitlement is null)
                {
                    var capacity = await CalculateUnlinkedCashRefundCapacityAsync(paymentsDbContext, merchantAccountService, adjustment.MerchantId, adjustment.Id, cancellationToken);
                    if (request.Amount > capacity)
                    {
                        transactionResult = Results.Conflict(new { code = "refund-cap-exceeded", detail = $"Payout exceeds the merchant's available account credit ({capacity:0.####})." });
                        return;
                    }
                }

                var operationId = adjustment.OperationId;
                var paymentLog = adjustment.PaymentLogId is { } paymentLogId
                    ? await LoadPaymentLogForUpdateAsync(paymentLogId, paymentsDbContext, cancellationToken)
                    : null;

                var now = clock.EgyptNow;
                var payout = new CashRecord
                {
                    Id = Guid.NewGuid(),
                    OperationId = operationId,
                    MerchantId = adjustment.MerchantId,
                    PaymentType = CashRefund,
                    SubType = paymentMethod,
                    TransactionReference = paymentMethod == "CashHandToHand" ? $"CASH-{Guid.NewGuid():N}" : transactionReference!,
                    Amount = request.Amount,
                    TransferFeeAmount = transferFeeAmount,
                    Status = PaymentCompleted,
                    PaymentDate = now,
                    CreatedBy = currentUser.UserId ?? Guid.Empty,
                    ConfirmedBy = currentUser.UserId ?? Guid.Empty,
                    ConfirmedAt = now,
                    Notes = string.IsNullOrWhiteSpace(request.Notes) ? adjustment.Notes : request.Notes.Trim(),
                    FinancialAdjustmentId = adjustment.Id,
                    FinanceAccountId = financeAccountId
                };
                if (returnEntitlement is not null)
                {
                    payout.ReturnEntitlementId = returnEntitlement.Id;
                }
                if (returnEntitlement is not null)
                    ApplyReturnEntitlementSettlement(returnEntitlement, request.Amount, adjustment.ReturnSettlementScope, now, currentUser.UserId ?? Guid.Empty);
                paymentsDbContext.CashRecords.Add(payout);
                if (returnEntitlement is not null)
                {
                    var reservation = paymentsDbContext.Database.IsRelational()
                        ? await paymentsDbContext.MerchantRefundReservations
                            .FromSqlInterpolated($"select * from payments.merchant_refund_reservations where financial_adjustment_id = {adjustment.Id} for update")
                            .SingleOrDefaultAsync(cancellationToken)
                        : await paymentsDbContext.MerchantRefundReservations
                            .SingleOrDefaultAsync(value => value.FinancialAdjustmentId == adjustment.Id, cancellationToken);
                    if (reservation is null)
                    {
                        transactionResult = Results.Conflict(new { code = "return-refund-reservation-missing", detail = "The approved return refund has no reserved merchant credit." });
                        return;
                    }
                    await merchantAccountService.PostRefundPayoutAsync(adjustment.MerchantId, reservation.Id, payout.Id,
                        request.Amount, paymentMethod, payout.TransactionReference, currentUser.UserId ?? Guid.Empty,
                        now, payout.Notes, cancellationToken);
                }
                else if (adjustment.PaymentLogId is null)
                {
                    await merchantAccountService.PostUnlinkedRefundPayoutAsync(adjustment.MerchantId, payout.Id, operationId, payout.Amount, paymentMethod, payout.TransactionReference, currentUser.UserId ?? Guid.Empty, now, payout.Notes, cancellationToken);
                }
                else
                {
                    await merchantAccountService.PostDebitForSourceAsync(adjustment.MerchantId, payout.Id, operationId, payout.Amount, "RefundPayout", currentUser.UserId ?? Guid.Empty, now, payout.Notes, cancellationToken);
                }
                await financeLedgerService.PostMovementAsync("RefundPayout", payout.Id, "MerchantAccount", paymentMethod,
                    payout.Amount, financeAccountId, payout.TransactionReference, "RefundPayout", FinanceLedgerService.Debit,
                    currentUser.UserId ?? Guid.Empty, DateOnly.FromDateTime(now), idempotencyKey, cancellationToken);
                if (payout.TransferFeeAmount > 0m)
                    await financeLedgerService.PostMovementAsync("RefundTransferFee", payout.Id, "CompanyCost", paymentMethod,
                        payout.TransferFeeAmount.Value, financeAccountId, null, "TransferFee", FinanceLedgerService.Debit,
                        currentUser.UserId ?? Guid.Empty, DateOnly.FromDateTime(now), idempotencyKey, cancellationToken);
                if (request.Amount == due)
                {
                    adjustment.Status = PaymentCompleted;
                    adjustment.ReviewedAt = now;
                }
                if (paymentLog is not null) { paymentLog.LastModifiedBy = currentUser.UserId; paymentLog.LastModifiedAt = now; }
                await AddPaymentAuditAsync(identityDbContext, currentUser, httpContext, "CashRefundPaidOut", paymentLog?.Id ?? adjustment.Id, new { adjustment.Id, request.Amount, remaining = due - request.Amount, merchantLevel = operationId is null }, now, cancellationToken);
                AddPaymentWorkflowAudit(paymentsDbContext, "CashRefundPaidOut", "Approved", adjustment.Status, adjustment.MerchantId, operationId, paymentLog?.Id, null, currentUser.UserId ?? Guid.Empty, now, request.Amount, paymentMethod, null, httpContext, idempotencyKey, new { AdjustmentId = adjustment.Id, PayoutId = payout.Id, remaining = due - request.Amount, merchantLevel = operationId is null });
                await PaymentPersistence.PersistAsync(paymentsDbContext, identityDbContext, cancellationToken);
            }, cancellationToken, identityDbContext, sharedDbContext, financeDbContext);

            if (transactionResult is not null) return await PaymentIdempotencyService.AbortAsync(idempotency, transactionResult);
            var userLookup = await LoadUserLookupAsync(identityDbContext, [adjustment!], cancellationToken);
            return await paymentIdempotencyService.CompleteAsync(idempotency, ToAdjustmentResponse(adjustment!, userLookup), StatusCodes.Status200OK, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "cash-refund-payout-concurrency-conflict", detail = "The refund changed during payout. Refresh and try again." }));
        }
        catch (DbUpdateException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "cash-refund-payout-save-conflict", detail = "The refund payout could not be saved." }));
        }
        catch (InvalidOperationException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "cash-refund-payout-transition-conflict", detail = "The refund could not be paid in its current state." }));
        }
    }

    private static async Task<IResult> RejectFinancialAdjustmentAsync(
        Guid id,
        RejectionRequest request,
        PaymentsDbContext paymentsDbContext,
        IdentityDbContext identityDbContext,
        SharedDbContext sharedDbContext,
        HttpContext httpContext,
        ICurrentUser currentUser,
        PaymentIdempotencyService paymentIdempotencyService,
        IClock clock,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken cancellationToken)
    {
        await using var idempotency = await paymentIdempotencyService.StartAsync(idempotencyKey, $"POST /api/v1/payments/adjustments/{id}/reject", request, cancellationToken);
        if (idempotency.Result is not null)
        {
            return idempotency.Result;
        }
        if (!IsAdjustmentReviewer(currentUser))
        {
            return Results.Forbid();
        }
        if (string.IsNullOrWhiteSpace(request.Reason))
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { [nameof(request.Reason)] = ["Rejection reason is required."] });
        }

        FinancialAdjustment? adjustment = null;
        IResult? transactionResult = null;
        try
        {
            await SharedDbTransaction.ExecuteAsync(paymentsDbContext, async () =>
            {
                adjustment = await LoadFinancialAdjustmentForUpdateAsync(id, paymentsDbContext, cancellationToken);
                if (adjustment is null)
                {
                    transactionResult = Results.NotFound();
                    return;
                }
                if (adjustment.ReturnEntitlementId.HasValue && !IsReturnEntitlementFinanceActor(currentUser))
                {
                    transactionResult = Results.Forbid();
                    return;
                }
                if (adjustment.Status != PendingApproval)
                {
                    transactionResult = Results.Conflict(new { code = "transition-conflict", detail = "Only pending adjustment requests can be rejected." });
                    return;
                }
                var now = clock.EgyptNow;
                adjustment.Status = Rejected;
                adjustment.ReviewedBy = currentUser.UserId;
                adjustment.ReviewedAt = now;
                adjustment.RejectionReason = request.Reason.Trim();
                if (adjustment.ReturnEntitlementId is { } linkedEntitlementId)
                {
                    var entitlement = await LoadReturnEntitlementForUpdateAsync(linkedEntitlementId, paymentsDbContext, cancellationToken);
                    if (entitlement is not null && entitlement.Status == "Reserved")
                    {
                        entitlement.ReservedAmount = Math.Max(0m, entitlement.ReservedAmount - adjustment.Amount);
                        entitlement.Status = entitlement.ReservedAmount > 0m ? "Reserved" : "Held";
                        entitlement.UpdatedBy = currentUser.UserId;
                        entitlement.UpdatedAt = now;
                    }
                }
                await AddPaymentAuditAsync(identityDbContext, currentUser, httpContext, "FinancialAdjustmentRejected", adjustment.PaymentLogId ?? adjustment.Id, new { adjustment.Id, adjustment.AdjustmentType, adjustment.Amount, adjustment.RejectionReason }, now, cancellationToken);
                AddPaymentWorkflowAudit(paymentsDbContext, "FinancialAdjustmentRejected", PendingApproval, Rejected, adjustment.MerchantId, adjustment.OperationId, adjustment.PaymentLogId, null, currentUser.UserId ?? Guid.Empty, now, adjustment.Amount, null, adjustment.RejectionReason, httpContext, idempotencyKey, new { adjustment.Id, adjustment.AdjustmentType });
                await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
                await PersistenceBoundary.CommitAsync(identityDbContext, cancellationToken);
            }, cancellationToken, identityDbContext, sharedDbContext);

            if (transactionResult is not null)
            {
                return await PaymentIdempotencyService.AbortAsync(idempotency, transactionResult);
            }

            var userLookup = await LoadUserLookupAsync(identityDbContext, [adjustment!], cancellationToken);
            return await paymentIdempotencyService.CompleteAsync(idempotency, ToAdjustmentResponse(adjustment!, userLookup), StatusCodes.Status200OK, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "financial-adjustment-rejection-concurrency-conflict", detail = "The adjustment changed during rejection. Refresh and try again." }));
        }
        catch (DbUpdateException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "financial-adjustment-rejection-save-conflict", detail = "The adjustment rejection could not be saved." }));
        }
        catch (InvalidOperationException)
        {
            return await PaymentIdempotencyService.AbortAsync(idempotency, Results.Conflict(new { code = "financial-adjustment-rejection-transition-conflict", detail = "The adjustment could not be rejected in its current state." }));
        }
    }

    private static async Task<IResult> GetMerchantBalanceAsync(
        Guid merchantId,
        MerchantBalanceService merchantBalanceService,
        MerchantAccountService merchantAccountService,
        CancellationToken cancellationToken)
    {
        var accountBreakdown = await merchantAccountService.GetFinancialBreakdownAsync(merchantId, cancellationToken);
        if (accountBreakdown is not null)
        {
            return Results.Ok(new MerchantBalanceSnapshot(
                accountBreakdown.MerchantId,
                accountBreakdown.SaleTotal,
                accountBreakdown.ReturnTotal,
                accountBreakdown.ChangeNet,
                accountBreakdown.PaymentsReceived,
                accountBreakdown.CashRefunded,
                accountBreakdown.AdditionalCharges,
                accountBreakdown.BalanceReductions,
                accountBreakdown.Balance));
        }
        var balance = await merchantBalanceService.CalculateAsync(merchantId, cancellationToken);
        return Results.Ok(balance);
    }

    private static async Task<decimal?> CalculateAdjustmentCapAsync(
        PaymentsDbContext paymentsDbContext,
        MerchantAccountService merchantAccountService,
        MainPaymentLog paymentLog,
        string adjustmentType,
        Guid? excludingAdjustmentId,
        CancellationToken cancellationToken)
    {
        if (string.Equals(adjustmentType, CashRefund, StringComparison.OrdinalIgnoreCase))
        {
            if (paymentLog.MerchantId.HasValue)
                return await CalculateUnlinkedCashRefundCapacityAsync(paymentsDbContext, merchantAccountService, paymentLog.MerchantId.Value, excludingAdjustmentId, cancellationToken);
            return await PaymentFinancialCapacity.CashRefundCapacityAsync(paymentsDbContext, paymentLog, excludingAdjustmentId, cancellationToken);
        }

        if (string.Equals(adjustmentType, AdditionalCharge, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return await PaymentFinancialCapacity.BalanceReductionCapacityAsync(paymentsDbContext, paymentLog, excludingAdjustmentId, cancellationToken);
    }

    private static async Task<decimal> CalculateUnlinkedCashRefundCapacityAsync(
        PaymentsDbContext paymentsDbContext,
        MerchantAccountService merchantAccountService,
        Guid merchantId,
        Guid? excludingAdjustmentId,
        CancellationToken cancellationToken)
    {
        var snapshot = await merchantAccountService.GetSnapshotAsync(merchantId, cancellationToken);
        if (snapshot is null) return 0m;
        var pending = await paymentsDbContext.FinancialAdjustments.AsNoTracking()
            .Where(value => value.MerchantId == merchantId &&
                value.AdjustmentType == CashRefund && value.Status == PendingApproval &&
                (!excludingAdjustmentId.HasValue || value.Id != excludingAdjustmentId.Value))
            .Select(value => new { value.Id, value.Amount })
            .ToListAsync(cancellationToken);
        if (pending.Count == 0) return snapshot.CreditAvailable;
        var adjustmentIds = pending.Select(value => value.Id).ToArray();
        var paid = await paymentsDbContext.CashRecords.AsNoTracking()
            .Where(value => value.FinancialAdjustmentId.HasValue && adjustmentIds.Contains(value.FinancialAdjustmentId.Value) && value.Status == PaymentCompleted)
            .GroupBy(value => value.FinancialAdjustmentId!.Value)
            .Select(group => new { Id = group.Key, Amount = group.Sum(value => value.Amount) })
            .ToDictionaryAsync(value => value.Id, value => value.Amount, cancellationToken);
        var reserved = pending.Sum(value => Math.Max(value.Amount - paid.GetValueOrDefault(value.Id), 0m));
        return Math.Max(snapshot.CreditAvailable - reserved, 0m);
    }

    private static async Task<decimal> GetNonMerchantRefundCapacityAsync(
        PaymentsDbContext paymentsDbContext,
        MainPaymentLog log,
        Guid? excludingCashRecordId,
        CancellationToken cancellationToken)
    {
        var adjustments = await paymentsDbContext.FinancialAdjustments
            .Where(value => value.PaymentLogId == log.Id || value.OperationId == log.OperationId)
            .ToListAsync(cancellationToken);
        var records = await paymentsDbContext.CashRecords
            .Where(value => value.OperationId == log.OperationId)
            .ToListAsync(cancellationToken);
        if (excludingCashRecordId.HasValue)
            records.RemoveAll(value => value.Id == excludingCashRecordId.Value);
        var snapshot = PaymentBalanceCalculator.Calculate(log, adjustments, records);
        var reserved = records
            .Where(value => value.PaymentType == CashRefund && (value.Status is PendingAccountant or PendingAdminReview))
            .Sum(value => value.Amount);
        return Math.Max(0m, snapshot.RefundDue - reserved);
    }

    private static async Task<decimal> GetReturnRefundCapacityAsync(
        PaymentsDbContext paymentsDbContext,
        MainPaymentLog log,
        Guid? excludingCashRecordId,
        CancellationToken cancellationToken)
    {
        // A merchandise return is refundable from money actually collected for
        // the sale, not merely from an accidental overpayment (the generic
        // payment-correction cap). MainPaymentLog.AmountPaid carries reconciled
        // gateway totals; cash and installment event rows are included as an
        // authoritative floor for manually reconciled collections.
        var confirmedCash = await paymentsDbContext.CashRecords.AsNoTracking()
            .Where(value => value.OperationId == log.OperationId && value.PaymentType == CashReceived && value.Status == PaymentCompleted)
            .SumAsync(value => (decimal?)value.Amount, cancellationToken) ?? 0m;
        var confirmedInstallments = await paymentsDbContext.InstallmentSubLogs.AsNoTracking()
            .Where(value => value.MainLogId == log.Id && value.SubLogStatus == ConfirmedPayment)
            .SumAsync(value => (decimal?)value.Amount, cancellationToken) ?? 0m;
        var confirmedCollections = Math.Max(log.AmountPaid, confirmedCash + confirmedInstallments);

        var refundRecords = await paymentsDbContext.CashRecords.AsNoTracking()
            .Where(value => value.OperationId == log.OperationId && value.PaymentType == CashRefund &&
                (value.Status == PaymentCompleted || value.Status == PendingAccountant || value.Status == PendingAdminReview))
            .Select(value => new { value.Id, value.Amount })
            .ToListAsync(cancellationToken);
        var reservedRefunds = refundRecords
            .Where(value => !excludingCashRecordId.HasValue || value.Id != excludingCashRecordId.Value)
            .Sum(value => value.Amount);

        var pendingAdjustments = await paymentsDbContext.FinancialAdjustments.AsNoTracking()
            .Where(value => (value.PaymentLogId == log.Id || value.OperationId == log.OperationId) &&
                value.AdjustmentType == CashRefund && (value.Status == PendingApproval || value.Status == "Approved"))
            .Select(value => new { value.Id, value.Amount })
            .ToListAsync(cancellationToken);
        var adjustmentIds = pendingAdjustments.Select(value => value.Id).ToArray();
        var recordedAgainstAdjustments = adjustmentIds.Length == 0
            ? new Dictionary<Guid, decimal>()
            : await paymentsDbContext.CashRecords.AsNoTracking()
                .Where(value => value.FinancialAdjustmentId.HasValue && adjustmentIds.Contains(value.FinancialAdjustmentId.Value) &&
                    value.PaymentType == CashRefund &&
                    (value.Status == PaymentCompleted || value.Status == PendingAccountant || value.Status == PendingAdminReview))
                .GroupBy(value => value.FinancialAdjustmentId!.Value)
                .Select(group => new { Id = group.Key, Amount = group.Sum(value => value.Amount) })
                .ToDictionaryAsync(value => value.Id, value => value.Amount, cancellationToken);
        var outstandingAdjustments = pendingAdjustments.Sum(value => Math.Max(0m, value.Amount - recordedAgainstAdjustments.GetValueOrDefault(value.Id)));

        return Math.Max(0m, confirmedCollections - reservedRefunds - outstandingAdjustments);
    }

    private static async Task<decimal> GetFailedDeliveryRefundCapacityAsync(
        PaymentsDbContext paymentsDbContext,
        Guid sourceOperationId,
        Guid? excludingFinancialAdjustmentId,
        CancellationToken cancellationToken)
    {
        // This special path intentionally does not read MainPaymentLog.AmountPaid
        // or Operations.ExternalPaymentVerified.  Both can describe intended or
        // operator-verified payment data; the completed payment events are the
        // only evidence that money is available to refund.
        var confirmedCollections = await FailedDeliveryReturnFinanceRepairService.GetConfirmedCollectionAsync(
            paymentsDbContext, sourceOperationId, cancellationToken);
        var entitlementIds = await paymentsDbContext.ReturnEntitlements.AsNoTracking()
            .Where(value => value.OriginalSaleOperationId == sourceOperationId)
            .Select(value => value.Id)
            .ToArrayAsync(cancellationToken);
        var activeOrCompletedRefunds = await paymentsDbContext.CashRecords.AsNoTracking()
            .Where(value => (value.OperationId == sourceOperationId ||
                    (value.ReturnEntitlementId.HasValue && entitlementIds.Contains(value.ReturnEntitlementId.Value))) &&
                value.PaymentType == CashRefund &&
                (value.Status == PaymentCompleted || value.Status == PendingAccountant || value.Status == PendingAdminReview))
            .SumAsync(value => (decimal?)value.Amount, cancellationToken) ?? 0m;
        var pendingRefundAdjustments = await paymentsDbContext.FinancialAdjustments.AsNoTracking()
            .Where(value => value.ReturnEntitlementId.HasValue && entitlementIds.Contains(value.ReturnEntitlementId.Value) &&
                value.AdjustmentType == CashRefund &&
                (value.Status == PendingApproval || value.Status == "Approved") &&
                (!excludingFinancialAdjustmentId.HasValue || value.Id != excludingFinancialAdjustmentId.Value))
            .Select(value => new { value.Id, value.Amount })
            .ToListAsync(cancellationToken);
        var adjustmentIds = pendingRefundAdjustments.Select(value => value.Id).ToArray();
        var recordedAgainstAdjustments = adjustmentIds.Length == 0
            ? new Dictionary<Guid, decimal>()
            : await paymentsDbContext.CashRecords.AsNoTracking()
                .Where(value => value.FinancialAdjustmentId.HasValue && adjustmentIds.Contains(value.FinancialAdjustmentId.Value) &&
                    value.PaymentType == CashRefund &&
                    (value.Status == PaymentCompleted || value.Status == PendingAccountant || value.Status == PendingAdminReview))
                .GroupBy(value => value.FinancialAdjustmentId!.Value)
                .Select(group => new { Id = group.Key, Amount = group.Sum(value => value.Amount) })
                .ToDictionaryAsync(value => value.Id, value => value.Amount, cancellationToken);
        var outstandingAdjustments = pendingRefundAdjustments.Sum(value => Math.Max(0m, value.Amount - recordedAgainstAdjustments.GetValueOrDefault(value.Id)));
        return Math.Max(0m, confirmedCollections - activeOrCompletedRefunds - outstandingAdjustments);
    }

    private static async Task<ReturnEntitlement?> LoadReturnEntitlementForUpdateAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        CancellationToken cancellationToken) =>
        paymentsDbContext.Database.IsRelational()
            ? await paymentsDbContext.ReturnEntitlements.FromSqlInterpolated($"select * from payments.return_entitlements where id = {id} for update").SingleOrDefaultAsync(cancellationToken)
            : await paymentsDbContext.ReturnEntitlements.SingleOrDefaultAsync(value => value.Id == id, cancellationToken);

    private static void ApplyReturnEntitlementSettlement(ReturnEntitlement entitlement, decimal amount, string? settlementScope, DateTime now, Guid actorId)
    {
        entitlement.SettledAmount += amount;
        if (string.Equals(settlementScope, "SourceOperation", StringComparison.Ordinal))
            entitlement.SourceSettledAmount += amount;
        else if (string.Equals(settlementScope, "MerchantAccount", StringComparison.Ordinal))
        {
            entitlement.AccountLevelSettledAmount += amount;
            entitlement.MerchantAccountSettledAmount += amount;
        }
        else if (string.Equals(settlementScope, "OtherPayments", StringComparison.Ordinal))
        {
            entitlement.AccountLevelSettledAmount += amount;
            entitlement.OtherPaymentsSettledAmount += amount;
        }
        entitlement.ReservedAmount = Math.Max(0m, entitlement.ReservedAmount - amount);
        if (entitlement.ReservedAmount == 0m) entitlement.ReservedScope = null;
        var recorded = entitlement.NormalAmount + entitlement.ExceptionAmount;
        entitlement.Status = entitlement.SettledAmount >= recorded ? "Settled"
            : entitlement.ReservedAmount > 0m ? "Reserved" : "Held";
        entitlement.UpdatedBy = actorId;
        entitlement.UpdatedAt = now;
    }

    private static bool IsPaymentEligible(OperationLog operation)
    {
        if (operation.IsDeleted || string.Equals(operation.RecordKind, "Reversal", StringComparison.OrdinalIgnoreCase)) return false;
        return IsFinalizedSaleForPayments(operation);
    }

    private static bool IsFinalizedSaleForPayments(OperationLog operation) =>
        (operation.OperationType == WholesaleSale && operation.Status == Completed) ||
        (operation.OperationType == RetailSale &&
            (operation.Status == Completed || IsDeliveredOnlineSale(operation)));

    private static bool IsDeliveredOnlineSale(OperationLog operation) =>
        operation.OperationType == RetailSale && operation.SalesChannel is ("Online" or "Shopify") && operation.Status == "Delivered";

    private static bool IsAdjustmentReviewer(ICurrentUser currentUser) =>
        LenseeRoles.Normalize(currentUser.Role) is LenseeRoles.Admin or LenseeRoles.ERPAdmin or LenseeRoles.CLevel or LenseeRoles.Accountant;

    private static bool IsAdjustmentPayoutActor(ICurrentUser currentUser) =>
        LenseeRoles.Normalize(currentUser.Role) is LenseeRoles.Admin or LenseeRoles.ERPAdmin or LenseeRoles.CLevel;

    // Return entitlement settlement deliberately excludes C-Level and warehouse
    // users. It is a Finance boundary, not an operational return permission.
    private static bool IsReturnEntitlementFinanceActor(ICurrentUser currentUser) =>
        LenseeRoles.Normalize(currentUser.Role) is LenseeRoles.Accountant or LenseeRoles.Admin or LenseeRoles.ERPAdmin;

    private static bool IsReturnEntitlementWaiverReviewer(ICurrentUser currentUser) =>
        LenseeRoles.Normalize(currentUser.Role) is LenseeRoles.Admin or LenseeRoles.ERPAdmin or LenseeRoles.Accountant;

    private static string? NormalizeReturnSettlementMethod(string? value) => value?.Trim() switch
    {
        "BalanceReduction" => "BalanceReduction",
        "CashRefund" => "CashRefund",
        "CashHandToHand" => "CashHandToHand",
        "CashTransaction" => "BankTransfer",
        "BankTransfer" => "BankTransfer",
        "Wallet" => "Wallet",
        "GatewayRefund" => "GatewayRefund",
        _ => null
    };

    // Collection review is deliberately narrower than adjustment review. C-Level retains
    // payment read access and adjustment authority, but does not approve collected cash.
    private static bool IsCollectionReviewer(ICurrentUser currentUser) =>
        LenseeRoles.Normalize(currentUser.Role) is LenseeRoles.Admin or LenseeRoles.ERPAdmin or LenseeRoles.Accountant;

    private static IReadOnlyList<string> CollectionPermittedActions(string? status) =>
        status switch
        {
            Draft => ["submit", "reassign"],
            PendingAdminReview => ["approve", "reject", "reassign"],
            _ => []
        };

    private static bool IsMerchantAccountSettlement(string? paymentMethod) =>
        string.Equals(paymentMethod, "MerchantAccount", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(paymentMethod, "Installment", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(paymentMethod, "Installlaugment", StringComparison.OrdinalIgnoreCase);

    public static async Task CreatePaymentArtifactsForCompletedSaleAsync(
        OperationLog operation,
        PaymentsDbContext paymentsDbContext,
        IdentityDbContext? identityDbContext,
        MerchantAccountService? merchantAccountService,
        FinanceLedgerService? financeLedgerService,
        Guid userId,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (!IsFinalizedSaleForPayments(operation) || operation.ClientId.HasValue)
        {
            return;
        }

        var total = operation.OperationLines.Sum(line => line.LineTotal) +
            (operation.OperationType == RetailSale && operation.SalesChannel is ("Online" or "Shopify") ? operation.CodCharge : 0m);
        if (total <= 0)
        {
            return;
        }

        if (await paymentsDbContext.MainPaymentLogs.AnyAsync(log => log.OperationId == operation.Id && !log.IsDeleted, cancellationToken))
        {
            return;
        }

        var paymentLog = new MainPaymentLog
        {
            Id = Guid.NewGuid(),
            OperationId = operation.Id,
            MerchantId = null,
            Scope = "OtherPayments",
            TotalAmount = total,
            // Operations records the intended method only. No real collection is
            // recorded until a user submits it from the Payments collection form.
            AmountPaid = 0,
            PaymentMethod = operation.PaymentMethod,
            Status = PendingAccountant,
            InitializedBy = userId,
            InitializedAt = now,
            AssignedTo = null,
            AssignedAt = null,
            LastModifiedBy = userId,
            LastModifiedAt = now,
            Notes = "Created from completed sale. Record any actual collection in Payments for account selection and approval."
        };
        paymentsDbContext.MainPaymentLogs.Add(paymentLog);
        await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
    }

    public static Task CreatePaymentArtifactsForCompletedSaleAsync(
        OperationLog operation,
        PaymentsDbContext paymentsDbContext,
        Guid userId,
        DateTime now,
        CancellationToken cancellationToken) =>
        CreatePaymentArtifactsForCompletedSaleAsync(operation, paymentsDbContext, null, null, null, userId, now, cancellationToken);

    public static async Task<string?> GetRevisionBlockReasonForCompletedSaleAsync(
        Guid operationId,
        PaymentsDbContext paymentsDbContext,
        CancellationToken cancellationToken)
    {
        var paymentLog = await paymentsDbContext.MainPaymentLogs
            .Include(log => log.InstallmentSubLogs)
            .FirstOrDefaultAsync(log => log.OperationId == operationId && !log.IsDeleted, cancellationToken);
        if (paymentLog is not null && paymentLog.InstallmentSubLogs.Count > 0)
        {
            return "This sale already has payment sub-logs and cannot be revised from Operations.";
        }

        var adjustmentsExist = await paymentsDbContext.FinancialAdjustments
            .AnyAsync(adjustment => adjustment.OperationId == operationId && adjustment.Status != Rejected, cancellationToken);
        if (adjustmentsExist)
        {
            return "This sale already has financial adjustments and cannot be revised from Operations.";
        }

        var collectionDraftsExist = await paymentsDbContext.MerchantAccountCollectionDrafts
            .AnyAsync(draft => draft.SourceOperationId == operationId && draft.Status != Rejected, cancellationToken);
        if (collectionDraftsExist)
        {
            return "This sale already has merchant collection drafts and cannot be revised from Operations.";
        }

        return null;
    }

    public static async Task RemovePaymentArtifactsForSaleRevisionAsync(
        Guid operationId,
        PaymentsDbContext paymentsDbContext,
        CancellationToken cancellationToken)
    {
        var paymentLog = await paymentsDbContext.MainPaymentLogs
            .Include(log => log.InstallmentSubLogs)
            .FirstOrDefaultAsync(log => log.OperationId == operationId && !log.IsDeleted, cancellationToken);
        if (paymentLog is not null)
        {
            if (paymentLog.InstallmentSubLogs.Count > 0)
            {
                throw new InvalidOperationException("This sale already has payment sub-logs and cannot be revised from Operations.");
            }

            paymentsDbContext.MainPaymentLogs.Remove(paymentLog);
        }

        var adjustments = await paymentsDbContext.FinancialAdjustments
            .Where(adjustment => adjustment.OperationId == operationId && adjustment.Status == PaymentCompleted)
            .ToListAsync(cancellationToken);
        if (adjustments.Count > 0)
        {
            throw new InvalidOperationException("This sale already has financial adjustments and cannot be revised from Operations.");
        }

        var cashRecords = await paymentsDbContext.CashRecords
            .Where(record => record.OperationId == operationId)
            .ToListAsync(cancellationToken);
        if (cashRecords.Count > 1)
        {
            throw new InvalidOperationException("This sale already has multiple cash records and cannot be revised from Operations.");
        }

        if (cashRecords.Count == 1 && cashRecords[0].PaymentType != CashReceived)
        {
            throw new InvalidOperationException("This sale already has a refund cash record and cannot be revised from Operations.");
        }

        await RemoveCashRecordsForRevisionAsync(paymentsDbContext, cashRecords.Select(record => record.Id).ToArray(), cancellationToken);
        await PersistenceBoundary.CommitAsync(paymentsDbContext, cancellationToken);
    }

    private static async Task RemoveCashRecordsForRevisionAsync(
        PaymentsDbContext paymentsDbContext,
        Guid[] cashRecordIds,
        CancellationToken cancellationToken)
    {
        if (cashRecordIds.Length == 0)
        {
            return;
        }

        if (paymentsDbContext.Database.IsRelational())
        {
            await paymentsDbContext.CashRecords
                .Where(record => cashRecordIds.Contains(record.Id))
                .ExecuteDeleteAsync(cancellationToken);
            foreach (var entry in paymentsDbContext.ChangeTracker.Entries<CashRecord>()
                .Where(entry => cashRecordIds.Contains(entry.Entity.Id))
                .ToList())
            {
                entry.State = EntityState.Detached;
            }
            return;
        }

        var existingRecords = await paymentsDbContext.CashRecords
            .Where(record => cashRecordIds.Contains(record.Id))
            .ToListAsync(cancellationToken);
        paymentsDbContext.CashRecords.RemoveRange(existingRecords);
    }

    private static decimal CalculatePaymentTotal(OperationLog operation)
    {
        if (operation.OperationType is WholesaleSale or RetailSale)
        {
            return operation.OperationLines.Sum(line => line.LineTotal) +
                (operation.OperationType == RetailSale && operation.SalesChannel is ("Online" or "Shopify") ? operation.CodCharge : 0m);
        }
        if (operation.OperationType == Change)
        {
            return Math.Max(
                operation.OperationLines.Where(line => line.Section == ChangeIn).Sum(line => line.LineTotal) -
                operation.OperationLines.Where(line => line.Section == ChangeOut).Sum(line => line.LineTotal),
                0);
        }

        return 0;
    }

    private static async Task<Dictionary<Guid, PaymentOperationContext>> LoadPaymentOperationLookupAsync(
        OperationsDbContext operationsDbContext,
        IEnumerable<Guid> operationIds,
        CancellationToken cancellationToken)
    {
        var ids = operationIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        return await operationsDbContext.OperationLogs
            .Where(operation => ids.Contains(operation.Id))
            .Select(operation => new PaymentOperationContext(operation.Id, operation.OperationNumber, operation.OperationType, operation.ClientId, operation.ClientName))
            .ToDictionaryAsync(operation => operation.OperationId, cancellationToken);
    }

    private static async Task<Dictionary<Guid, MerchantPaymentProjection>> LoadMerchantPaymentProjectionsAsync(
        IReadOnlyList<MainPaymentLog> logs,
        IReadOnlyDictionary<Guid, PaymentOperationContext> operationLookup,
        PaymentsDbContext paymentsDbContext,
        MerchantAccountService merchantAccountService,
        CancellationToken cancellationToken)
    {
        var merchantOperationIds = logs
            .Where(log => log.MerchantId.HasValue || operationLookup.GetValueOrDefault(log.OperationId)?.MerchantId.HasValue == true)
            .Select(log => log.OperationId)
            .Distinct()
            .ToArray();
        if (merchantOperationIds.Length == 0) return [];

        var entries = await paymentsDbContext.MerchantAccountEntries.AsNoTracking()
            .Where(value => value.OperationId.HasValue && merchantOperationIds.Contains(value.OperationId.Value) && value.Status == "Posted")
            .Select(value => new { OperationId = value.OperationId!.Value, value.EntryType, value.DebitAmount, value.CreditAmount })
            .ToListAsync(cancellationToken);
        var merchantIds = logs.Select(log => log.MerchantId ?? operationLookup.GetValueOrDefault(log.OperationId)?.MerchantId)
            .Where(value => value.HasValue).Select(value => value!.Value).Distinct().ToArray();
        var projections = await merchantAccountService.GetSettlementProjectionsAsync(merchantIds, cancellationToken);
        var result = new Dictionary<Guid, MerchantPaymentProjection>();
        foreach (var log in logs)
        {
            var merchantId = log.MerchantId ?? operationLookup.GetValueOrDefault(log.OperationId)?.MerchantId;
            if (!merchantId.HasValue || !projections.TryGetValue(merchantId.Value, out var projection)) continue;
            var operationEntries = entries.Where(value => value.OperationId == log.OperationId).ToList();
            var saleTotal = operationEntries.Where(value => value.EntryType == "SaleCharge").Sum(value => value.DebitAmount);
            var charges = operationEntries.Where(value => value.EntryType is "AdditionalCharge" or "ExchangeSurcharge").Sum(value => value.DebitAmount);
            var totalAmount = Math.Max(saleTotal + charges, 0m);
            var remaining = projection.RemainingByOperation.GetValueOrDefault(log.OperationId);
            result[log.OperationId] = new MerchantPaymentProjection(totalAmount, Math.Max(totalAmount - remaining, 0m), remaining);
        }
        return result;
    }

    private static PaymentLogListResponse ToListResponse(
        MainPaymentLog log,
        IReadOnlyDictionary<Guid, User> userLookup,
        IReadOnlyDictionary<Guid, PaymentOperationContext> operationLookup,
        IReadOnlyList<CashRecord>? cashRecords = null,
        IReadOnlyList<FinancialAdjustment>? adjustments = null,
        MerchantPaymentProjection? merchantProjection = null)
    {
        operationLookup.TryGetValue(log.OperationId, out var operation);
        var effectiveMerchantId = log.MerchantId ?? operation?.MerchantId;
        var balance = PaymentBalanceCalculator.Calculate(log, adjustments ?? [], cashRecords ?? []);
        var confirmedCollections = log.Status == PaymentCompleted
            ? Math.Max(balance.ConfirmedCollections, log.AmountPaid)
            : balance.ConfirmedCollections;
        var totalAmount = merchantProjection?.TotalAmount ?? log.TotalAmount;
        var amountPaid = merchantProjection?.CollectedAmount ?? confirmedCollections;
        var remainingAmount = merchantProjection?.RemainingAmount ?? balance.RemainingAmount;
        return
        new(
            log.Id,
            log.OperationId,
            effectiveMerchantId,
            operation?.OperationNumber,
            operation?.OperationType,
            operation?.BuyerName,
            totalAmount,
            amountPaid,
            remainingAmount,
            log.PaymentMethod,
            log.Status,
            log.AssignedTo,
            log.LastModifiedAt,
            GetUserDisplayName(log.InitializedBy, userLookup),
            GetUserDisplayName(log.AssignedTo, userLookup),
            GetUserDisplayName(log.LastModifiedBy, userLookup),
            balance.RefundDue,
            balance.AdjustedAmount,
            balance.AdditionalCharges,
            balance.BalanceReductions,
            balance.PendingCollections,
            balance.CompletedRefunds)
        { Reference = log.Reference, RecordKind = "OtherPayment" };
    }

    private static PaymentLogDetailResponse ToDetailResponse(
        MainPaymentLog log,
        IReadOnlyList<CashRecord> cashRecords,
        IReadOnlyList<FinancialAdjustment> adjustments,
        IReadOnlyDictionary<Guid, User> userLookup,
        IReadOnlyDictionary<Guid, PaymentOperationContext> operationLookup,
        MerchantPaymentProjection? merchantProjection = null)
    {
        // Resolve legacy rows from their source operation before projecting
        // nested records so detail, list, and history agree on payment scope.
        var effectiveMerchantId = log.MerchantId ?? operationLookup.GetValueOrDefault(log.OperationId)?.MerchantId;
        var stages = BuildPaymentStages(log, cashRecords, adjustments, userLookup, operationLookup)
            .OrderBy(stage => stage.HappenedAt)
            .ToList();

        return
        new(
            ToListResponse(log, userLookup, operationLookup, cashRecords, adjustments, merchantProjection),
            log.InstallmentSubLogs.OrderByDescending(sub => sub.DraftedAt).Select(sub => new PaymentSubLogResponse(
                sub.Id,
                sub.Amount,
                sub.PaymentMethod,
                sub.DateReceived,
                sub.SubLogStatus,
                sub.DraftedBy,
                sub.DraftedAt,
                sub.ConfirmedBy,
                sub.ConfirmedAt,
                sub.RejectionReason,
                sub.Notes,
                GetUserDisplayName(sub.DraftedBy, userLookup),
                GetUserDisplayName(sub.ConfirmedBy, userLookup))
            {
                OperationId = log.OperationId,
                MerchantId = effectiveMerchantId,
                OperationNumber = operationLookup.GetValueOrDefault(log.OperationId)?.OperationNumber,
                Reference = sub.Reference,
                TransactionReference = PaymentReferenceService.FormatExternalTransactionReference(sub.PaymentMethod ?? log.PaymentMethod, sub.TransactionReference)
            }).ToList(),
            cashRecords.OrderByDescending(record => record.PaymentDate).Select(record => ToCashResponse(record, userLookup, record.MerchantId ?? effectiveMerchantId, record.OperationId.HasValue ? operationLookup.GetValueOrDefault(record.OperationId.Value)?.OperationNumber : null)).ToList(),
            adjustments.OrderByDescending(adjustment => adjustment.CreatedAt).Select(adjustment => ToAdjustmentResponse(adjustment, userLookup)).ToList(),
            stages,
            log.Notes);
    }

    private static CashRecordResponse ToCashResponse(CashRecord record, IReadOnlyDictionary<Guid, User> userLookup, Guid? merchantId = null, string? operationNumber = null) =>
        new(record.Id, record.OperationId, record.PaymentType, record.SubType, PaymentReferenceService.FormatExternalTransactionReference(record.SubType, record.TransactionReference), record.Amount, record.Status, record.PaymentDate, record.CreatedBy, GetUserDisplayName(record.CreatedBy, userLookup), record.ConfirmedBy, record.ConfirmedAt, record.Notes)
        {
            MerchantId = merchantId,
            OperationNumber = operationNumber,
            Reference = record.Reference,
            FinanceAccountId = record.FinanceAccountId,
            ReturnEntitlementId = record.ReturnEntitlementId
        };

    private static string? NormalizePaymentMethod(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (string.Equals(trimmed, "Installlaugment", StringComparison.OrdinalIgnoreCase)) return "MerchantAccount";
        if (string.Equals(trimmed, "CashTransaction", StringComparison.OrdinalIgnoreCase)) return "BankTransfer";
        return PaymentMethods.FirstOrDefault(method => string.Equals(method, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static string? NormalizeMovementMethod(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (string.Equals(trimmed, "CashTransaction", StringComparison.OrdinalIgnoreCase)) return "BankTransfer";
        return MerchantAccountService.IsMovementMethod(trimmed) ? trimmed : null;
    }

    private static string? NormalizeReturnSettlementScope(string? value) => value?.Trim() switch
    {
        "SourceOperation" => "SourceOperation",
        "MerchantAccount" => "MerchantAccount",
        "OtherPayments" => "OtherPayments",
        _ => null
    };

    private static string? ValidateRefundTransferFee(string paymentMethod, decimal? transferFeeAmount)
    {
        if (paymentMethod == "CashHandToHand") return transferFeeAmount.HasValue ? "Cash hand-to-hand refunds cannot include a transfer fee." : null;
        if (paymentMethod is "BankTransfer" or "Wallet")
            return !transferFeeAmount.HasValue ? "An electronic refund requires transferFeeAmount; zero is allowed." : transferFeeAmount < 0m ? "Transfer fee cannot be negative." : null;
        return transferFeeAmount.HasValue ? "Transfer fee is valid only for a refund movement method." : null;
    }

    private static async Task<string?> ValidateReceivingAccountAsync(
        FinanceDbContext financeDbContext,
        Guid? financeAccountId,
        string paymentMethod,
        CancellationToken cancellationToken)
    {
        if (financeAccountId is not { } accountId || accountId == Guid.Empty)
            return "Select an active Finance account in the collection form before submitting this movement.";

        var accountType = await financeDbContext.FinanceAccounts.AsNoTracking()
            .Where(account => account.Id == accountId && account.IsActive)
            .Select(account => account.Type)
            .SingleOrDefaultAsync(cancellationToken);
        if (accountType is null)
            return "The selected Finance account is inactive or unavailable. Refresh the account list and choose an active account.";

        var expectedType = paymentMethod switch
        {
            "BankTransfer" => FinanceLedgerService.BankAccount,
            "Wallet" => FinanceLedgerService.Wallet,
            _ => FinanceLedgerService.CashOnHand
        };
        return string.Equals(accountType, expectedType, StringComparison.Ordinal)
            ? null
            : $"Choose a {expectedType} account for this payment method.";
    }

    private static bool IsTrustedFinancialActor(ICurrentUser currentUser) =>
        LenseeRoles.Normalize(currentUser.Role) is LenseeRoles.Accountant or LenseeRoles.Admin or LenseeRoles.ERPAdmin or LenseeRoles.CLevel;

    private static string? NormalizeCashType(string? value)
    {
        if (string.Equals(value, CashReceived, StringComparison.OrdinalIgnoreCase))
        {
            return CashReceived;
        }
        if (string.Equals(value, CashRefund, StringComparison.OrdinalIgnoreCase))
        {
            return CashRefund;
        }

        return null;
    }

    private static string? NormalizeAdjustmentType(string? value)
    {
        if (string.Equals(value, AdditionalCharge, StringComparison.OrdinalIgnoreCase))
        {
            return AdditionalCharge;
        }
        if (string.Equals(value, BalanceReduction, StringComparison.OrdinalIgnoreCase))
        {
            return BalanceReduction;
        }
        if (string.Equals(value, CashRefund, StringComparison.OrdinalIgnoreCase))
        {
            return CashRefund;
        }

        return null;
    }

    private static FinancialAdjustmentResponse ToAdjustmentResponse(FinancialAdjustment adjustment, IReadOnlyDictionary<Guid, User> userLookup, string? operationNumber = null) =>
        new(adjustment.Id, adjustment.MerchantId, adjustment.OperationId, adjustment.AdjustmentType, adjustment.Amount, adjustment.Status, adjustment.Notes, adjustment.CreatedBy, GetUserDisplayName(adjustment.CreatedBy, userLookup), adjustment.CreatedAt, operationNumber, adjustment.ReviewedBy, GetUserDisplayName(adjustment.ReviewedBy, userLookup), adjustment.ReviewedAt, adjustment.RejectionReason, adjustment.ReturnEntitlementId)
        {
            Reference = adjustment.Reference,
            RefundTransactionReference = PaymentReferenceService.FormatExternalTransactionReference(adjustment.RefundPaymentMethod, adjustment.RefundTransactionReference)
        };

    private static IReadOnlyList<PaymentStageResponse> BuildPaymentStages(
        MainPaymentLog log,
        IReadOnlyList<CashRecord> cashRecords,
        IReadOnlyList<FinancialAdjustment> adjustments,
        IReadOnlyDictionary<Guid, User> userLookup,
        IReadOnlyDictionary<Guid, PaymentOperationContext> operationLookup)
    {
        operationLookup.TryGetValue(log.OperationId, out var operation);
        var stages = new List<PaymentStageResponse>
        {
            new(
                "PaymentLogOpened",
                log.InitializedAt,
                GetUserDisplayName(log.InitializedBy, userLookup),
                log.TotalAmount,
                log.PaymentMethod,
                log.Status,
                log.Notes,
                operation?.OperationNumber)
        };

        if (log.AssignedAt.HasValue)
        {
            stages.Add(new PaymentStageResponse(
                "PaymentAssigned",
                log.AssignedAt.Value,
                GetUserDisplayName(log.AssignedTo, userLookup) ?? GetUserDisplayName(log.LastModifiedBy, userLookup),
                log.TotalAmount,
                log.PaymentMethod,
                PendingAccountant,
                null,
                operation?.OperationNumber));
        }

        foreach (var subLog in log.InstallmentSubLogs.OrderBy(sub => sub.DraftedAt))
        {
            stages.Add(new PaymentStageResponse(
                "InstallmentDrafted",
                subLog.DraftedAt,
                GetUserDisplayName(subLog.DraftedBy, userLookup),
                subLog.Amount,
                subLog.PaymentMethod ?? log.PaymentMethod,
                subLog.SubLogStatus,
                subLog.Notes,
                operation?.OperationNumber));

            if (subLog.ConfirmedAt.HasValue)
            {
                stages.Add(new PaymentStageResponse(
                    subLog.SubLogStatus == Rejected ? "InstallmentRejected" : "InstallmentApproved",
                    subLog.ConfirmedAt.Value,
                    GetUserDisplayName(subLog.ConfirmedBy, userLookup),
                    subLog.Amount,
                    subLog.PaymentMethod ?? log.PaymentMethod,
                    subLog.SubLogStatus,
                    subLog.RejectionReason ?? subLog.Notes,
                    operation?.OperationNumber));
            }
        }

        foreach (var record in cashRecords.OrderBy(record => record.PaymentDate))
        {
            stages.Add(new PaymentStageResponse(
                record.PaymentType == CashRefund ? "CashRefundRecorded" : "CashReceiptRecorded",
                record.PaymentDate,
                GetUserDisplayName(record.CreatedBy, userLookup),
                record.Amount,
                record.SubType ?? record.PaymentType,
                record.Status,
                record.Notes,
                operation?.OperationNumber));
        }

        if (string.Equals(log.PaymentMethod, "CashHandToHand", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(log.Status, PaymentCompleted, StringComparison.OrdinalIgnoreCase))
        {
            stages.Add(new PaymentStageResponse(
                "CashReceiptApproved",
                log.LastModifiedAt,
                GetUserDisplayName(log.LastModifiedBy, userLookup),
                log.AmountPaid,
                log.PaymentMethod,
                log.Status,
                log.Notes,
                operation?.OperationNumber));
        }

        foreach (var adjustment in adjustments.OrderBy(adjustment => adjustment.CreatedAt))
        {
            stages.Add(new PaymentStageResponse(
                adjustment.AdjustmentType,
                adjustment.CreatedAt,
                GetUserDisplayName(adjustment.CreatedBy, userLookup),
                adjustment.Amount,
                adjustment.AdjustmentType,
                adjustment.Status,
                adjustment.Notes,
                operation?.OperationNumber));
        }

        return stages;
    }

    private static IReadOnlyList<PaymentHistoryResponse> BuildHistoryRowsFromLogs(
        IEnumerable<MainPaymentLog> logs,
        IReadOnlyDictionary<Guid, PaymentOperationContext> operationLookup,
        IReadOnlyDictionary<Guid, Merchant> merchantLookup,
        IReadOnlyDictionary<Guid, User> userLookup)
    {
        var rows = new List<PaymentHistoryResponse>();
        foreach (var log in logs)
        {
            operationLookup.TryGetValue(log.OperationId, out var operation);
            var effectiveMerchantId = log.MerchantId ?? operation?.MerchantId;
            var merchant = effectiveMerchantId.HasValue && merchantLookup.TryGetValue(effectiveMerchantId.Value, out var merchantValue)
                ? merchantValue
                : null;

            rows.Add(new PaymentHistoryResponse(
                log.Id,
                "PaymentLogOpened",
                log.OperationId,
                operation?.OperationNumber,
                operation?.OperationType,
                effectiveMerchantId,
                merchant?.BusinessName ?? operation?.BuyerName,
                operation?.BuyerName,
                log.PaymentMethod,
                log.TotalAmount,
                log.Status,
                log.InitializedAt,
                GetUserDisplayName(log.InitializedBy, userLookup),
                log.Notes)
            {
                Reference = log.Reference,
                PaymentLogId = log.Id
            });

            foreach (var subLog in log.InstallmentSubLogs)
            {
                var subExternalRef = PaymentReferenceService.FormatExternalTransactionReference(subLog.PaymentMethod ?? log.PaymentMethod, subLog.TransactionReference);
                rows.Add(new PaymentHistoryResponse(
                    subLog.Id,
                    "InstallmentDrafted",
                    log.OperationId,
                    operation?.OperationNumber,
                    operation?.OperationType,
                    effectiveMerchantId,
                    merchant?.BusinessName ?? operation?.BuyerName,
                    operation?.BuyerName,
                    subLog.PaymentMethod ?? log.PaymentMethod,
                    subLog.Amount,
                    subLog.SubLogStatus,
                    subLog.DraftedAt,
                    GetUserDisplayName(subLog.DraftedBy, userLookup),
                    subLog.Notes)
                {
                    Reference = subLog.Reference,
                    TransactionReference = subExternalRef,
                    PaymentLogId = log.Id
                });

                if (subLog.ConfirmedAt.HasValue)
                {
                    rows.Add(new PaymentHistoryResponse(
                        subLog.Id,
                        subLog.SubLogStatus == Rejected ? "InstallmentRejected" : "InstallmentApproved",
                        log.OperationId,
                        operation?.OperationNumber,
                        operation?.OperationType,
                        effectiveMerchantId,
                        merchant?.BusinessName ?? operation?.BuyerName,
                        operation?.BuyerName,
                        subLog.PaymentMethod ?? log.PaymentMethod,
                        subLog.Amount,
                        subLog.SubLogStatus,
                        subLog.ConfirmedAt.Value,
                        GetUserDisplayName(subLog.ConfirmedBy, userLookup),
                        subLog.RejectionReason ?? subLog.Notes)
                    {
                        Reference = subLog.Reference,
                        TransactionReference = subExternalRef,
                        PaymentLogId = log.Id
                    });
                }
            }

            if (string.Equals(log.PaymentMethod, "CashHandToHand", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(log.Status, PaymentCompleted, StringComparison.OrdinalIgnoreCase))
            {
                rows.Add(new PaymentHistoryResponse(
                    log.Id,
                    "CashReceiptApproved",
                    log.OperationId,
                    operation?.OperationNumber,
                    operation?.OperationType,
                    effectiveMerchantId,
                    merchant?.BusinessName ?? operation?.BuyerName,
                    operation?.BuyerName,
                    log.PaymentMethod,
                    log.AmountPaid,
                    log.Status,
                    log.LastModifiedAt,
                    GetUserDisplayName(log.LastModifiedBy, userLookup),
                    log.Notes)
                {
                    Reference = log.Reference,
                    PaymentLogId = log.Id
                });
            }
        }

        return rows;
    }

    private static IReadOnlyList<PaymentHistoryResponse> BuildHistoryRowsFromCashRecords(
        IEnumerable<CashRecord> records,
        IReadOnlyDictionary<Guid, PaymentOperationContext> operationLookup,
        IReadOnlyDictionary<Guid, Merchant> merchantLookup,
        IReadOnlyDictionary<Guid, User> userLookup)
    {
        var rows = new List<PaymentHistoryResponse>();
        foreach (var record in records)
        {
            var operation = record.OperationId.HasValue && operationLookup.TryGetValue(record.OperationId.Value, out var operationValue) ? operationValue : null;

            rows.Add(new PaymentHistoryResponse(
                record.Id,
                record.PaymentType == CashRefund ? "CashRefundRecorded" : "CashReceiptRecorded",
                record.OperationId,
                operation?.OperationNumber,
                operation?.OperationType,
                record.MerchantId ?? operation?.MerchantId,
                operation?.BuyerName,
                operation?.BuyerName,
                record.SubType ?? record.PaymentType,
                record.Amount,
                record.Status,
                record.PaymentDate,
                GetUserDisplayName(record.CreatedBy, userLookup),
                record.Notes)
            {
                Reference = record.Reference,
                TransactionReference = PaymentReferenceService.FormatExternalTransactionReference(record.SubType, record.TransactionReference)
            });
        }

        return rows;
    }

    private static IReadOnlyList<PaymentHistoryResponse> BuildHistoryRowsFromAdjustments(
        IEnumerable<FinancialAdjustment> adjustments,
        IReadOnlyDictionary<Guid, PaymentOperationContext> operationLookup,
        IReadOnlyDictionary<Guid, Merchant> merchantLookup,
        IReadOnlyDictionary<Guid, User> userLookup)
    {
        var rows = new List<PaymentHistoryResponse>();
        foreach (var adjustment in adjustments)
        {
            var operation = adjustment.OperationId.HasValue && operationLookup.TryGetValue(adjustment.OperationId.Value, out var operationValue)
                ? operationValue
                : null;
            merchantLookup.TryGetValue(adjustment.MerchantId, out var merchant);

            rows.Add(new PaymentHistoryResponse(
                adjustment.Id,
                adjustment.AdjustmentType,
                adjustment.OperationId,
                operation?.OperationNumber,
                operation?.OperationType,
                adjustment.MerchantId,
                merchant?.BusinessName ?? operation?.BuyerName,
                operation?.BuyerName,
                adjustment.AdjustmentType,
                adjustment.Amount,
                adjustment.Status,
                adjustment.CreatedAt,
                GetUserDisplayName(adjustment.CreatedBy, userLookup),
                adjustment.Notes)
            {
                Reference = adjustment.Reference,
                TransactionReference = PaymentReferenceService.FormatExternalTransactionReference(adjustment.RefundPaymentMethod, adjustment.RefundTransactionReference),
                PaymentLogId = adjustment.PaymentLogId
            });
        }

        return rows;
    }

    private static async Task<Dictionary<Guid, User>> LoadUserLookupAsync(
        IdentityDbContext identityDbContext,
        IEnumerable<MainPaymentLog> logs,
        CancellationToken cancellationToken)
    {
        var ids = logs
            .SelectMany(log => new Guid?[] { log.InitializedBy, log.AssignedTo, log.LastModifiedBy }
                .Concat(log.InstallmentSubLogs.Select(sub => (Guid?)sub.DraftedBy))
                .Concat(log.InstallmentSubLogs.Select(sub => sub.ConfirmedBy)))
            .Where(id => id.HasValue && id.Value != Guid.Empty)
            .Select(id => id!.Value)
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
        IEnumerable<CashRecord> records,
        CancellationToken cancellationToken)
    {
        var ids = records
            .Select(record => record.CreatedBy)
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
        IEnumerable<FinancialAdjustment> adjustments,
        CancellationToken cancellationToken)
    {
        var ids = adjustments
            .SelectMany(adjustment => new Guid?[] { adjustment.CreatedBy, adjustment.ReviewedBy })
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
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
        IEnumerable<Guid> ids,
        CancellationToken cancellationToken)
    {
        var distinctIds = ids.Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            return [];
        }

        return await identityDbContext.Users
            .Where(user => distinctIds.Contains(user.Id))
            .ToDictionaryAsync(user => user.Id, cancellationToken);
    }

    private static async Task<Dictionary<Guid, Merchant>> LoadMerchantLookupAsync(
        CrmDbContext crmDbContext,
        IEnumerable<Guid> merchantIds,
        CancellationToken cancellationToken)
    {
        var ids = merchantIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return [];
        }

        return await crmDbContext.Merchants
            .Where(merchant => ids.Contains(merchant.Id) && !merchant.IsDeleted)
            .ToDictionaryAsync(merchant => merchant.Id, cancellationToken);
    }

    private static string? GetUserDisplayName(Guid? userId, IReadOnlyDictionary<Guid, User> userLookup)
    {
        if (!userId.HasValue || userId.Value == Guid.Empty)
        {
            return null;
        }

        return userLookup.TryGetValue(userId.Value, out var user)
            ? (string.IsNullOrWhiteSpace(user.FullName) ? user.Username : user.FullName)
            : userId.Value.ToString();
    }

    private static async Task<MainPaymentLog?> LoadPaymentLogForUpdateAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        CancellationToken cancellationToken)
    {
        if (paymentsDbContext.Database.IsRelational())
        {
            await paymentsDbContext.Database.ExecuteSqlInterpolatedAsync(
                $"select 1 from payments.main_payment_logs where id = {id} and is_deleted = false for update",
                cancellationToken);
        }

        return await paymentsDbContext.MainPaymentLogs
            .Include(value => value.InstallmentSubLogs)
            .FirstOrDefaultAsync(value => value.Id == id && !value.IsDeleted, cancellationToken);
    }

    private static async Task<OperationLog?> LoadOperationForUpdateAsync(
        Guid id,
        OperationsDbContext operationsDbContext,
        CancellationToken cancellationToken)
    {
        if (operationsDbContext.Database.IsRelational())
        {
            await operationsDbContext.Database.ExecuteSqlInterpolatedAsync(
                $"select 1 from operations.operation_logs where id = {id} and is_deleted = false for update",
                cancellationToken);
        }

        return await operationsDbContext.OperationLogs
            .Include(operation => operation.OperationLines)
            .FirstOrDefaultAsync(operation => operation.Id == id && !operation.IsDeleted, cancellationToken);
    }

    private static async Task<FinancialAdjustment?> LoadFinancialAdjustmentForUpdateAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        CancellationToken cancellationToken)
    {
        if (paymentsDbContext.Database.IsRelational())
        {
            await paymentsDbContext.Database.ExecuteSqlInterpolatedAsync(
                $"select 1 from payments.financial_adjustments where id = {id} for update",
                cancellationToken);
        }

        return await paymentsDbContext.FinancialAdjustments.FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
    }

    private static async Task<MerchantAccountCollectionDraft?> LoadMerchantAccountCollectionDraftForUpdateAsync(
        Guid id,
        PaymentsDbContext paymentsDbContext,
        CancellationToken cancellationToken)
    {
        if (paymentsDbContext.Database.IsRelational())
        {
            await paymentsDbContext.Database.ExecuteSqlInterpolatedAsync(
                $"select 1 from payments.merchant_account_collection_drafts where \"Id\" = {id} for update",
                cancellationToken);
        }

        return await paymentsDbContext.MerchantAccountCollectionDrafts
            .Include(value => value.Account)
            .FirstOrDefaultAsync(value => value.Id == id, cancellationToken);
    }

    private static async Task<Guid?> SelectLeastLoadedAccountantAsync(
        IdentityDbContext identityDbContext,
        PaymentsDbContext paymentsDbContext,
        CancellationToken cancellationToken)
    {
        var accountants = await identityDbContext.Users.AsNoTracking()
            .Where(user => user.IsActive && user.Role == LenseeRoles.Accountant)
            .Select(user => user.Id)
            .OrderBy(id => id)
            .ToListAsync(cancellationToken);
        if (accountants.Count == 0) return null;

        var paymentAssignments = await paymentsDbContext.MainPaymentLogs.AsNoTracking()
            .Where(log => log.AssignedTo.HasValue && accountants.Contains(log.AssignedTo.Value) &&
                log.Status != PaymentCompleted && log.Status != Rejected && !log.IsDeleted)
            .GroupBy(log => log.AssignedTo!.Value)
            .Select(group => new { UserId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(value => value.UserId, value => value.Count, cancellationToken);
        var collectionAssignments = await paymentsDbContext.MerchantAccountCollectionDrafts.AsNoTracking()
            .Where(draft => draft.AssignedTo.HasValue && accountants.Contains(draft.AssignedTo.Value) &&
                (draft.Status == Draft || draft.Status == PendingAdminReview))
            .GroupBy(draft => draft.AssignedTo!.Value)
            .Select(group => new { UserId = group.Key, Count = group.Count() })
            .ToDictionaryAsync(value => value.UserId, value => value.Count, cancellationToken);

        return accountants
            .OrderBy(id => paymentAssignments.GetValueOrDefault(id) + collectionAssignments.GetValueOrDefault(id))
            .ThenBy(id => id)
            .First();
    }

    private static void RecalculateInstallmentAggregates(MainPaymentLog log)
    {
        log.AmountPaid = log.InstallmentSubLogs
            .Where(value => value.SubLogStatus == ConfirmedPayment)
            .Sum(value => value.Amount);
        log.PendingAmount = log.InstallmentSubLogs
            .Where(value => value.SubLogStatus is Draft or PendingAdminReview)
            .Sum(value => value.Amount);
        log.Status = log.AmountPaid >= log.TotalAmount ? PaymentCompleted : PendingAccountant;
    }

    private static async Task AddPaymentAuditAsync(
        IdentityDbContext identityDbContext,
        ICurrentUser currentUser,
        HttpContext httpContext,
        string action,
        Guid paymentLogId,
        object changedFields,
        DateTime now,
        CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } userId)
        {
            return;
        }

        var actor = await identityDbContext.Users.AsNoTracking()
            .Where(user => user.Id == userId)
            .Select(user => new { user.FullName, user.Username, user.Role })
            .SingleOrDefaultAsync(cancellationToken);

        identityDbContext.AuditLogs.Add(new AuditLog
        {
            Id = Guid.NewGuid(),
            EntityType = "Payment",
            EntityId = paymentLogId,
            Action = action,
            ChangedFields = JsonSerializer.Serialize(changedFields, JsonOptions),
            UserId = userId,
            ActorType = actor?.Role ?? currentUser.Role,
            ActorName = actor is null
                ? "Full name unavailable"
                : string.IsNullOrWhiteSpace(actor.FullName) ? actor.Username : actor.FullName,
            IpAddress = httpContext.Connection.RemoteIpAddress?.ToString(),
            CreatedAt = now
        });
        httpContext.Items[AuditMutationMiddleware.AuditWrittenItemKey] = true;
    }

    private static MerchantAccountCollectionDraftResponse ToMerchantAccountCollectionDraftResponse(
        MerchantAccountCollectionDraft draft,
        IReadOnlyDictionary<Guid, User>? users = null) =>
        new(
            draft.Id,
            draft.Reference,
            draft.Account.MerchantId,
            draft.Amount,
            draft.PaymentMethod,
            PaymentReferenceService.FormatExternalTransactionReference(draft.PaymentMethod, draft.TransactionReference),
            draft.Status,
            draft.DraftedBy,
            draft.DraftedAt,
            draft.AssignedTo,
            draft.AssignedAt,
            draft.ConfirmedBy,
            draft.ConfirmedAt,
            draft.RejectionReason,
            draft.Notes,
            draft.AllocationsJson,
            GetUserDisplayName(draft.DraftedBy, users ?? new Dictionary<Guid, User>()),
            GetUserDisplayName(draft.AssignedTo, users ?? new Dictionary<Guid, User>()),
            GetUserDisplayName(draft.ConfirmedBy, users ?? new Dictionary<Guid, User>()),
            draft.SourceOperationId,
            draft.FinanceAccountId);

    private static void AddPaymentWorkflowAudit(
        PaymentsDbContext paymentsDbContext,
        string action,
        string? previousStatus,
        string? newStatus,
        Guid? merchantId,
        Guid? operationId,
        Guid? paymentLogId,
        Guid? collectionDraftId,
        Guid actorId,
        DateTime occurredAt,
        decimal? amount,
        string? paymentMethod,
        string? reason,
        HttpContext? httpContext,
        string? idempotencyKey,
        object? data)
    {
        paymentsDbContext.PaymentAuditEvents.Add(new PaymentAuditEvent
        {
            Id = Guid.NewGuid(),
            Action = action,
            PreviousStatus = previousStatus,
            NewStatus = newStatus,
            MerchantId = merchantId,
            OperationId = operationId,
            PaymentLogId = paymentLogId,
            CollectionDraftId = collectionDraftId,
            ActorId = actorId,
            OccurredAt = occurredAt,
            Amount = amount,
            PaymentMethod = paymentMethod,
            Reason = reason,
            CorrelationId = httpContext?.TraceIdentifier,
            IdempotencyKey = idempotencyKey,
            DataJson = data is null ? null : JsonSerializer.Serialize(data, JsonOptions)
        });
    }

    private static string DescribeMerchantEntry(string entryType) => entryType switch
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

    private static string DescribeMovementMethod(string? method) => method switch
    {
        "CashHandToHand" => "Cash in hand",
        "CashTransaction" => "Bank transfer",
        "BankTransfer" => "Bank transfer",
        "Wallet" => "Wallet",
        _ => "-"
    };
}

public sealed record InitializePaymentRequest(Guid OperationId, string? PaymentMethod, string? Notes);

public sealed record AssignPaymentRequest(Guid? AccountantUserId);

public sealed record PaymentSubLogRequest(decimal Amount, string? PaymentMethod, DateOnly? DateReceived, string? Notes, string? TransactionReference = null, bool SubmitForReview = true, Guid? FinanceAccountId = null);

public sealed record RejectionRequest(string? Reason);

public sealed record CollectionRejectionRequest(string? Reason);

public sealed record CashRecordRequest(string? OperationId, string? PaymentType, string? SubType, decimal Amount, string? Notes, string? PaymentMethod = null, string? TransactionReference = null, Guid? FinanceAccountId = null);

public sealed record FinancialAdjustmentRequest(Guid MerchantId, string? OperationId, string AdjustmentType, decimal Amount, string? Notes);

public sealed record ReturnEntitlementReservationRequest(decimal Amount, string? SettlementMethod, string? Notes);
public sealed record ReturnEntitlementValuationRequest(decimal Amount, string? VerbalPrincipalName, string? Notes, string? Scope = null);
public sealed record ReturnEntitlementWaiverRequest(string? Scope, decimal Amount, string? Reason);
public sealed record ReturnEntitlementWaiverDecisionRequest(string? Reason);
public sealed record ReturnEntitlementWaiverResponse(Guid Id, string Scope, decimal Amount, string Reason, string Status, Guid RequestedById, string? RequestedByName, DateTime RequestedAt, Guid? ReviewedById, string? ReviewedByName, DateTime? ReviewedAt, string? RejectionReason);
public sealed record ReturnEntitlementSettlementRequest(decimal Amount, string? SettlementMethod, string? Notes, Guid? FinanceAccountId = null, string? TransactionReference = null, string? SettlementScope = null, decimal? TransferFeeAmount = null, string? RefundPaymentMethod = null);
public sealed record ReturnEntitlementSettlementResponse(Guid ReturnEntitlementId, string EntitlementStatus, decimal ReservedAmount, decimal SettledAmount, Guid? FinancialAdjustmentId, Guid? CashRecordId, string SettlementStatus);
public sealed record FailedDeliveryGatewayRefundRequest(decimal Amount, string? RefundReference, string? Notes = null);

public sealed record ReturnEntitlementResponse(
    Guid Id, Guid ReturnOperationId, Guid? OriginalSaleOperationId, Guid? MerchantId,
    string BeneficiaryKind, string? BuyerName, string? PaymentTrack, string? OriginalPaymentReference,
    decimal NormalAmount, decimal ExceptionAmount, decimal ReservedAmount, decimal SettledAmount,
    decimal RemainingAmount, string Status, string? Notes, DateTime CreatedAt,
    decimal SettleableAmount = 0m, decimal ExceptionHeldAmount = 0m,
    string? OriginalPaymentStatus = null, decimal? OriginalPaymentRemainingAmount = null,
    decimal SourcePayableAmount = 0m, decimal AccountLevelApprovedAmount = 0m,
    decimal AccountLevelPayableAmount = 0m, decimal UnvaluedExceptionAmount = 0m,
    decimal SourceAvailable = 0m, decimal ValuationAvailable = 0m, decimal ActiveReservedAmount = 0m,
    decimal TotalSettledAmount = 0m, decimal TotalWaivedAmount = 0m, decimal PendingWaiverAmount = 0m,
    string? ReservedScope = null, IReadOnlyList<ReturnEntitlementWaiverResponse>? Waivers = null, bool RequiresFinanceReview = false,
    decimal SourceSettledAmount = 0m, decimal ValuationSettledAmount = 0m,
    decimal SourceWaivedAmount = 0m, decimal ValuationWaivedAmount = 0m,
    decimal ApprovedRefundAwaitingPayoutAmount = 0m,
    decimal? RemainingSettlementAmount = null);

public sealed record PaymentOperationResolutionResponse(
    Guid OperationId,
    string OperationNumber,
    Guid? MerchantId,
    string? MerchantName,
    string OperationType,
    string RecordType,
    Guid CanonicalId,
    string Scope,
    string? PaymentReference,
    string CurrentStatus,
    IReadOnlyList<string> PermittedNextActions,
    decimal? TotalAmount = null,
    decimal? AmountPaid = null,
    decimal? RemainingAmount = null);

public sealed record CashRefundPayoutRequest(decimal Amount, string? Notes, string? PaymentMethod = null, string? TransactionReference = null, Guid? FinanceAccountId = null, decimal? TransferFeeAmount = null);

public sealed record PaymentLogListResponse(Guid Id, Guid OperationId, Guid? MerchantId, string? OperationNumber, string? OperationType, string? BuyerName, decimal TotalAmount, decimal AmountPaid, decimal RemainingAmount, string PaymentMethod, string Status, Guid? AssignedTo, DateTime LastModifiedAt, string? InitializedByName, string? AssignedToName, string? LastModifiedByName, decimal RefundDue, decimal AdjustedAmount, decimal AdditionalCharges, decimal BalanceReductions, decimal PendingCollections, decimal CompletedRefunds)
{
    public string Reference { get; init; } = "";
    public string RecordKind { get; init; } = "OtherPayment";
    public string Scope => MerchantId.HasValue ? "MerchantAccount" : "OtherPayments";
}

public sealed record PaymentLogDetailResponse(PaymentLogListResponse Log, IReadOnlyList<PaymentSubLogResponse> SubLogs, IReadOnlyList<CashRecordResponse> CashRecords, IReadOnlyList<FinancialAdjustmentResponse> Adjustments, IReadOnlyList<PaymentStageResponse> Stages, string? Notes);

public sealed record PaymentSubLogResponse(Guid Id, decimal Amount, string? PaymentMethod, DateOnly DateReceived, string Status, Guid DraftedBy, DateTime DraftedAt, Guid? ConfirmedBy, DateTime? ConfirmedAt, string? RejectionReason, string? Notes, string? DraftedByName, string? ConfirmedByName)
{
    public string Scope => MerchantId.HasValue ? "MerchantAccount" : "OtherPayments";
    public Guid? OperationId { get; init; }
    public Guid? MerchantId { get; init; }
    public string? OperationNumber { get; init; }
    public string? Reference { get; init; }
    public string? TransactionReference { get; init; }
    public string MovementMethod => PaymentMethod ?? "";
    public IReadOnlyList<string> PermittedActions => Status switch
    {
        "Draft" => ["submit"],
        "PendingAdminReview" => ["approve", "reject"],
        _ => []
    };
}

public sealed record CashRecordResponse(Guid Id, Guid? OperationId, string PaymentType, string? SubType, string? TransactionReference, decimal Amount, string Status, DateTime PaymentDate, Guid CreatedBy, string? CreatedByName, Guid? ConfirmedBy, DateTime? ConfirmedAt, string? Notes)
{
    public string Scope => MerchantId.HasValue ? "MerchantAccount" : "OtherPayments";
    public Guid? MerchantId { get; init; }
    public string? OperationNumber { get; init; }
    public string? Reference { get; init; }
    public Guid? FinanceAccountId { get; init; }
    public Guid? ReturnEntitlementId { get; init; }
    public string MovementMethod => SubType ?? "";
    public IReadOnlyList<string> PermittedActions => Status switch
    {
        "PendingAccountant" or "PendingAdminReview" => ["approve", "reject"],
        _ => []
    };
}

public sealed record FinancialAdjustmentResponse(Guid Id, Guid MerchantId, Guid? OperationId, string AdjustmentType, decimal Amount, string Status, string? Notes, Guid CreatedBy, string? CreatedByName, DateTime CreatedAt, string? OperationNumber = null, Guid? ReviewedBy = null, string? ReviewedByName = null, DateTime? ReviewedAt = null, string? RejectionReason = null, Guid? ReturnEntitlementId = null)
{
    public string Reference { get; init; } = "";
    public string? RefundTransactionReference { get; init; }
}

public sealed record PaymentHistoryResponse(Guid Id, string RecordType, Guid? OperationId, string? OperationNumber, string? OperationType, Guid? MerchantId, string? MerchantName, string? BuyerName, string? PaymentMethod, decimal Amount, string Status, DateTime HappenedAt, string? ActorName, string? Notes)
{
    public string Reference { get; init; } = "";
    public string? TransactionReference { get; init; }
    public Guid? PaymentLogId { get; init; }
    public string Scope => MerchantId.HasValue ? "MerchantAccount" : "OtherPayments";
}

public sealed record PaymentStageResponse(string StageType, DateTime HappenedAt, string? ActorName, decimal Amount, string? PaymentMethod, string Status, string? Notes, string? OperationNumber);

public sealed record MerchantAccountStatementResponse(
    Guid Id,
    string EntryType,
    string EventLabel,
    string SourceReference,
    string? PaymentMethod,
    string MethodLabel,
    decimal DebitAmount,
    decimal CreditAmount,
    decimal RunningBalance,
    DateTime PostedAt,
    Guid PostedBy);

internal sealed record PaymentOperationContext(Guid OperationId, string OperationNumber, string OperationType, Guid? MerchantId, string? BuyerName);
internal sealed record MerchantPaymentProjection(decimal TotalAmount, decimal CollectedAmount, decimal RemainingAmount);

public sealed record MerchantCollectionRequest(decimal Amount, string? PaymentMethod, string? TransactionReference, IReadOnlyList<MerchantAllocationInput>? Allocations, string? Notes, bool SubmitForReview = true, Guid? SourceOperationId = null, Guid? FinanceAccountId = null);
public sealed record CollectionWorkspaceRequest(string Scope, decimal Amount, string? PaymentMethod, string? TransactionReference, Guid? MerchantId = null, Guid? OperationId = null, DateOnly? DateReceived = null, IReadOnlyList<MerchantAllocationInput>? Allocations = null, string? Notes = null, bool SubmitForReview = true, Guid? FinanceAccountId = null);
public sealed record CollectionReassignmentRequest(Guid? AccountantUserId, string? Reason = null);
public sealed record MerchantAccountCollectionDraftResponse(Guid Id, string Reference, Guid MerchantId, decimal Amount, string PaymentMethod, string? TransactionReference, string Status, Guid DraftedBy, DateTime DraftedAt, Guid? AssignedTo, DateTime? AssignedAt, Guid? ConfirmedBy, DateTime? ConfirmedAt, string? RejectionReason, string? Notes, string? AllocationsJson, string? DraftedByName, string? AssignedToName, string? ConfirmedByName, Guid? SourceOperationId = null, Guid? FinanceAccountId = null)
{
    public string Scope => "MerchantAccount";
    public string MovementMethod => PaymentMethod;
    public IReadOnlyList<string> PermittedActions => Status switch
    {
        "Draft" => ["submit", "reassign"],
        "PendingAdminReview" => ["approve", "reject", "reassign"],
        _ => []
    };
}
public sealed record PaymentAuditEventResponse(Guid Id, string Action, string? PreviousStatus, string? NewStatus, Guid? MerchantId, Guid? OperationId, Guid? PaymentLogId, Guid? CollectionDraftId, Guid ActorId, DateTime OccurredAt, decimal? Amount, string? PaymentMethod, string? Reason, string? CorrelationId, string? IdempotencyKey, string? DataJson, string? MerchantName = null, string? OperationNumber = null, string? BuyerName = null, string? ActorName = null, string? ActorRole = null, string? TransactionReference = null, string? Scope = null, string? PaymentReference = null, string? CollectionReference = null);
public sealed record PaymentHistoryRecordResponse(string RecordType, string? RecordReference, string? LatestStatus, decimal? Amount, string? PaymentMethod, DateTime LastActivityAt, string? MerchantName, string? OperationNumber, string? BuyerName, IReadOnlyList<PaymentHistoryEventResponse> Events)
{
    public decimal? MerchantFifoRemaining { get; init; }
    public string? RecordedWorkflowStatus { get; init; }
}
public sealed record PaymentHistoryEventResponse(string Action, string? PreviousStatus, string? NewStatus, DateTime OccurredAt, decimal? Amount, string? PaymentMethod, string? Reason, string? ActorName, string? ActorRole, string? MerchantName, string? OperationNumber, string? BuyerName, string? Scope, string? DataJson);
internal sealed record PaymentAuditOperationContext(Guid Id, string OperationNumber, string? BuyerName);
internal sealed record PaymentAuditActorContext(Guid Id, string Name, string Role);
public sealed record MerchantRefundRequest(decimal Amount, string? Notes);
public sealed record MerchantRefundPayoutRequest(decimal Amount, string? PaymentMethod, string? TransactionReference, string? Notes, Guid? FinanceAccountId = null, decimal? TransferFeeAmount = null);
public sealed record MerchantAccountListResponse(Guid MerchantId, string BusinessName, decimal AmountDue, decimal CreditAvailable, decimal ReservedRefunds, decimal ConfirmedCollections, decimal NetCollected, DateTime OpenedAt, MerchantAccountClassification Classification);
public sealed record MerchantAccountDetailResponse(Guid MerchantId, string BusinessName, MerchantAccountSnapshot Balance, MerchantAccountFinancialBreakdown? Breakdown, decimal NetCollected, MerchantAccountClassification Classification, MerchantOpeningBalanceSummary? OpeningBalance = null, MerchantAccountProfileResponse? Profile = null);
public sealed record MerchantAccountProfileResponse(string ContactPersonName, IReadOnlyList<string> PhoneNumbers, string? Email, string? Address, string BusinessType, string Status);
public sealed record OpeningBalanceRequest(decimal Amount, DateOnly AsOfDate, string? Description, bool SubmitForReview = true);
public sealed record OpeningBalanceCorrectionRequest(decimal Amount, DateOnly AsOfDate, string Description);
public sealed record OpeningBalanceResponse(Guid Id, Guid MerchantId, decimal Amount, DateOnly AsOfDate, string Description, string Status, Guid CreatedBy, DateTime CreatedAt, Guid? ReviewedBy, DateTime? ReviewedAt, Guid? PostedEntryId, string? CorrelationId, Guid? ReversesChargeId = null, Guid? ReplacedByChargeId = null, string? ReviewReason = null);
public sealed record MerchantStatementDisplayRow(Guid Id, long Sequence, DateTime PostedAt, string EntryType, string EventLabel, Guid? OperationId, Guid? PaymentId, string SourceReference, decimal DebitAmount, decimal CreditAmount, decimal RunningBalance, string? PaymentMethod, string MethodLabel, string? TransactionReference, string Status, string? Notes, string ActorName, string? PaymentReference = null);
public sealed record MerchantOrderLineResponse(string ProductName, string SkuCode, int Quantity);
public sealed record MerchantOrderResponse(Guid OperationId, string OperationNumber, string OperationType, string Status, DateTime Date, IReadOnlyList<MerchantOrderLineResponse> Lines, decimal SaleTotal, decimal CollectionsAllocated, decimal AcceptedReturns, decimal AdditionalCharges, decimal AmountReductions, decimal Refunds, decimal Remaining);
