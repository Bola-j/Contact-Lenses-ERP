using Lensee.Host.Infrastructure;
using Lensee.Modules.Payments.Data;
using Lensee.SharedKernel.Abstractions;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lensee.Tests;

public sealed class FailedDeliveryReturnFinanceRepairServiceTests
{
    private sealed class FixedClock(DateTime now) : IClock
    {
        public DateTime UtcNow => now;
        public DateTime EgyptNow => now;
    }

    private static PaymentsDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>()
            .UseInMemoryDatabase($"failed-delivery-repair-{Guid.NewGuid()}")
            .Options);

    [Fact]
    public void CloseLogAfterSettlement_SettledGatewayRefund_CancelsUnpaidSaleLog()
    {
        using var db = CreateContext();
        var now = new DateTime(2026, 12, 30, 14, 0, 0, DateTimeKind.Utc);
        var opId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var log = new MainPaymentLog
        {
            Id = Guid.NewGuid(),
            Reference = "PAY-TEST-GW-1",
            OperationId = opId,
            Scope = "OtherPayments",
            TotalAmount = 350m,
            AmountPaid = 0m,
            PendingAmount = 0m,
            Status = "PendingAccountant",
            InitializedBy = actorId,
            InitializedAt = now,
            LastModifiedAt = now
        };
        var entitlement = new ReturnEntitlement
        {
            Id = Guid.NewGuid(),
            ReturnOperationId = opId,
            OriginalSaleOperationId = opId,
            BeneficiaryKind = "Anonymous",
            PaymentTrack = FailedDeliveryReturnFinanceRepairService.GatewayRefundReviewPaymentTrack,
            NormalAmount = 350m,
            SettledAmount = 350m,
            Status = "Settled",
            CreatedBy = actorId,
            CreatedAt = now
        };

        var changed = FailedDeliveryReturnFinanceRepairService.CloseLogAfterSettlement(db, log, entitlement, now, actorId);

        Assert.True(changed);
        Assert.Equal("Cancelled", log.Status);
        Assert.Equal(0m, log.PendingAmount);
        Assert.Contains("reversed after failed delivery", log.Notes);
        Assert.Single(db.PaymentAuditEvents.Local, e =>
            e.Action == "PaymentLogClosedAfterSettlement" &&
            e.PaymentLogId == log.Id &&
            e.PreviousStatus == "PendingAccountant" &&
            e.NewStatus == "Cancelled");
    }

    [Fact]
    public void CloseLogAfterSettlement_PartialGatewayRefund_LeavesSaleLogOpen()
    {
        using var db = CreateContext();
        var now = new DateTime(2026, 12, 30, 14, 0, 0, DateTimeKind.Utc);
        var opId = Guid.NewGuid();
        var log = new MainPaymentLog
        {
            Id = Guid.NewGuid(),
            Reference = "PAY-TEST-GW-2",
            OperationId = opId,
            TotalAmount = 350m,
            AmountPaid = 0m,
            Status = "PendingAccountant",
            InitializedAt = now,
            LastModifiedAt = now
        };
        var entitlement = new ReturnEntitlement
        {
            Id = Guid.NewGuid(),
            ReturnOperationId = opId,
            OriginalSaleOperationId = opId,
            BeneficiaryKind = "Anonymous",
            PaymentTrack = FailedDeliveryReturnFinanceRepairService.GatewayRefundReviewPaymentTrack,
            NormalAmount = 350m,
            SettledAmount = 100m,
            Status = "Held",
            CreatedAt = now
        };

        var changed = FailedDeliveryReturnFinanceRepairService.CloseLogAfterSettlement(db, log, entitlement, now, Guid.Empty);

        Assert.False(changed);
        Assert.Equal("PendingAccountant", log.Status);
        Assert.Empty(db.PaymentAuditEvents.Local);
    }

    [Fact]
    public void CloseLogAfterSettlement_SettledUnlinkedReturn_CompletesReturnLog()
    {
        using var db = CreateContext();
        var now = new DateTime(2026, 12, 30, 14, 0, 0, DateTimeKind.Utc);
        var returnOpId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var log = new MainPaymentLog
        {
            Id = Guid.NewGuid(),
            Reference = "PAY-TEST-RET-1",
            OperationId = returnOpId,
            Scope = "OtherPayments",
            TotalAmount = 350m,
            AmountPaid = 0m,
            PendingAmount = 0m,
            Status = "PendingAdminReview",
            InitializedBy = actorId,
            InitializedAt = now,
            LastModifiedAt = now
        };
        var entitlement = new ReturnEntitlement
        {
            Id = Guid.NewGuid(),
            ReturnOperationId = returnOpId,
            OriginalSaleOperationId = null,
            BeneficiaryKind = "Anonymous",
            NormalAmount = 350m,
            SettledAmount = 350m,
            Status = "Settled",
            CreatedBy = actorId,
            CreatedAt = now
        };

        var changed = FailedDeliveryReturnFinanceRepairService.CloseLogAfterSettlement(db, log, entitlement, now, actorId);

        Assert.True(changed);
        Assert.Equal("Completed", log.Status);
        Assert.Equal(0m, log.PendingAmount);
        Assert.Contains("return payout fully settled", log.Notes);
        Assert.Single(db.PaymentAuditEvents.Local, e =>
            e.Action == "PaymentLogClosedAfterSettlement" &&
            e.PaymentLogId == log.Id &&
            e.NewStatus == "Completed");
    }

    [Fact]
    public async Task RepairUnclosedSettledLogsAsync_IsIdempotent()
    {
        using var db = CreateContext();
        var now = new DateTime(2026, 12, 30, 14, 0, 0, DateTimeKind.Utc);
        var clock = new FixedClock(now);
        var gatewayOpId = Guid.NewGuid();
        var returnOpId = Guid.NewGuid();

        db.MainPaymentLogs.AddRange(
            new MainPaymentLog
            {
                Id = Guid.NewGuid(),
                Reference = "PAY-GW",
                OperationId = gatewayOpId,
                TotalAmount = 350m,
                AmountPaid = 0m,
                Status = "PendingAccountant",
                InitializedAt = now,
                LastModifiedAt = now
            },
            new MainPaymentLog
            {
                Id = Guid.NewGuid(),
                Reference = "PAY-RET",
                OperationId = returnOpId,
                TotalAmount = 900m,
                AmountPaid = 0m,
                Status = "PendingAdminReview",
                InitializedAt = now,
                LastModifiedAt = now
            });
        db.ReturnEntitlements.AddRange(
            new ReturnEntitlement
            {
                Id = Guid.NewGuid(),
                ReturnOperationId = gatewayOpId,
                OriginalSaleOperationId = gatewayOpId,
                BeneficiaryKind = "Anonymous",
                PaymentTrack = FailedDeliveryReturnFinanceRepairService.GatewayRefundReviewPaymentTrack,
                NormalAmount = 350m,
                SettledAmount = 350m,
                Status = "Settled",
                CreatedAt = now
            },
            new ReturnEntitlement
            {
                Id = Guid.NewGuid(),
                ReturnOperationId = returnOpId,
                OriginalSaleOperationId = null,
                BeneficiaryKind = "Anonymous",
                NormalAmount = 900m,
                SettledAmount = 900m,
                Status = "Settled",
                CreatedAt = now
            });
        await db.SaveChangesAsync();

        var firstRun = await FailedDeliveryReturnFinanceRepairService.RepairUnclosedSettledLogsAsync(db, clock, CancellationToken.None);
        var secondRun = await FailedDeliveryReturnFinanceRepairService.RepairUnclosedSettledLogsAsync(db, clock, CancellationToken.None);

        Assert.Equal(2, firstRun);
        Assert.Equal(0, secondRun);
        Assert.Equal("Cancelled", (await db.MainPaymentLogs.SingleAsync(l => l.OperationId == gatewayOpId)).Status);
        Assert.Equal("Completed", (await db.MainPaymentLogs.SingleAsync(l => l.OperationId == returnOpId)).Status);
        Assert.Equal(2, await db.PaymentAuditEvents.CountAsync(e => e.Action == "PaymentLogClosedAfterSettlement"));
    }

    [Fact]
    public async Task RepairUnclosedSettledLogsAsync_BackfillsPaymentCompletedForConfirmedSubLogs_Idempotently()
    {
        using var db = CreateContext();
        var now = new DateTime(2026, 12, 30, 14, 0, 0, DateTimeKind.Utc);
        var clock = new FixedClock(now);
        var opId = Guid.NewGuid();
        var logId = Guid.NewGuid();
        var reviewerId = Guid.NewGuid();

        db.MainPaymentLogs.Add(new MainPaymentLog
        {
            Id = logId,
            Reference = "PAY-SUB-DONE",
            OperationId = opId,
            Scope = "OtherPayments",
            TotalAmount = 400m,
            AmountPaid = 400m,
            PendingAmount = 0m,
            Status = "Completed",
            InitializedAt = now,
            LastModifiedAt = now,
            InstallmentSubLogs =
            [
                new InstallmentSubLog
                {
                    Id = Guid.NewGuid(),
                    MainLogId = logId,
                    Reference = "SUB-DONE",
                    Amount = 400m,
                    PaymentMethod = "CashHandToHand",
                    SubLogStatus = "Confirmed",
                    DraftedAt = now,
                    ConfirmedBy = reviewerId,
                    ConfirmedAt = now
                }
            ]
        });
        await db.SaveChangesAsync();

        var firstRun = await FailedDeliveryReturnFinanceRepairService.RepairUnclosedSettledLogsAsync(db, clock, CancellationToken.None);
        var secondRun = await FailedDeliveryReturnFinanceRepairService.RepairUnclosedSettledLogsAsync(db, clock, CancellationToken.None);

        Assert.Equal(1, firstRun);
        Assert.Equal(0, secondRun);
        Assert.Single(db.PaymentAuditEvents, e =>
            e.PaymentLogId == logId &&
            e.Action == "PaymentCompleted" &&
            e.NewStatus == "Completed" &&
            e.DataJson == null);
    }
}
