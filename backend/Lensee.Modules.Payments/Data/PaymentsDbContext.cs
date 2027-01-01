using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Lensee.Modules.Payments.Data;

public partial class PaymentsDbContext : DbContext
{
    public PaymentsDbContext(DbContextOptions<PaymentsDbContext> options)
        : base(options)
    {
    }

    public virtual DbSet<CashRecord> CashRecords { get; set; }

    public virtual DbSet<InstallmentSubLog> InstallmentSubLogs { get; set; }

    public virtual DbSet<FinancialAdjustment> FinancialAdjustments { get; set; }

    public virtual DbSet<ReturnEntitlement> ReturnEntitlements { get; set; }

    public virtual DbSet<ReturnEntitlementValuation> ReturnEntitlementValuations { get; set; }

    public virtual DbSet<ReturnEntitlementWaiver> ReturnEntitlementWaivers { get; set; }

    public virtual DbSet<PaymentIdempotencyKey> PaymentIdempotencyKeys { get; set; }

    public virtual DbSet<MainPaymentLog> MainPaymentLogs { get; set; }

    public virtual DbSet<MerchantReceivableAccount> MerchantReceivableAccounts { get; set; }

    public virtual DbSet<MerchantAccountEntry> MerchantAccountEntries { get; set; }

    public virtual DbSet<MerchantOperationObligation> MerchantOperationObligations { get; set; }

    public virtual DbSet<MerchantOpeningBalanceCharge> MerchantOpeningBalanceCharges { get; set; }


    public virtual DbSet<MerchantEntryAllocation> MerchantEntryAllocations { get; set; }
    public virtual DbSet<MerchantAllocationReconciliation> MerchantAllocationReconciliations { get; set; }

    public virtual DbSet<MerchantRefundReservation> MerchantRefundReservations { get; set; }

    public virtual DbSet<MerchantAccountClassificationSnapshot> MerchantAccountClassificationSnapshots { get; set; }

    public virtual DbSet<MerchantAccountCollectionDraft> MerchantAccountCollectionDrafts { get; set; }

    public virtual DbSet<PaymentAuditEvent> PaymentAuditEvents { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("uuid-ossp");

        modelBuilder.Entity<ReturnEntitlement>(entity =>
        {
            entity.ToTable("return_entitlements", "payments", table =>
            {
                table.HasCheckConstraint("chk_return_entitlement_status", "status in ('PendingValuation','Held','Reserved','Settled','NoSettlementRequired','Cancelled')");
                table.HasCheckConstraint("chk_return_entitlement_amounts", "normal_amount >= 0 and exception_amount >= 0 and reserved_amount >= 0 and settled_amount >= 0 and reserved_amount + settled_amount <= normal_amount + exception_amount");
                table.HasCheckConstraint("chk_return_entitlement_beneficiary", "beneficiary_kind in ('Merchant','Anonymous')");
            });
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.ReturnOperationId).IsUnique();
            entity.HasIndex(x => new { x.MerchantId, x.Status }).HasFilter("(merchant_id IS NOT NULL)");
            entity.HasIndex(x => x.IdempotencyKey).IsUnique().HasFilter("(idempotency_key IS NOT NULL)");
            entity.Property(x => x.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(x => x.ReturnOperationId).HasColumnName("return_operation_id");
            entity.Property(x => x.OriginalSaleOperationId).HasColumnName("original_sale_operation_id");
            entity.Property(x => x.MerchantId).HasColumnName("merchant_id");
            entity.Property(x => x.BeneficiaryKind).HasColumnName("beneficiary_kind").HasMaxLength(20).IsRequired();
            entity.Property(x => x.BuyerName).HasColumnName("buyer_name").HasMaxLength(255);
            entity.Property(x => x.PaymentTrack).HasColumnName("payment_track").HasMaxLength(50);
            entity.Property(x => x.OriginalPaymentReference).HasColumnName("original_payment_reference").HasMaxLength(255);
            entity.Property(x => x.NormalAmount).HasColumnName("normal_amount").HasPrecision(18, 4);
            entity.Property(x => x.ExceptionAmount).HasColumnName("exception_amount").HasPrecision(18, 4);
            entity.Property(x => x.ReservedAmount).HasColumnName("reserved_amount").HasPrecision(18, 4).HasDefaultValue(0);
            entity.Property(x => x.SettledAmount).HasColumnName("settled_amount").HasPrecision(18, 4).HasDefaultValue(0);
            entity.Property(x => x.SourceSettledAmount).HasColumnName("source_settled_amount").HasPrecision(18, 4).HasDefaultValue(0);
            entity.Property(x => x.AccountLevelSettledAmount).HasColumnName("account_level_settled_amount").HasPrecision(18, 4).HasDefaultValue(0);
            entity.Property(x => x.MerchantAccountSettledAmount).HasColumnName("merchant_account_settled_amount").HasPrecision(18, 4).HasDefaultValue(0);
            entity.Property(x => x.OtherPaymentsSettledAmount).HasColumnName("other_payments_settled_amount").HasPrecision(18, 4).HasDefaultValue(0);
            entity.Property(x => x.ReservedScope).HasColumnName("reserved_scope").HasMaxLength(30);
            entity.Property(x => x.Status).HasColumnName("status").HasMaxLength(30).HasDefaultValue("Held");
            entity.Property(x => x.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(200);
            entity.Property(x => x.CreatedBy).HasColumnName("created_by");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp without time zone").HasDefaultValueSql("CURRENT_TIMESTAMP");
            entity.Property(x => x.UpdatedBy).HasColumnName("updated_by");
            entity.Property(x => x.UpdatedAt).HasColumnName("updated_at").HasColumnType("timestamp without time zone");
            entity.Property(x => x.Notes).HasColumnName("notes");
        });

        modelBuilder.Entity<ReturnEntitlementValuation>(entity =>
        {
            entity.ToTable("return_entitlement_valuations", "payments", table =>
            {
                table.HasCheckConstraint("chk_return_entitlement_valuation_amount", "amount > 0");
            });
            entity.HasKey(value => value.Id);
            entity.Property(value => value.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(value => value.ReturnEntitlementId).HasColumnName("return_entitlement_id");
            entity.Property(value => value.Scope).HasColumnName("scope").HasMaxLength(30);
            entity.Property(value => value.Amount).HasColumnName("amount").HasPrecision(18, 4);
            entity.Property(value => value.PrincipalName).HasColumnName("principal_name").HasMaxLength(200);
            entity.Property(value => value.Note).HasColumnName("note").HasMaxLength(2000);
            entity.Property(value => value.ActorId).HasColumnName("actor_id");
            entity.Property(value => value.ValuedAt).HasColumnName("valued_at").HasColumnType("timestamp without time zone");
            entity.Property(value => value.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(200);
            entity.HasIndex(value => new { value.ReturnEntitlementId, value.IdempotencyKey }).IsUnique()
                .HasFilter("idempotency_key is not null");
        });

        modelBuilder.Entity<ReturnEntitlementWaiver>(entity =>
        {
            entity.ToTable("return_entitlement_waivers", "payments", table =>
            {
                table.HasCheckConstraint("chk_return_entitlement_waiver_amount", "amount > 0");
                table.HasCheckConstraint("chk_return_entitlement_waiver_scope", "scope in ('SourceOperation','MerchantAccount','OtherPayments')");
                table.HasCheckConstraint("chk_return_entitlement_waiver_status", "status in ('PendingReview','Approved','Rejected')");
            });
            entity.HasKey(value => value.Id);
            entity.Property(value => value.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(value => value.ReturnEntitlementId).HasColumnName("return_entitlement_id");
            entity.Property(value => value.Scope).HasColumnName("scope").HasMaxLength(30).IsRequired();
            entity.Property(value => value.Amount).HasColumnName("amount").HasPrecision(18, 4);
            entity.Property(value => value.Reason).HasColumnName("reason").IsRequired();
            entity.Property(value => value.Status).HasColumnName("status").HasMaxLength(20).IsRequired();
            entity.Property(value => value.RequestedBy).HasColumnName("requested_by");
            entity.Property(value => value.RequestedAt).HasColumnName("requested_at").HasColumnType("timestamp without time zone");
            entity.Property(value => value.ReviewedBy).HasColumnName("reviewed_by");
            entity.Property(value => value.ReviewedAt).HasColumnName("reviewed_at").HasColumnType("timestamp without time zone");
            entity.Property(value => value.RejectionReason).HasColumnName("rejection_reason");
            entity.Property(value => value.IdempotencyKey).HasColumnName("idempotency_key").HasMaxLength(200);
            entity.HasIndex(value => new { value.ReturnEntitlementId, value.IdempotencyKey }).IsUnique()
                .HasFilter("idempotency_key is not null");
            entity.HasIndex(value => new { value.ReturnEntitlementId, value.Scope, value.Status });
            entity.HasOne<ReturnEntitlement>().WithMany().HasForeignKey(value => value.ReturnEntitlementId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FinancialAdjustment>(entity =>
        {
            entity.Property(x => x.ReturnEntitlementId).HasColumnName("return_entitlement_id");
            entity.Property(x => x.ReturnSettlementScope).HasColumnName("return_settlement_scope").HasMaxLength(30);
            entity.Property(x => x.RefundFinanceAccountId).HasColumnName("refund_finance_account_id");
            entity.Property(x => x.RefundPaymentMethod).HasColumnName("refund_payment_method").HasMaxLength(50);
            entity.Property(x => x.RefundTransactionReference).HasColumnName("refund_transaction_reference").HasMaxLength(200);
            entity.Property(x => x.RefundTransferFeeAmount).HasColumnName("refund_transfer_fee_amount").HasPrecision(18, 4);
            // A return entitlement can have sequential settlement attempts (for
            // example partial balance reductions or a rejected request followed
            // by a corrected request). The entitlement row lock/state is the
            // single-active-reservation guard; historical adjustment rows remain.
            entity.HasIndex(x => x.ReturnEntitlementId).HasFilter("(return_entitlement_id IS NOT NULL)");
        });

        modelBuilder.Entity<CashRecord>(entity =>
        {
            entity.Property(x => x.ReturnEntitlementId).HasColumnName("return_entitlement_id");
            entity.Property(x => x.ReturnSettlementScope).HasColumnName("return_settlement_scope").HasMaxLength(30);
            entity.Property(x => x.TransferFeeAmount).HasColumnName("transfer_fee_amount").HasPrecision(18, 4);
            entity.HasIndex(x => x.ReturnEntitlementId).HasFilter("(return_entitlement_id IS NOT NULL)");
        });

        modelBuilder.Entity<CashRecord>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("cash_records_pkey");

            entity.ToTable("cash_records", "payments", table =>
            {
                table.HasCheckConstraint("chk_cash_payment_type", "payment_type in ('CashReceived','CashRefund')");
                table.HasCheckConstraint("chk_cash_status", "status in ('PendingAccountant','Completed','Cancelled')");
                table.HasCheckConstraint("chk_cash_amount", "amount > 0");
                table.HasCheckConstraint("chk_cash_record_scope", "operation_id is not null or merchant_id is not null");
            });

            entity.HasIndex(e => e.PaymentDate, "idx_cash_records_date").IsDescending();

            entity.HasIndex(e => e.OperationId, "idx_cash_records_operation");
            entity.HasIndex(e => e.MerchantId, "idx_cash_records_merchant").HasFilter("(merchant_id IS NOT NULL)");
            entity.HasIndex(e => e.FinancialAdjustmentId, "idx_cash_records_adjustment")
                .HasFilter("(financial_adjustment_id IS NOT NULL)");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuid_generate_v4()")
                .HasColumnName("id");
            entity.Property(e => e.Amount)
                .HasPrecision(18, 4)
                .HasColumnName("amount");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.ConfirmedBy).HasColumnName("confirmed_by");
            entity.Property(e => e.ConfirmedAt).HasColumnType("timestamp without time zone").HasColumnName("confirmed_at");
            entity.Property(e => e.FinancialAdjustmentId).HasColumnName("financial_adjustment_id");
            entity.Property(e => e.FinanceAccountId).HasColumnName("finance_account_id");
            entity.Property(e => e.Notes).HasColumnName("notes");
            entity.Property(e => e.OperationId).HasColumnName("operation_id");
            entity.Property(e => e.MerchantId).HasColumnName("merchant_id");
            entity.Property(e => e.PaymentDate)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("payment_date");
            entity.Property(e => e.PaymentType)
                .HasMaxLength(50)
                .HasDefaultValueSql("'CashReceived'::character varying")
                .HasColumnName("payment_type");
            entity.Property(e => e.Status)
                .HasMaxLength(50)
                .HasDefaultValueSql("'Completed'::character varying")
                .HasColumnName("status");
            entity.Property(e => e.SubType)
                .HasMaxLength(50)
                .HasColumnName("sub_type");
            entity.Property(e => e.TransactionReference).HasMaxLength(200).HasColumnName("transaction_reference");
        });

        modelBuilder.Entity<InstallmentSubLog>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("installment_sub_logs_pkey");

            entity.ToTable("installment_sub_logs", "payments", table =>
            {
                table.HasCheckConstraint("chk_sub_log_status", "sub_log_status in ('Draft','PendingAdminReview','Confirmed','Rejected')");
                table.HasCheckConstraint("chk_sub_log_amount", "amount >= 0");
                table.HasCheckConstraint("chk_sub_log_payment_method", "payment_method is null or payment_method in ('CashTransaction','CashHandToHand','BankTransfer','Wallet','Installment')");
            });

            entity.HasIndex(e => e.MainLogId, "idx_sub_logs_main_log");

            entity.HasIndex(e => e.SubLogStatus, "idx_sub_logs_status");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuid_generate_v4()")
                .HasColumnName("id");
            entity.Property(e => e.Amount)
                .HasPrecision(18, 4)
                .HasColumnName("amount");
            entity.Property(e => e.ConfirmedAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("confirmed_at");
            entity.Property(e => e.ConfirmedBy).HasColumnName("confirmed_by");
            entity.Property(e => e.DateReceived).HasColumnName("date_received");
            entity.Property(e => e.DraftedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("drafted_at");
            entity.Property(e => e.DraftedBy).HasColumnName("drafted_by");
            // This column was introduced by the Phase 2 finance migration.
            // Explicit mapping is required because the database convention is
            // snake_case while this legacy entity is otherwise convention-based.
            entity.Property(e => e.FinanceAccountId).HasColumnName("finance_account_id");
            entity.Property(e => e.MainLogId).HasColumnName("main_log_id");
            entity.Property(e => e.Notes).HasColumnName("notes");
            entity.Property(e => e.PaymentMethod)
                .HasMaxLength(50)
                .HasColumnName("payment_method");
            entity.Property(e => e.RejectionReason).HasColumnName("rejection_reason");
            entity.Property(e => e.TransactionReference).HasMaxLength(200).HasColumnName("transaction_reference");
            entity.Property(e => e.SubLogStatus)
                .HasMaxLength(50)
                .HasDefaultValueSql("'Draft'::character varying")
                .HasColumnName("sub_log_status");

            entity.HasOne(d => d.MainLog).WithMany(p => p.InstallmentSubLogs)
                .HasForeignKey(d => d.MainLogId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("installment_sub_logs_main_log_id_fkey");
        });

        modelBuilder.Entity<FinancialAdjustment>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("financial_adjustments_pkey");

            entity.ToTable("financial_adjustments", "payments", table =>
            {
                table.HasCheckConstraint("chk_financial_adjustment_type", "adjustment_type in ('AdditionalCharge','BalanceReduction','CashRefund')");
                table.HasCheckConstraint("chk_financial_adjustment_status", "status in ('PendingApproval','Approved','Rejected','Completed','Cancelled','LegacyUnlinked')");
                table.HasCheckConstraint("chk_financial_adjustment_amount", "amount > 0");
            });

            entity.HasIndex(e => e.MerchantId, "idx_financial_adjustments_merchant");

            entity.HasIndex(e => e.OperationId, "idx_financial_adjustments_operation").HasFilter("(operation_id IS NOT NULL)");

            entity.HasIndex(e => e.CreatedAt, "idx_financial_adjustments_created_at").IsDescending();

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuid_generate_v4()")
                .HasColumnName("id");
            entity.Property(e => e.AdjustmentType)
                .HasMaxLength(50)
                .HasColumnName("adjustment_type");
            entity.Property(e => e.Amount)
                .HasPrecision(18, 4)
                .HasColumnName("amount");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.MerchantId).HasColumnName("merchant_id");
            entity.Property(e => e.Notes).HasColumnName("notes");
            entity.Property(e => e.OperationId).HasColumnName("operation_id");
            entity.Property(e => e.PaymentLogId).HasColumnName("payment_log_id");
            entity.Property(e => e.ReversesAdjustmentId).HasColumnName("reverses_adjustment_id");
            entity.Property(e => e.ReviewedBy).HasColumnName("reviewed_by");
            entity.Property(e => e.ReviewedAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("reviewed_at");
            entity.Property(e => e.RejectionReason).HasColumnName("rejection_reason");
            entity.Property(e => e.LineageKind)
                .HasMaxLength(50)
                .HasDefaultValueSql("'SourceLinked'::character varying")
                .HasColumnName("lineage_kind");
            entity.Property(e => e.Status)
                .HasMaxLength(50)
                .HasDefaultValueSql("'PendingApproval'::character varying")
                .HasColumnName("status");
        });

        modelBuilder.Entity<PaymentIdempotencyKey>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("payment_idempotency_keys_pkey");

            entity.ToTable("payment_idempotency_keys", "payments", table =>
            {
                table.HasCheckConstraint("chk_payment_idempotency_status", "status in ('Pending','Completed')");
            });

            entity.HasIndex(e => new { e.Key, e.Scope }, "uq_payment_idempotency_key_scope").IsUnique();
            entity.HasIndex(e => e.ExpiresAt, "idx_payment_idempotency_expires_at");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuid_generate_v4()")
                .HasColumnName("id");
            entity.Property(e => e.Key).HasColumnName("key");
            entity.Property(e => e.Scope)
                .HasMaxLength(200)
                .HasColumnName("scope");
            entity.Property(e => e.RequestHash)
                .HasMaxLength(128)
                .HasColumnName("request_hash");
            entity.Property(e => e.Status)
                .HasMaxLength(50)
                .HasColumnName("status");
            entity.Property(e => e.ResponseStatusCode).HasColumnName("response_status_code");
            entity.Property(e => e.ResponseBody)
                .HasColumnType("jsonb")
                .HasColumnName("response_body");
            entity.Property(e => e.CreatedAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.LastSeenAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("last_seen_at");
            entity.Property(e => e.ExpiresAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("expires_at");
        });

        modelBuilder.Entity<MainPaymentLog>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("main_payment_logs_pkey");

            entity.ToTable("main_payment_logs", "payments", table =>
            {
                table.HasCheckConstraint("chk_main_payment_method", "payment_method is null or payment_method in ('CashHandToHand','CashTransaction','BankTransfer','Wallet')");
                table.HasCheckConstraint("chk_main_payment_scope", "scope in ('MerchantAccount','OtherPayments')");
                table.HasCheckConstraint("chk_main_payment_status", "status in ('PendingAdmin','PendingAccountant','PendingAdminReview','Completed','Rejected','Cancelled')");
                table.HasCheckConstraint("chk_main_payment_total_amount", "total_amount >= 0");
                table.HasCheckConstraint("chk_main_payment_amount_paid", "amount_paid >= 0");
                table.HasCheckConstraint("chk_main_payment_pending_amount", "pending_amount >= 0");
                table.HasCheckConstraint("chk_main_payment_paid_lte_total", "amount_paid + pending_amount <= total_amount");
            });

            entity.HasIndex(e => e.AssignedTo, "idx_main_payment_assigned").HasFilter("(assigned_to IS NOT NULL)");

            entity.HasIndex(e => e.MerchantId, "idx_main_payment_merchant");

            entity.HasIndex(e => e.OperationId, "idx_main_payment_operation");

            entity.HasIndex(e => e.OperationId, "uq_main_payment_operation_active")
                .IsUnique()
                .HasFilter("(is_deleted = false)");

            entity.HasIndex(e => e.Status, "idx_main_payment_status").HasFilter("(is_deleted = false)");

            entity.HasIndex(e => e.LastModifiedAt, "idx_main_payment_active_last_modified")
                .IsDescending()
                .HasFilter("(is_deleted = false)");

            entity.HasIndex(e => e.LastModifiedAt, "idx_main_payment_open_queue_last_modified")
                .IsDescending()
                .HasFilter("(is_deleted = false AND status <> 'Completed' AND status <> 'Rejected')");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuid_generate_v4()")
                .HasColumnName("id");
            entity.Property(e => e.AmountPaid)
                .HasPrecision(18, 4)
                .HasColumnName("amount_paid");
            entity.Property(e => e.AssignedAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("assigned_at");
            entity.Property(e => e.AssignedTo).HasColumnName("assigned_to");
            entity.Property(e => e.InitializedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("initialized_at");
            entity.Property(e => e.InitializedBy).HasColumnName("initialized_by");
            entity.Property(e => e.IsDeleted)
                .HasDefaultValue(false)
                .HasColumnName("is_deleted");
            entity.Property(e => e.LastModifiedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("last_modified_at");
            entity.Property(e => e.LastModifiedBy).HasColumnName("last_modified_by");
            entity.Property(e => e.MerchantId).HasColumnName("merchant_id");
            entity.Property(e => e.Scope)
                .HasMaxLength(30)
                .HasDefaultValue("OtherPayments")
                .HasColumnName("scope");
            entity.Property(e => e.Notes).HasColumnName("notes");
            entity.Property(e => e.OperationId).HasColumnName("operation_id");
            entity.Property(e => e.PaymentMethod)
                .HasMaxLength(50)
                .HasColumnName("payment_method");
            entity.Property(e => e.PendingAmount)
                .HasPrecision(18, 4)
                .HasDefaultValue(0m)
                .HasColumnName("pending_amount");
            entity.Property(e => e.Status)
                .HasMaxLength(50)
                .HasDefaultValueSql("'PendingAdmin'::character varying")
                .HasColumnName("status");
            entity.Property(e => e.TotalAmount)
                .HasPrecision(18, 4)
                .HasColumnName("total_amount");
        });

        modelBuilder.Entity<MerchantReceivableAccount>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.ToTable("merchant_receivable_accounts", "payments", table =>
            {
                table.HasCheckConstraint("chk_merchant_account_status", "status in ('Open','Frozen','Closed')");
                table.HasCheckConstraint("chk_merchant_account_next_sequence", "next_sequence > 0");
            });
            entity.HasIndex(value => value.MerchantId).IsUnique();
            entity.Property(value => value.Status).HasMaxLength(30).HasColumnName("status");
            entity.Property(value => value.NextSequence).HasColumnName("next_sequence");
            entity.Property(value => value.MerchantId).HasColumnName("merchant_id");
            entity.Property(value => value.OpenedAt).HasColumnType("timestamp without time zone").HasColumnName("opened_at");
            entity.Property(value => value.UpdatedAt).HasColumnType("timestamp without time zone").HasColumnName("updated_at");
            entity.Property(value => value.OpenedBy).HasColumnName("opened_by");
        });

        modelBuilder.Entity<MerchantAccountCollectionDraft>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.ToTable("merchant_account_collection_drafts", "payments", table =>
            {
                table.HasCheckConstraint("chk_merchant_collection_draft_amount", "amount > 0");
                table.HasCheckConstraint("chk_merchant_collection_draft_scope", "scope = 'MerchantAccount'");
                table.HasCheckConstraint("chk_merchant_collection_draft_status", "status in ('Draft','PendingAdminReview','Confirmed','Rejected')");
                table.HasCheckConstraint("chk_merchant_collection_draft_method", "payment_method in ('CashHandToHand','CashTransaction','BankTransfer','Wallet')");
            });
            entity.HasIndex(value => new { value.AccountId, value.Status, value.DraftedAt });
            entity.HasIndex(value => value.AssignedTo).HasFilter("(assigned_to IS NOT NULL)");
            entity.Property(value => value.AccountId).HasColumnName("account_id");
            entity.Property(value => value.Scope).HasMaxLength(30).HasDefaultValue("MerchantAccount").HasColumnName("scope");
            entity.Property(value => value.SourceOperationId).HasColumnName("source_operation_id");
            entity.Property(value => value.Amount).HasPrecision(18, 4).HasColumnName("amount");
            entity.Property(value => value.PaymentMethod).HasMaxLength(50).HasColumnName("payment_method");
            entity.Property(value => value.TransactionReference).HasMaxLength(200).HasColumnName("transaction_reference");
            entity.Property(value => value.FinanceAccountId).HasColumnName("finance_account_id");
            entity.Property(value => value.AllocationsJson).HasColumnType("jsonb").HasColumnName("allocations_json");
            entity.Property(value => value.ApprovalFifoEffectJson).HasColumnType("jsonb").HasColumnName("approval_fifo_effect_json");
            entity.Property(value => value.Notes).HasColumnName("notes");
            entity.Property(value => value.Status).HasMaxLength(50).HasColumnName("status");
            entity.Property(value => value.DraftedBy).HasColumnName("drafted_by");
            entity.Property(value => value.DraftedAt).HasColumnType("timestamp without time zone").HasColumnName("drafted_at");
            entity.Property(value => value.AssignedTo).HasColumnName("assigned_to");
            entity.Property(value => value.AssignedAt).HasColumnType("timestamp without time zone").HasColumnName("assigned_at");
            entity.Property(value => value.ConfirmedBy).HasColumnName("confirmed_by");
            entity.Property(value => value.ConfirmedAt).HasColumnType("timestamp without time zone").HasColumnName("confirmed_at");
            entity.Property(value => value.RejectionReason).HasColumnName("rejection_reason");
            entity.HasOne(value => value.Account).WithMany().HasForeignKey(value => value.AccountId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PaymentAuditEvent>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.ToTable("payment_audit_events", "payments", table =>
            {
                table.HasCheckConstraint("chk_payment_audit_amount", "amount is null or amount >= 0");
            });
            entity.HasIndex(value => value.OccurredAt).IsDescending();
            entity.HasIndex(value => new { value.MerchantId, value.OccurredAt });
            entity.HasIndex(value => new { value.PaymentLogId, value.OccurredAt });
            entity.HasIndex(value => new { value.CollectionDraftId, value.OccurredAt });
            entity.Property(value => value.Action).HasMaxLength(80).HasColumnName("action");
            entity.Property(value => value.PreviousStatus).HasMaxLength(50).HasColumnName("previous_status");
            entity.Property(value => value.NewStatus).HasMaxLength(50).HasColumnName("new_status");
            entity.Property(value => value.MerchantId).HasColumnName("merchant_id");
            entity.Property(value => value.OperationId).HasColumnName("operation_id");
            entity.Property(value => value.PaymentLogId).HasColumnName("payment_log_id");
            entity.Property(value => value.CollectionDraftId).HasColumnName("collection_draft_id");
            entity.Property(value => value.ActorId).HasColumnName("actor_id");
            entity.Property(value => value.OccurredAt).HasColumnType("timestamp without time zone").HasColumnName("occurred_at");
            entity.Property(value => value.Amount).HasPrecision(18, 4).HasColumnName("amount");
            entity.Property(value => value.PaymentMethod).HasMaxLength(50).HasColumnName("payment_method");
            entity.Property(value => value.Reason).HasColumnName("reason");
            entity.Property(value => value.CorrelationId).HasMaxLength(200).HasColumnName("correlation_id");
            entity.Property(value => value.IdempotencyKey).HasMaxLength(200).HasColumnName("idempotency_key");
            entity.Property(value => value.DataJson).HasColumnType("jsonb").HasColumnName("data_json");
        });

        modelBuilder.Entity<MerchantAccountEntry>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.ToTable("merchant_account_entries", "payments", table =>
            {
                table.HasCheckConstraint("chk_merchant_account_entry_amount", "(debit_amount > 0 and credit_amount = 0) or (credit_amount > 0 and debit_amount = 0)");
                table.HasCheckConstraint("chk_merchant_account_entry_status", "status in ('Posted','Reversed')");
                table.HasCheckConstraint("chk_merchant_account_entry_method", "payment_method is null or payment_method in ('CashHandToHand','CashTransaction','BankTransfer','Wallet')");
            });
            entity.HasIndex(value => new { value.AccountId, value.Sequence }).IsUnique();
            entity.HasIndex(value => new { value.SourceType, value.SourceId, value.EntryType }).IsUnique();
            entity.HasIndex(value => value.OperationId);
            entity.Property(value => value.AccountId).HasColumnName("account_id");
            entity.Property(value => value.Sequence).HasColumnName("sequence");
            entity.Property(value => value.EntryType).HasMaxLength(50).HasColumnName("entry_type");
            entity.Property(value => value.DebitAmount).HasPrecision(18, 4).HasColumnName("debit_amount");
            entity.Property(value => value.CreditAmount).HasPrecision(18, 4).HasColumnName("credit_amount");
            entity.Property(value => value.PaymentMethod).HasMaxLength(50).HasColumnName("payment_method");
            entity.Property(value => value.TransactionReference).HasMaxLength(200).HasColumnName("transaction_reference");
            entity.Property(value => value.SourceType).HasMaxLength(80).HasColumnName("source_type");
            entity.Property(value => value.SourceId).HasColumnName("source_id");
            entity.Property(value => value.OperationId).HasColumnName("operation_id");
            entity.Property(value => value.PaymentId).HasColumnName("payment_id");
            entity.Property(value => value.ReversesEntryId).HasColumnName("reverses_entry_id");
            entity.Property(value => value.Status).HasMaxLength(30).HasColumnName("status");
            entity.Property(value => value.PostedBy).HasColumnName("posted_by");
            entity.Property(value => value.PostedAt).HasColumnType("timestamp without time zone").HasColumnName("posted_at");
            entity.Property(value => value.Notes).HasColumnName("notes");
            entity.HasOne(value => value.Account).WithMany(value => value.Entries).HasForeignKey(value => value.AccountId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MerchantOperationObligation>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.ToTable("merchant_operation_obligations", "payments", table => table.HasCheckConstraint("chk_merchant_obligation_amount", "original_amount >= 0"));
            entity.HasIndex(value => value.OperationId).IsUnique().HasFilter("(operation_id IS NOT NULL)");
            entity.HasIndex(value => new { value.SourceType, value.SourceId }).IsUnique();
            entity.HasIndex(value => new { value.AccountId, value.Status, value.PostedAt });
            entity.Property(value => value.AccountId).HasColumnName("account_id");
            entity.Property(value => value.OperationId).HasColumnName("operation_id");
            entity.Property(value => value.SourceType).HasMaxLength(50).HasColumnName("source_type");
            entity.Property(value => value.SourceId).HasColumnName("source_id");
            entity.Property(value => value.OriginalAmount).HasPrecision(18, 4).HasColumnName("original_amount");
            entity.Property(value => value.PostedAt).HasColumnType("timestamp without time zone").HasColumnName("posted_at");
            entity.Property(value => value.Status).HasMaxLength(30).HasColumnName("status");
            entity.HasOne(value => value.Account).WithMany().HasForeignKey(value => value.AccountId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MerchantOpeningBalanceCharge>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.ToTable("merchant_opening_balance_charges", "payments", table =>
            {
                table.HasCheckConstraint("chk_opening_balance_amount", "amount > 0");
                table.HasCheckConstraint("chk_opening_balance_status", "status in ('Draft','PendingReview','Posted','Rejected','Reversed','Corrected')");
            });
            entity.HasIndex(value => new { value.MerchantId, value.Status });
            entity.HasIndex(value => value.MerchantId).IsUnique()
                .HasDatabaseName("ux_merchant_opening_one_root")
                .HasFilter("(reverses_charge_id IS NULL AND status <> 'Rejected')");
            entity.HasIndex(value => value.PostedEntryId).IsUnique().HasFilter("(posted_entry_id IS NOT NULL)");
            entity.Property(value => value.Id).HasColumnName("id");
            entity.Property(value => value.MerchantId).HasColumnName("merchant_id");
            entity.Property(value => value.Amount).HasPrecision(18, 4).HasColumnName("amount");
            entity.Property(value => value.AsOfDate).HasColumnName("as_of_date");
            entity.Property(value => value.Description).HasColumnName("description");
            entity.Property(value => value.Status).HasMaxLength(30).HasColumnName("status");
            entity.Property(value => value.CreatedBy).HasColumnName("created_by");
            entity.Property(value => value.CreatedAt).HasColumnType("timestamp without time zone").HasColumnName("created_at");
            entity.Property(value => value.ReviewedBy).HasColumnName("reviewed_by");
            entity.Property(value => value.ReviewedAt).HasColumnType("timestamp without time zone").HasColumnName("reviewed_at");
            entity.Property(value => value.ReviewReason).HasColumnName("review_reason");
            entity.Property(value => value.PostedEntryId).HasColumnName("posted_entry_id");
            entity.Property(value => value.ReversesChargeId).HasColumnName("reverses_charge_id");
            entity.Property(value => value.ReplacedByChargeId).HasColumnName("replaced_by_charge_id");
            entity.Property(value => value.CorrelationId).HasMaxLength(200).HasColumnName("correlation_id");
        });

        modelBuilder.Entity<MerchantEntryAllocation>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.ToTable("merchant_entry_allocations", "payments", table => table.HasCheckConstraint("chk_merchant_entry_allocation_amount", "amount > 0"));
            entity.HasIndex(value => new { value.EntryId, value.ObligationId }).IsUnique();
            entity.Property(value => value.Id).HasColumnName("id");
            entity.Property(value => value.EntryId).HasColumnName("entry_id");
            entity.Property(value => value.ObligationId).HasColumnName("obligation_id");
            entity.Property(value => value.Amount).HasPrecision(18, 4).HasColumnName("amount");
            entity.Property(value => value.AllocatedAt).HasColumnType("timestamp without time zone").HasColumnName("allocated_at");
            entity.Property(value => value.AllocatedBy).HasColumnName("allocated_by");
            entity.HasOne(value => value.Entry).WithMany(value => value.Allocations).HasForeignKey(value => value.EntryId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(value => value.Obligation).WithMany(value => value.Allocations).HasForeignKey(value => value.ObligationId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MerchantAllocationReconciliation>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.ToTable("merchant_allocation_reconciliations", "payments");
            entity.HasIndex(value => value.SourceAllocationId).IsUnique();
            entity.HasIndex(value => value.ReplacementAllocationId).IsUnique();
            entity.HasIndex(value => new { value.CorrectionChargeId, value.CorrelationId }).IsUnique();
            entity.Property(value => value.CorrelationId).HasMaxLength(200).HasColumnName("correlation_id");
            entity.Property(value => value.SourceAllocationId).HasColumnName("source_allocation_id");
            entity.Property(value => value.ReplacementAllocationId).HasColumnName("replacement_allocation_id");
            entity.Property(value => value.CorrectionChargeId).HasColumnName("correction_charge_id");
            entity.Property(value => value.CreatedBy).HasColumnName("created_by");
            entity.Property(value => value.CreatedAt).HasColumnType("timestamp without time zone").HasColumnName("created_at");
            entity.HasOne(value => value.SourceAllocation).WithMany().HasForeignKey(value => value.SourceAllocationId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(value => value.ReplacementAllocation).WithMany().HasForeignKey(value => value.ReplacementAllocationId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne(value => value.CorrectionCharge).WithMany().HasForeignKey(value => value.CorrectionChargeId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MerchantRefundReservation>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.ToTable("merchant_refund_reservations", "payments", table =>
            {
                table.HasCheckConstraint("chk_merchant_refund_reservation_amount", "amount > 0");
                table.HasCheckConstraint("chk_merchant_refund_reservation_status", "status in ('PendingApproval','Approved','PartiallyPaid','Paid','Rejected','Cancelled')");
                table.HasCheckConstraint("chk_merchant_refund_reservation_paid_amount", "paid_amount >= 0 and paid_amount <= amount");
            });
            entity.HasIndex(value => new { value.AccountId, value.Status });
            entity.HasIndex(value => value.FinancialAdjustmentId).IsUnique().HasFilter("financial_adjustment_id IS NOT NULL");
            entity.Property(value => value.FinancialAdjustmentId).HasColumnName("financial_adjustment_id");
            entity.Property(value => value.AccountId).HasColumnName("account_id");
            entity.Property(value => value.Amount).HasPrecision(18, 4).HasColumnName("amount");
            entity.Property(value => value.PaidAmount).HasPrecision(18, 4).HasDefaultValue(0m).HasColumnName("paid_amount");
            entity.Property(value => value.Status).HasMaxLength(30).HasColumnName("status");
            entity.Property(value => value.CreatedBy).HasColumnName("created_by");
            entity.Property(value => value.CreatedAt).HasColumnType("timestamp without time zone").HasColumnName("created_at");
            entity.Property(value => value.ApprovedBy).HasColumnName("approved_by");
            entity.Property(value => value.ApprovedAt).HasColumnType("timestamp without time zone").HasColumnName("approved_at");
            entity.Property(value => value.PayoutEntryId).HasColumnName("payout_entry_id");
            entity.Property(value => value.Notes).HasColumnName("notes");
            entity.HasOne<FinancialAdjustment>().WithMany().HasForeignKey(value => value.FinancialAdjustmentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MerchantAccountClassificationSnapshot>(entity =>
        {
            entity.HasKey(value => value.Id);
            entity.ToTable("merchant_account_classification_snapshots", "payments");
            entity.HasIndex(value => new { value.AccountId, value.CalendarYear }).IsUnique();
            entity.Property(value => value.AccountId).HasColumnName("account_id");
            entity.Property(value => value.CalendarYear).HasColumnName("calendar_year");
            entity.Property(value => value.IsPartialYear).HasColumnName("is_partial_year");
            entity.Property(value => value.Grade).HasMaxLength(10).HasColumnName("grade");
            entity.Property(value => value.Score).HasPrecision(7, 2).HasColumnName("score");
            entity.Property(value => value.FlagsJson).HasColumnType("jsonb").HasColumnName("flags_json");
            entity.Property(value => value.SettingsVersion).HasMaxLength(100).HasColumnName("settings_version");
            entity.Property(value => value.CalculatedAt).HasColumnType("timestamp without time zone").HasColumnName("calculated_at");
        });

        ConfigureCanonicalReference<MainPaymentLog>(modelBuilder, "ux_main_payment_logs_reference");
        ConfigureCanonicalReference<MerchantAccountCollectionDraft>(modelBuilder, "ux_merchant_collection_drafts_reference");
        ConfigureCanonicalReference<InstallmentSubLog>(modelBuilder, "ux_installment_sub_logs_reference");
        ConfigureCanonicalReference<CashRecord>(modelBuilder, "ux_cash_records_reference");
        ConfigureCanonicalReference<FinancialAdjustment>(modelBuilder, "ux_financial_adjustments_reference");

        OnModelCreatingPartial(modelBuilder);
    }

    private static readonly SemaphoreSlim InMemoryReferenceGate = new(1, 1);
    private static readonly Regex CanonicalReferenceSequenceRegex = new("^[A-Z]+-([0-9]{12})$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static void ConfigureCanonicalReference<TEntity>(ModelBuilder modelBuilder, string uniqueIndexName) where TEntity : class
    {
        var entity = modelBuilder.Entity<TEntity>();
        var property = entity.Property<string>("Reference")
            .HasColumnName("reference")
            .HasMaxLength(24)
            .IsRequired()
            .ValueGeneratedOnAdd();
        property.Metadata.SetAfterSaveBehavior(PropertySaveBehavior.Ignore);
        entity.HasIndex("Reference").IsUnique().HasDatabaseName(uniqueIndexName);
    }

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        if (!Database.IsRelational())
        {
            InMemoryReferenceGate.Wait();
            try
            {
                ApplyInMemoryCanonicalReferences();
                return base.SaveChanges(acceptAllChangesOnSuccess);
            }
            finally
            {
                InMemoryReferenceGate.Release();
            }
        }
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (!Database.IsRelational())
        {
            await InMemoryReferenceGate.WaitAsync(cancellationToken);
            try
            {
                ApplyInMemoryCanonicalReferences();
                return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
            }
            finally
            {
                InMemoryReferenceGate.Release();
            }
        }
        return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void ApplyInMemoryCanonicalReferences()
    {
        ChangeTracker.DetectChanges();

        foreach (var entry in ChangeTracker.Entries().Where(e => e.State == EntityState.Modified))
        {
            if (entry.Entity is MainPaymentLog or MerchantAccountCollectionDraft or InstallmentSubLog or CashRecord or FinancialAdjustment)
            {
                var property = entry.Property("Reference");
                var original = property.OriginalValue as string;
                var current = property.CurrentValue as string;
                if (!string.IsNullOrWhiteSpace(original) && !string.Equals(original, current, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException("Payment reference is immutable.");
                }
            }
        }

        var nextByKind = new Dictionary<string, long>(StringComparer.Ordinal);
        long NextSequence(string kind)
        {
            if (nextByKind.TryGetValue(kind, out var cached))
            {
                nextByKind[kind] = cached + 1;
                return cached;
            }

            IEnumerable<string?> existing = kind switch
            {
                "PAY" => MainPaymentLogs.AsNoTracking().Select(v => v.Reference).ToList()
                    .Concat(ChangeTracker.Entries<MainPaymentLog>().Select(e => e.Entity.Reference)),
                "COL" => MerchantAccountCollectionDrafts.AsNoTracking().Select(v => v.Reference).ToList()
                    .Concat(ChangeTracker.Entries<MerchantAccountCollectionDraft>().Select(e => e.Entity.Reference)),
                "SUB" => InstallmentSubLogs.AsNoTracking().Select(v => v.Reference).ToList()
                    .Concat(ChangeTracker.Entries<InstallmentSubLog>().Select(e => e.Entity.Reference)),
                "CASH" => CashRecords.AsNoTracking().Where(v => v.PaymentType != "CashRefund").Select(v => v.Reference).ToList()
                    .Concat(ChangeTracker.Entries<CashRecord>().Where(e => e.Entity.PaymentType != "CashRefund").Select(e => e.Entity.Reference)),
                "REF" => CashRecords.AsNoTracking().Where(v => v.PaymentType == "CashRefund").Select(v => v.Reference).ToList()
                    .Concat(ChangeTracker.Entries<CashRecord>().Where(e => e.Entity.PaymentType == "CashRefund").Select(e => e.Entity.Reference)),
                "ADJ" => FinancialAdjustments.AsNoTracking().Select(v => v.Reference).ToList()
                    .Concat(ChangeTracker.Entries<FinancialAdjustment>().Select(e => e.Entity.Reference)),
                _ => []
            };

            long max = 0;
            foreach (var code in existing)
            {
                if (string.IsNullOrWhiteSpace(code)) continue;
                var match = CanonicalReferenceSequenceRegex.Match(code);
                if (match.Success && long.TryParse(match.Groups[1].Value, out var value) && value > max)
                {
                    max = value;
                }
            }

            var next = max + 1;
            nextByKind[kind] = next + 1;
            return next;
        }

        foreach (var entry in ChangeTracker.Entries().Where(e => e.State == EntityState.Added))
        {
            switch (entry.Entity)
            {
                case MainPaymentLog pay when string.IsNullOrWhiteSpace(pay.Reference):
                    pay.Reference = $"PAY-{NextSequence("PAY"):D12}";
                    break;
                case MerchantAccountCollectionDraft col when string.IsNullOrWhiteSpace(col.Reference):
                    col.Reference = $"COL-{NextSequence("COL"):D12}";
                    break;
                case InstallmentSubLog sub when string.IsNullOrWhiteSpace(sub.Reference):
                    sub.Reference = $"SUB-{NextSequence("SUB"):D12}";
                    break;
                case CashRecord cash when string.IsNullOrWhiteSpace(cash.Reference):
                    var kind = cash.PaymentType == "CashRefund" ? "REF" : "CASH";
                    cash.Reference = $"{kind}-{NextSequence(kind):D12}";
                    break;
                case FinancialAdjustment adj when string.IsNullOrWhiteSpace(adj.Reference):
                    adj.Reference = $"ADJ-{NextSequence("ADJ"):D12}";
                    break;
            }
        }
    }

    partial void OnModelCreatingPartial(ModelBuilder modelBuilder);
}
