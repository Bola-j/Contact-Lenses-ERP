using Lensee.SharedKernel.Abstractions;
using Lensee.Modules.Notifications.Data;
using Lensee.Modules.Payments.Data;
using Lensee.Modules.Operations.Data;
using Lensee.SharedKernel.Security;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Host.Infrastructure;

public sealed class OperationalScheduleWorker : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OperationalScheduleWorker> _logger;

    public OperationalScheduleWorker(IServiceScopeFactory scopeFactory, ILogger<OperationalScheduleWorker> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Catch up once when the host starts. The worker may have been offline
        // across Cairo midnight (for example, while its Docker container was
        // stopped); the persisted Scheduled run key makes this safe if the
        // same Cairo day's run already completed before a restart.
        while (!stoppingToken.IsCancellationRequested)
        {
            while (!stoppingToken.IsCancellationRequested && !await RunScheduledJobsSafelyAsync(stoppingToken))
            {
                // Keep retrying after a transient database or dependency failure
                // instead of postponing the missed daily run until tomorrow.
                await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
            }
            if (stoppingToken.IsCancellationRequested) break;

            using var clockScope = _scopeFactory.CreateScope();
            var now = clockScope.ServiceProvider.GetRequiredService<IClock>().EgyptNow;
            var next = now.Date.AddDays(1);
            var delay = next - now;
            if (delay > TimeSpan.Zero) await Task.Delay(delay, stoppingToken);
            if (stoppingToken.IsCancellationRequested) break;
        }
    }

    private async Task<bool> RunScheduledJobsSafelyAsync(CancellationToken cancellationToken)
    {
        try
        {
            await RunScheduledJobsAsync(cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown is expected and must not be reported as a failed job.
            return false;
        }
        catch (Exception exception)
        {
            // A scheduled maintenance failure must never terminate the API host.
            // ExecuteAsync retries after a short delay when dependencies recover.
            _logger.LogError(exception, "Operational scheduled jobs failed; the next scheduled run will retry.");
            return false;
        }
    }

    private async Task RunScheduledJobsAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var replenishment = scope.ServiceProvider.GetRequiredService<TargetReplenishmentService>();
        await replenishment.RunAsync("Scheduled", null, null, cancellationToken);
        var alerts = scope.ServiceProvider.GetRequiredService<OperationalAlertScheduler>();
        await alerts.RunAsync(cancellationToken);
    }

}

public sealed class OperationalAlertScheduler
{
    private readonly IClock _clock;
    private readonly PaymentsDbContext _payments;
    private readonly NotificationsDbContext _notifications;
    private readonly OperationsDbContext _operations;
    private readonly MerchantAccountService _merchantAccounts;
    public OperationalAlertScheduler(IClock clock, PaymentsDbContext payments, NotificationsDbContext notifications, OperationsDbContext operations, MerchantAccountService merchantAccounts) { _clock = clock; _payments = payments; _notifications = notifications; _operations = operations; _merchantAccounts = merchantAccounts; }
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var now = _clock.EgyptNow;
        var cutoff = now.AddHours(-24);
        var operations = await _operations.OperationLogs.Include(value => value.OperationVersions).Where(value => !value.IsDeleted && (value.OperationType == "Reserve" || value.OperationType == "WholesaleSale" || value.OperationType == "RetailSale") && (value.Status == "Reserved" || value.Status == "Shipped")).ToListAsync(cancellationToken);
        foreach (var operation in operations)
        {
            var transition = operation.OperationVersions.OrderByDescending(value => value.EditedAt).Select(value => (DateTime?)value.EditedAt).FirstOrDefault() ?? operation.CreatedAt;
            if (transition >= cutoff) continue;
            foreach (var role in new[] { LenseeRoles.Admin, LenseeRoles.CLevel })
            {
                var context = System.Text.Json.JsonSerializer.Serialize(new { operation.Status, transition });
                if (await _notifications.NotificationLogs.AnyAsync(value => value.AlertType == "UnresolvedReserves" && value.ReferenceId == operation.Id && value.TargetRole == role && value.ReferenceContextJson == context, cancellationToken)) continue;
                var id = Guid.NewGuid();
                _notifications.NotificationLogs.Add(new NotificationLog { Id = id, AlertType = "UnresolvedReserves", Message = $"{operation.OperationNumber} remains {operation.Status} for {(int)(now - transition).TotalHours} hour(s). Review and progress the operation.", ReferenceId = operation.Id, ReferenceType = "Operation", ReferenceCode = operation.OperationNumber, TargetRole = role, Channel = "InApp", CreatedAt = now, ReferenceContextJson = context });
            }
        }
        await _notifications.SaveChangesAsync(cancellationToken);
        if (now.DayOfWeek != DayOfWeek.Friday) return;
        var weekKey = $"OPENPAY-{DateOnly.FromDateTime(now):yyyyMMdd}";
        var logs = await _payments.MainPaymentLogs
            .Include(value => value.InstallmentSubLogs)
            .Where(value => !value.IsDeleted && value.MerchantId == null && value.Status != "Completed" && value.Status != "Cancelled" && value.Status != "Rejected")
            .ToListAsync(cancellationToken);
        var operationIds = logs.Select(value => value.OperationId).ToArray();
        var logIds = logs.Select(value => value.Id).ToArray();
        var cashByOperation = (await _payments.CashRecords.Where(value => value.OperationId.HasValue && operationIds.Contains(value.OperationId.Value)).ToListAsync(cancellationToken))
            .GroupBy(value => value.OperationId!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<CashRecord>)group.ToList());
        var adjustmentsByLog = (await _payments.FinancialAdjustments.Where(value => value.PaymentLogId.HasValue && logIds.Contains(value.PaymentLogId.Value)).ToListAsync(cancellationToken))
            .GroupBy(value => value.PaymentLogId!.Value)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<FinancialAdjustment>)group.ToList());
        var balances = logs.Select(log => PaymentBalanceCalculator.Calculate(log, adjustmentsByLog.GetValueOrDefault(log.Id, []), cashByOperation.GetValueOrDefault(log.OperationId, []))).ToList();
        var merchantIds = await _payments.MerchantReceivableAccounts.AsNoTracking()
            .Select(value => value.MerchantId)
            .Distinct()
            .ToArrayAsync(cancellationToken);
        var merchantProjections = await _merchantAccounts.GetSettlementProjectionsAsync(merchantIds, cancellationToken);
        var openMerchants = merchantProjections.Values.Where(value => value.AmountDue > 0.0001m).ToList();
        var merchantTotalLiability = openMerchants.Sum(value => value.SettlementLiabilityByOperation.Values.Sum() + value.OpeningRemaining);
        var merchantDue = openMerchants.Sum(value => value.AmountDue);
        var total = balances.Sum(value => value.AdjustedAmount) + merchantTotalLiability;
        var paid = balances.Sum(value => value.ConfirmedCollections) + Math.Max(merchantTotalLiability - merchantDue, 0m);
        var remaining = balances.Sum(value => value.RemainingAmount) + merchantDue;
        var refundDue = balances.Sum(value => value.RefundDue);
        var statuses = string.Join(", ", logs.GroupBy(value => value.Status).OrderBy(value => value.Key).Select(value => $"{value.Key}: {value.Count()}"));
        var message = $"Open-payment weekly summary: {logs.Count} log(s), {openMerchants.Count} merchant(s), total {total:0.##}, paid {paid:0.##}, remaining {remaining:0.##}, refund due {refundDue:0.##}. Statuses: {(statuses.Length == 0 ? "none" : statuses)}.";
        foreach (var role in new[] { LenseeRoles.Admin, LenseeRoles.ERPAdmin, LenseeRoles.CLevel, LenseeRoles.Accountant })
        {
            if (await _notifications.NotificationLogs.AnyAsync(value => value.AlertType == "OpenPaymentWeeklySummary" && value.ReferenceCode == weekKey && value.TargetRole == role, cancellationToken)) continue;
            var id = Guid.NewGuid();
            _notifications.NotificationLogs.Add(new NotificationLog { Id = id, AlertType = "OpenPaymentWeeklySummary", Message = message, ReferenceType = "PaymentLog", ReferenceCode = weekKey, ReferenceTitle = "Open-payment weekly summary", TargetRole = role, Channel = "InApp", CreatedAt = now });
        }
        await _notifications.SaveChangesAsync(cancellationToken);
    }
}
