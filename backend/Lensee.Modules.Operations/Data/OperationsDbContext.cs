using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Modules.Operations.Data;

public partial class OperationsDbContext : DbContext
{
    public OperationsDbContext(DbContextOptions<OperationsDbContext> options)
        : base(options)
    {
    }

    public virtual DbSet<InventoryReceiptHeader> InventoryReceiptHeaders { get; set; }

    public virtual DbSet<MerchantExpiryRecall> MerchantExpiryRecalls { get; set; }

    public virtual DbSet<OperationLine> OperationLines { get; set; }

    public virtual DbSet<OperationLineSourceAllocation> OperationLineSourceAllocations { get; set; }
    public virtual DbSet<OperationLinePieceAllocation> OperationLinePieceAllocations { get; set; }

    public virtual DbSet<OperationCorrectionProposal> OperationCorrectionProposals { get; set; }

    public virtual DbSet<OperationLog> OperationLogs { get; set; }

    public virtual DbSet<ReturnApprovalLine> ReturnApprovalLines { get; set; }

    public virtual DbSet<OperationVersion> OperationVersions { get; set; }

    public virtual DbSet<ReplenishmentRun> ReplenishmentRuns { get; set; }

    public virtual DbSet<StocktakeAdjustmentLine> StocktakeAdjustmentLines { get; set; }

    public virtual DbSet<StocktakeSession> StocktakeSessions { get; set; }

    public virtual DbSet<SupplyShipment> SupplyShipments { get; set; }

    public virtual DbSet<SupplyShipmentCost> SupplyShipmentCosts { get; set; }

    public virtual DbSet<SupplyShipmentHistory> SupplyShipmentHistoryLogs { get; set; }

    public virtual DbSet<SupplyShipmentLine> SupplyShipmentLines { get; set; }

    public virtual DbSet<SupplyPayment> SupplyPayments { get; set; }

    public virtual DbSet<SupplyReceivingSession> SupplyReceivingSessions { get; set; }

    public virtual DbSet<SupplyReceivingLine> SupplyReceivingLines { get; set; }

    public virtual DbSet<ShopifyOrderLink> ShopifyOrderLinks { get; set; }

    public virtual DbSet<ShopifyWebhookEvent> ShopifyWebhookEvents { get; set; }

    public virtual DbSet<ShopifyVariantMapping> ShopifyVariantMappings { get; set; }

    public virtual DbSet<ShopifyRefundReview> ShopifyRefundReviews { get; set; }

    public virtual DbSet<ShopifyOrderCancellationTombstone> ShopifyOrderCancellationTombstones { get; set; }

    public virtual DbSet<ShopifyReconciliationCheckpoint> ShopifyReconciliationCheckpoints { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("uuid-ossp");

        modelBuilder.Entity<InventoryReceiptHeader>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("inventory_receipt_headers_pkey");

            entity.ToTable("inventory_receipt_headers", "operations");

            entity.HasIndex(e => e.OperationId, "idx_receipt_headers_operation");

            entity.HasIndex(e => e.OperationId, "inventory_receipt_headers_operation_id_key").IsUnique();

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuid_generate_v4()")
                .HasColumnName("id");
            entity.Property(e => e.InvoiceNumber)
                .HasMaxLength(100)
                .HasColumnName("invoice_number");
            entity.Property(e => e.OperationId).HasColumnName("operation_id");
            entity.Property(e => e.ReceiptDate)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("receipt_date");
            entity.Property(e => e.SupplierName)
                .HasMaxLength(255)
                .HasColumnName("supplier_name");
            entity.Property(e => e.SupplyShipmentId).HasColumnName("supply_shipment_id");
            entity.Property(e => e.SupplyFinanceLogId).HasColumnName("supply_finance_log_id");
            entity.Property(e => e.StocktakeSessionId).HasColumnName("stocktake_session_id");
            entity.Property(e => e.SupplyReceivingSessionId).HasColumnName("supply_receiving_session_id");
            entity.HasIndex(e => e.SupplyShipmentId, "idx_receipt_headers_supply_shipment");
            entity.HasIndex(e => e.StocktakeSessionId, "ux_receipt_headers_stocktake_session").IsUnique().HasFilter("(stocktake_session_id is not null)");
            entity.HasIndex(e => e.SupplyReceivingSessionId, "ux_receipt_headers_supply_receiving_session").IsUnique().HasFilter("(supply_receiving_session_id is not null)");

            entity.HasOne(d => d.Operation).WithOne(p => p.InventoryReceiptHeader)
                .HasForeignKey<InventoryReceiptHeader>(d => d.OperationId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("inventory_receipt_headers_operation_id_fkey");
        });

        modelBuilder.Entity<MerchantExpiryRecall>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("merchant_expiry_recalls_pkey");

            entity.ToTable("merchant_expiry_recalls", "operations", table =>
            {
                table.HasCheckConstraint("chk_merchant_expiry_recall_status", "status in ('Active','Completed','NoStock')");
                table.HasCheckConstraint("chk_merchant_expiry_recall_quantities", "sold_quantity >= 0 and returned_quantity >= 0");
            });

            entity.HasIndex(e => new { e.MerchantId, e.SkuId, e.LotNumber, e.ExpiryDate }, "uq_merchant_expiry_recall_batch").IsUnique();
            entity.HasIndex(e => new { e.Status, e.ExpiryDate }, "idx_merchant_expiry_recall_status_expiry");
            entity.HasIndex(e => e.MerchantId, "idx_merchant_expiry_recall_merchant");
            entity.HasIndex(e => e.Reference, "ux_merchant_expiry_recalls_reference").IsUnique();

            entity.Property(e => e.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(e => e.Reference)
                .HasMaxLength(24)
                .HasColumnName("reference")
                .ValueGeneratedOnAdd();
            entity.Property(e => e.MerchantId).HasColumnName("merchant_id");
            entity.Property(e => e.SkuId).HasColumnName("sku_id");
            entity.Property(e => e.LotNumber).HasMaxLength(100).HasDefaultValue(string.Empty).HasColumnName("lot_number");
            entity.Property(e => e.ExpiryDate).HasColumnName("expiry_date");
            entity.Property(e => e.Status).HasMaxLength(20).HasDefaultValue("Active").HasColumnName("status");
            entity.Property(e => e.SoldQuantity).HasColumnName("sold_quantity");
            entity.Property(e => e.ReturnedQuantity).HasColumnName("returned_quantity");
            entity.Property(e => e.ResolvedSoldQuantity).HasColumnName("resolved_sold_quantity");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp without time zone").HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp without time zone").HasColumnName("updated_at");
            entity.Property(e => e.ResolvedAt).HasColumnType("timestamp without time zone").HasColumnName("resolved_at");
            entity.Property(e => e.ResolvedBy).HasColumnName("resolved_by");
            entity.Property(e => e.ResolutionNote).HasMaxLength(1000).HasColumnName("resolution_note");
            entity.Property(e => e.NoStockApprovalNote).HasMaxLength(1000).HasColumnName("no_stock_approval_note");
            entity.Property(e => e.NoStockApprovalRequestedBy).HasColumnName("no_stock_approval_requested_by");
            entity.Property(e => e.NoStockApprovalRequestedAt).HasColumnType("timestamp without time zone").HasColumnName("no_stock_approval_requested_at");
            entity.Property(e => e.NoStockApprovalApprovedBy).HasColumnName("no_stock_approval_approved_by");
            entity.Property(e => e.NoStockApprovalApprovedAt).HasColumnType("timestamp without time zone").HasColumnName("no_stock_approval_approved_at");
        });

        modelBuilder.Entity<OperationLine>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("operation_lines_pkey");

            entity.ToTable("operation_lines", "operations", table =>
            {
                table.HasCheckConstraint("chk_operation_lines_entry_mode", "entry_mode in ('Packs','Pieces')");
                table.HasCheckConstraint("chk_operation_lines_section", "section in ('Standard','ChangeOut','ChangeIn')");
                table.HasCheckConstraint("chk_operation_lines_quantity", "quantity >= 0");
                table.HasCheckConstraint("chk_operation_lines_bonus_quantity", "bonus_quantity >= 0");
                table.HasCheckConstraint("chk_operation_lines_unit_price", "unit_price >= 0");
                table.HasCheckConstraint("chk_operation_lines_line_total", "line_total >= 0");
                table.HasCheckConstraint("chk_operation_lines_unit_cost", "unit_cost is null or unit_cost >= 0");
                table.HasCheckConstraint("chk_operation_lines_pieces_per_pack_snapshot", "pieces_per_pack_snapshot is null or pieces_per_pack_snapshot > 0");
                table.HasCheckConstraint("chk_operation_lines_return_disposition", "return_disposition is null or return_disposition in ('Sellable','Quarantine','WriteOff')");
                table.HasCheckConstraint("chk_operation_lines_pricing_mode", "pricing_mode is null or pricing_mode in ('FullPrice','Promotion50','PromotionFree')");
                table.HasCheckConstraint("chk_operation_lines_line_type", "line_type is null or line_type in ('Paid','Bonus','Offer')");
                table.HasCheckConstraint("chk_operation_lines_return_split", "normal_quantity >= 0 and exception_quantity >= 0 and normal_quantity + exception_quantity = quantity");
            });

            entity.HasIndex(e => e.OperationId, "idx_op_lines_operation");

            entity.HasIndex(e => e.SkuId, "idx_op_lines_sku");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuid_generate_v4()")
                .HasColumnName("id");
            entity.Property(e => e.BonusQuantity)
                .HasDefaultValue(0)
                .HasColumnName("bonus_quantity");
            entity.Property(e => e.EntryMode)
                .HasMaxLength(50)
                .HasDefaultValueSql("'Pieces'::character varying")
                .HasColumnName("entry_mode");
            entity.Property(e => e.ExpiryDate).HasColumnName("expiry_date");
            entity.Property(e => e.LineNotes).HasColumnName("line_notes");
            entity.Property(e => e.LineTotal)
                .HasPrecision(18, 4)
                .HasColumnName("line_total");
            entity.Property(e => e.PricingMode).HasMaxLength(20).HasColumnName("pricing_mode");
            entity.Property(e => e.LineType).HasMaxLength(20).HasColumnName("line_type");
            entity.Property(e => e.NormalQuantity).HasDefaultValue(0).HasColumnName("normal_quantity");
            entity.Property(e => e.ExceptionQuantity).HasDefaultValue(0).HasColumnName("exception_quantity");
            entity.Property(e => e.NormalValue).HasPrecision(18, 4).HasDefaultValue(0).HasColumnName("normal_value");
            entity.Property(e => e.ExceptionValue).HasPrecision(18, 4).HasDefaultValue(0).HasColumnName("exception_value");
            entity.Property(e => e.LotNumber)
                .HasMaxLength(100)
                .HasColumnName("lot_number");
            entity.Property(e => e.MerchantNameSnapshot)
                .HasMaxLength(255)
                .HasColumnName("merchant_name_snapshot");
            entity.Property(e => e.OperationId).HasColumnName("operation_id");
            entity.Property(e => e.ProductNameSnapshot)
                .HasMaxLength(255)
                .HasColumnName("product_name_snapshot");
            entity.Property(e => e.ProductIdSnapshot).HasColumnName("product_id_snapshot");
            entity.Property(e => e.ProductTypeSnapshot).HasMaxLength(50).HasColumnName("product_type_snapshot");
            entity.Property(e => e.ColorNameSnapshot).HasMaxLength(100).HasColumnName("color_name_snapshot");
            entity.Property(e => e.PowerSignSnapshot).HasMaxLength(5).HasColumnName("power_sign_snapshot");
            entity.Property(e => e.PowerValueSnapshot).HasPrecision(8, 2).HasColumnName("power_value_snapshot");
            entity.Property(e => e.SizeSnapshot).HasMaxLength(100).HasColumnName("size_snapshot");
            entity.Property(e => e.Quantity).HasColumnName("quantity");
            entity.Property(e => e.PiecesPerPackSnapshot).HasColumnName("pieces_per_pack_snapshot");
            entity.Property(e => e.RepresentativeNameSnapshot)
                .HasMaxLength(255)
                .HasColumnName("representative_name_snapshot");
            entity.Property(e => e.ReturnDisposition).HasMaxLength(20).HasColumnName("return_disposition");
            entity.Property(e => e.Section)
                .HasMaxLength(20)
                .HasDefaultValueSql("'Standard'::character varying")
                .HasColumnName("section");
            entity.Property(e => e.ShopifyLineItemId).HasMaxLength(100).HasColumnName("shopify_line_item_id");
            entity.Property(e => e.ShopifyPropertiesSnapshot).HasColumnType("jsonb").HasColumnName("shopify_properties_snapshot");
            entity.Property(e => e.ShopifyCommercialSnapshot).HasColumnType("jsonb").HasColumnName("shopify_commercial_snapshot");
            entity.Property(e => e.ShopifySkuSnapshot).HasMaxLength(255).HasColumnName("shopify_sku_snapshot");
            entity.Property(e => e.ShopifyTitleSnapshot).HasMaxLength(255).HasColumnName("shopify_title_snapshot");
            entity.Property(e => e.ShopifyVariantId).HasMaxLength(100).HasColumnName("shopify_variant_id");
            entity.Property(e => e.ShopifyVariantTitleSnapshot).HasMaxLength(255).HasColumnName("shopify_variant_title_snapshot");
            entity.Property(e => e.SkuCodeSnapshot)
                .HasMaxLength(100)
                .HasColumnName("sku_code_snapshot");
            entity.Property(e => e.SkuId).HasColumnName("sku_id");
            entity.Property(e => e.UnitCost)
                .HasPrecision(18, 4)
                .HasColumnName("unit_cost");
            entity.Property(e => e.UnitPrice)
                .HasPrecision(18, 4)
                .HasColumnName("unit_price");
            entity.Property(e => e.WriteOffReason)
                .HasMaxLength(50)
                .HasColumnName("write_off_reason");
            entity.Property(e => e.WriteOffReasonText).HasColumnName("write_off_reason_text");

            entity.HasOne(d => d.Operation).WithMany(p => p.OperationLines)
                .HasForeignKey(d => d.OperationId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("operation_lines_operation_id_fkey");
        });

        modelBuilder.Entity<OperationLineSourceAllocation>(entity =>
        {
            entity.ToTable("operation_line_source_allocations", "operations", table =>
            {
                table.HasCheckConstraint("chk_operation_source_allocation_quantity", "quantity > 0");
                table.HasCheckConstraint("chk_operation_source_allocation_entry_mode", "entry_mode in ('Packs','Pieces')");
                table.HasCheckConstraint("chk_operation_source_allocation_piece_lot", "entry_mode = 'Packs' or source_opened_piece_lot_id is not null or source_batch_id is not null");
            });
            entity.HasKey(value => value.Id);
            entity.HasIndex(value => value.TargetOperationLineId).IsUnique();
            entity.HasIndex(value => new { value.SourceOperationLineId, value.EntryMode });
            entity.HasIndex(value => new { value.SourceOperationId, value.SkuId, value.LotNumber, value.ExpiryDate });
            entity.Property(value => value.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(value => value.TargetOperationLineId).HasColumnName("target_operation_line_id");
            entity.Property(value => value.SourceOperationId).HasColumnName("source_operation_id");
            entity.Property(value => value.SourceOperationLineId).HasColumnName("source_operation_line_id");
            entity.Property(value => value.SkuId).HasColumnName("sku_id");
            entity.Property(value => value.SourceBatchId).HasColumnName("source_batch_id");
            entity.Property(value => value.SourceOpenedPieceLotId).HasColumnName("source_opened_piece_lot_id");
            entity.Property(value => value.EntryMode).HasColumnName("entry_mode").HasMaxLength(20);
            entity.Property(value => value.LotNumber).HasColumnName("lot_number").HasMaxLength(100);
            entity.Property(value => value.ExpiryDate).HasColumnName("expiry_date");
            entity.Property(value => value.Quantity).HasColumnName("quantity");
            entity.Property(value => value.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp without time zone");
            entity.HasOne(value => value.TargetOperationLine).WithMany(value => value.SourceAllocations).HasForeignKey(value => value.TargetOperationLineId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OperationLinePieceAllocation>(entity =>
        {
            entity.ToTable("operation_line_piece_allocations", "operations", table =>
            {
                table.HasCheckConstraint("chk_operation_piece_allocation_quantity", "issued_piece_quantity > 0");
                table.HasCheckConstraint("chk_operation_piece_allocation_pack_size", "pieces_per_pack_snapshot > 0");
            });
            entity.HasKey(value => value.Id);
            entity.HasIndex(value => new { value.OperationLineId, value.OpenedPieceLotId, value.PieceIssueTransactionId }).IsUnique();
            entity.HasIndex(value => value.SourceBatchId);
            entity.HasIndex(value => value.PieceIssueTransactionId);
            entity.Property(value => value.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(value => value.OperationLineId).HasColumnName("operation_line_id");
            entity.Property(value => value.OpenedPieceLotId).HasColumnName("opened_piece_lot_id");
            entity.Property(value => value.SourceBatchId).HasColumnName("source_batch_id");
            entity.Property(value => value.IssuedPieceQuantity).HasColumnName("issued_piece_quantity");
            entity.Property(value => value.PiecesPerPackSnapshot).HasColumnName("pieces_per_pack_snapshot");
            entity.Property(value => value.PieceIssueTransactionId).HasColumnName("piece_issue_transaction_id");
            entity.Property(value => value.PackOpenTransactionId).HasColumnName("pack_open_transaction_id");
            entity.Property(value => value.LotNumber).HasColumnName("lot_number").HasMaxLength(100);
            entity.Property(value => value.ExpiryDate).HasColumnName("expiry_date");
            entity.Property(value => value.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp without time zone");
            entity.HasOne(value => value.OperationLine).WithMany(value => value.PieceAllocations).HasForeignKey(value => value.OperationLineId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OperationLog>(entity =>
        {
            entity.Property(e => e.ConcurrencyVersion).HasColumnName("xmin").IsRowVersion();
            entity.HasKey(e => e.Id).HasName("operation_logs_pkey");

            entity.ToTable("operation_logs", "operations", table =>
            {
                table.HasCheckConstraint(
                    "chk_op_type",
                    "operation_type in ('InventoryReceipt','WarehouseTransfer','WholesaleSale','RetailSale','Reserve','WriteOff','StocktakeAdjustment','Change','Return')");
                table.HasCheckConstraint(
                    "chk_op_status",
                    "status in ('Draft','PendingApproval','Approved','Confirmed','Completed','Reserved','Shipped','Received','Cancelled','Rejected','Dispatched','Delivered','FailedDelivery')");
                table.HasCheckConstraint(
                    "chk_op_payment_method",
                    "payment_method is null or payment_method in ('CashHandToHand','CashTransaction','BankTransfer','Wallet')");
                table.HasCheckConstraint(
                    "chk_operation_record_kind",
                    "record_kind in ('Standard','Reversal','Replacement')");
            });

            entity.HasIndex(e => e.ClientId, "idx_op_logs_client").HasFilter("(client_id IS NOT NULL)");

            entity.HasIndex(e => e.CreatedAt, "idx_op_logs_created_at").IsDescending();

            entity.HasIndex(e => e.CreatedBy, "idx_op_logs_created_by");

            entity.HasIndex(e => e.SourceLocationId, "idx_op_logs_source_location");

            entity.HasIndex(e => new { e.OperationType, e.Status }, "idx_op_logs_type_status");

            entity.HasIndex(e => e.OperationNumber, "operation_logs_operation_number_key").IsUnique();
            entity.HasIndex(e => e.ExternalReference, "ix_operation_logs_external_reference");
            entity.HasIndex(e => e.ReturnReferenceOperationId, "idx_op_logs_return_reference");

            entity.HasIndex(e => e.SalesChannel, "idx_op_logs_sales_channel");
            entity.HasIndex(e => e.ClientRequestId, "uq_operation_client_request")
                .IsUnique().HasFilter("(client_request_id is not null)");

            entity.HasIndex(e => e.MerchantExpiryRecallId, "idx_op_logs_merchant_expiry_recall");

            entity.HasIndex(e => e.ReversesOperationId, "uq_operation_active_reversal")
                .IsUnique()
                .HasFilter("(record_kind = 'Reversal' AND is_deleted = false)");

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuid_generate_v4()")
                .HasColumnName("id");
            entity.Property(e => e.ClientId).HasColumnName("client_id");
            entity.Property(e => e.ClientName)
                .HasMaxLength(255)
                .HasColumnName("client_name");
            entity.Property(e => e.BuyerEmail).HasMaxLength(255).HasColumnName("buyer_email");
            entity.Property(e => e.BuyerPhone).HasMaxLength(50).HasColumnName("buyer_phone");
            entity.Property(e => e.DeliveryFee).HasPrecision(18, 4).HasDefaultValue(0).HasColumnName("delivery_fee");
            entity.Property(e => e.CodCharge).HasPrecision(18, 4).HasDefaultValue(0).HasColumnName("cod_charge");
            entity.Property(e => e.CodChargeDisposition).HasMaxLength(30).HasColumnName("cod_charge_disposition");
            entity.Property(e => e.CodChargeOverrideReason).HasMaxLength(500).HasColumnName("cod_charge_override_reason");
            entity.Property(e => e.BuyerContactVerified).HasDefaultValue(false).HasColumnName("buyer_contact_verified");
            entity.Property(e => e.ExternalPaymentProvider).HasMaxLength(100).HasColumnName("external_payment_provider");
            entity.Property(e => e.ExternalPaymentReference).HasMaxLength(255).HasColumnName("external_payment_reference");
            entity.Property(e => e.ExternalPaymentVerified).HasDefaultValue(false).HasColumnName("external_payment_verified");
            entity.Property(e => e.PaymentStatus).HasMaxLength(50).HasColumnName("payment_status");
            entity.Property(e => e.ClientRequestId).HasMaxLength(100).HasColumnName("client_request_id");
            entity.Property(e => e.ReturnExceptionReason).HasMaxLength(500).HasColumnName("return_exception_reason");
            entity.Property(e => e.ReturnVerbalAuthorizer).HasMaxLength(255).HasColumnName("return_verbal_authorizer");
            entity.Property(e => e.ReturnNormalValue).HasPrecision(18, 4).HasDefaultValue(0).HasColumnName("return_normal_value");
            entity.Property(e => e.ReturnExceptionValue).HasPrecision(18, 4).HasDefaultValue(0).HasColumnName("return_exception_value");
            entity.Property(e => e.ReturnReferenceOperationId).HasColumnName("return_reference_operation_id");
            entity.Property(e => e.ReturnSubmissionReason).HasMaxLength(1000).HasColumnName("return_submission_reason");
            entity.Property(e => e.ReturnSubmittedBy).HasColumnName("return_submitted_by");
            entity.Property(e => e.ReturnSubmittedAt).HasColumnType("timestamp without time zone").HasColumnName("return_submitted_at");
            entity.Property(e => e.ReturnApprovalReason).HasMaxLength(1000).HasColumnName("return_approval_reason");
            entity.Property(e => e.ReturnRejectionReason).HasMaxLength(1000).HasColumnName("return_rejection_reason");
            entity.Property(e => e.ReturnApprovedBy).HasColumnName("return_approved_by");
            entity.Property(e => e.ReturnApprovedAt).HasColumnType("timestamp without time zone").HasColumnName("return_approved_at");
            entity.Property(e => e.ReturnRejectedBy).HasColumnName("return_rejected_by");
            entity.Property(e => e.ReturnRejectedAt).HasColumnType("timestamp without time zone").HasColumnName("return_rejected_at");
            entity.Property(e => e.ConfirmedAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("confirmed_at");
            entity.Property(e => e.ConfirmedBy).HasColumnName("confirmed_by");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.CreatedActorName).HasMaxLength(100).HasColumnName("created_actor_name");
            entity.Property(e => e.CurrentVersionId).HasColumnName("current_version_id");
            entity.Property(e => e.DeletedAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("deleted_at");
            entity.Property(e => e.DestinationLocationId).HasColumnName("destination_location_id");
            entity.Property(e => e.IsDeleted)
                .HasDefaultValue(false)
                .HasColumnName("is_deleted");
            entity.Property(e => e.Notes).HasColumnName("notes");
            entity.Property(e => e.OperationNumber)
                .HasMaxLength(50)
                .HasDefaultValueSql("('OP-'::text || to_char(nextval('operations.operation_number_seq'::regclass), 'FM000000'::text))")
                .HasColumnName("operation_number");
            entity.Property(e => e.ExternalReference)
                .HasMaxLength(200)
                .HasColumnName("external_reference");
            entity.Property(e => e.OperationType)
                .HasMaxLength(50)
                .HasColumnName("operation_type");
            entity.Property(e => e.PaymentMethod)
                .HasMaxLength(50)
                .HasColumnName("payment_method");
            entity.Property(e => e.FinanceAccountId).HasColumnName("finance_account_id");
            entity.Property(e => e.MerchantExpiryRecallId).HasColumnName("merchant_expiry_recall_id");
            entity.Property(e => e.AutomationType).HasMaxLength(50).HasColumnName("automation_type");
            entity.Property(e => e.SalesChannel).HasMaxLength(50).HasDefaultValue("Manual").HasColumnName("sales_channel");
            entity.Property(e => e.ShippingAddress).HasColumnName("shipping_address");
            entity.Property(e => e.RepresentativeId).HasColumnName("representative_id");
            entity.Property(e => e.SourceLocationId).HasColumnName("source_location_id");
            entity.Property(e => e.Status)
                .HasMaxLength(50)
                .HasDefaultValueSql("'Draft'::character varying")
                .HasColumnName("status");
            entity.Property(e => e.RecordKind)
                .HasMaxLength(30)
                .HasDefaultValue("Standard")
                .HasColumnName("record_kind");
            entity.Property(e => e.ReversesOperationId).HasColumnName("reverses_operation_id");
            entity.Property(e => e.ReplacedOperationId).HasColumnName("replaced_operation_id");
            entity.Property(e => e.CorrectionProposalId).HasColumnName("correction_proposal_id");
            entity.Property(e => e.CorrectionReason).HasColumnName("correction_reason");
            entity.Property(e => e.CorrectedBy).HasColumnName("corrected_by");
            entity.Property(e => e.CorrectedAt).HasColumnType("timestamp without time zone").HasColumnName("corrected_at");

            entity.HasOne(d => d.CurrentVersion).WithMany(p => p.OperationLogs)
                .HasForeignKey(d => d.CurrentVersionId)
                .HasConstraintName("fk_current_version");

            entity.HasOne(d => d.MerchantExpiryRecall).WithMany()
                .HasForeignKey(d => d.MerchantExpiryRecallId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("operation_logs_merchant_expiry_recall_id_fkey");

            entity.HasOne<OperationLog>()
                .WithMany()
                .HasForeignKey(d => d.ReturnReferenceOperationId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("operation_logs_return_reference_operation_id_fkey");
        });

        modelBuilder.Entity<ReturnApprovalLine>(entity =>
        {
            entity.HasKey(value => value.Id).HasName("return_approval_lines_pkey");
            entity.ToTable("return_approval_lines", "operations");
            entity.HasIndex(value => value.OperationId, "idx_return_approval_lines_operation");
            entity.Property(value => value.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(value => value.OperationId).HasColumnName("operation_id");
            entity.Property(value => value.OperationLineId).HasColumnName("operation_line_id");
            entity.Property(value => value.SkuId).HasColumnName("sku_id");
            entity.Property(value => value.RequestedQuantity).HasColumnName("requested_quantity");
            entity.Property(value => value.EligibleQuantity).HasColumnName("eligible_quantity");
            entity.Property(value => value.BatchName).HasMaxLength(200).HasColumnName("batch_name");
            entity.Property(value => value.ExpiryDate).HasColumnName("expiry_date");
            entity.Property(value => value.MismatchType).HasMaxLength(80).HasColumnName("mismatch_type");
            entity.Property(value => value.Detail).HasMaxLength(1000).HasColumnName("detail");
            entity.Property(value => value.CreatedAt).HasColumnType("timestamp without time zone").HasColumnName("created_at");
            entity.HasOne(value => value.Operation).WithMany(value => value.ReturnApprovalLines).HasForeignKey(value => value.OperationId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(value => value.OperationLine).WithMany().HasForeignKey(value => value.OperationLineId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OperationCorrectionProposal>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("operation_correction_proposals_pkey");
            entity.ToTable("operation_correction_proposals", "operations", table =>
            {
                table.HasCheckConstraint("chk_operation_correction_status", "status in ('Draft','PendingReview','Posted','Rejected')");
                table.HasCheckConstraint("chk_operation_correction_settlement", "settlement_method is null or settlement_method in ('CashRefund','MerchantCredit')");
                table.HasCheckConstraint("chk_operation_correction_amount", "settlement_amount is null or settlement_amount > 0");
            });
            entity.HasIndex(e => e.OperationId, "idx_operation_corrections_operation");
            entity.HasIndex(e => e.ProposalNumber, "ux_operation_correction_proposals_number").IsUnique();
            entity.HasIndex(e => e.OperationId, "uq_operation_active_correction")
                .IsUnique()
                .HasFilter("(status in ('Draft','PendingReview'))");
            entity.Property(e => e.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(e => e.ProposalNumber).HasMaxLength(50).HasColumnName("proposal_number");
            entity.Property(e => e.OperationId).HasColumnName("operation_id");
            entity.Property(e => e.Status).HasMaxLength(30).HasColumnName("status");
            entity.Property(e => e.Reason).HasColumnName("reason");
            entity.Property(e => e.SettlementMethod).HasMaxLength(30).HasColumnName("settlement_method");
            entity.Property(e => e.SettlementAmount).HasPrecision(18, 4).HasColumnName("settlement_amount");
            entity.Property(e => e.CreateReplacementDraft).HasDefaultValue(false).HasColumnName("create_replacement_draft");
            entity.Property(e => e.RequesterId).HasColumnName("requester_id");
            entity.Property(e => e.RequestedAt).HasColumnType("timestamp without time zone").HasColumnName("requested_at");
            entity.Property(e => e.ReviewerId).HasColumnName("reviewer_id");
            entity.Property(e => e.ReviewedAt).HasColumnType("timestamp without time zone").HasColumnName("reviewed_at");
            entity.Property(e => e.RejectionReason).HasColumnName("rejection_reason");
            entity.Property(e => e.ReversalOperationId).HasColumnName("reversal_operation_id");
            entity.Property(e => e.ReplacementOperationId).HasColumnName("replacement_operation_id");
            entity.HasOne(e => e.Operation).WithMany()
                .HasForeignKey(e => e.OperationId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("operation_correction_proposals_operation_id_fkey");
        });

        modelBuilder.Entity<ShopifyOrderLink>(entity =>
        {
            entity.HasKey(e => e.OperationId).HasName("shopify_order_links_pkey");
            entity.ToTable("shopify_order_links", "operations");
            entity.HasIndex(e => e.ShopifyOrderId, "uq_shopify_order_links_order").IsUnique();
            entity.Property(e => e.OperationId).HasColumnName("operation_id");
            entity.Property(e => e.ShopifyOrderId).HasMaxLength(100).HasColumnName("shopify_order_id");
            entity.Property(e => e.ShopifyOrderNumber).HasMaxLength(100).HasColumnName("shopify_order_number");
            entity.Property(e => e.ShopDomain).HasMaxLength(255).HasColumnName("shop_domain");
            entity.Property(e => e.FinancialStatus).HasMaxLength(50).HasColumnName("financial_status");
            entity.Property(e => e.FinancialStatusTrusted).HasDefaultValue(false).HasColumnName("financial_status_trusted");
            entity.Property(e => e.FinanceReconciliationStatus).HasMaxLength(50).HasDefaultValue("PendingEvidence").HasColumnName("finance_reconciliation_status");
            entity.Property(e => e.ReportedCurrency).HasMaxLength(10).HasColumnName("reported_currency");
            entity.Property(e => e.PresentmentCurrency).HasMaxLength(10).HasColumnName("presentment_currency");
            entity.Property(e => e.ReportedSubtotal).HasPrecision(18, 2).HasColumnName("reported_subtotal");
            entity.Property(e => e.ReportedDiscounts).HasPrecision(18, 2).HasColumnName("reported_discounts");
            entity.Property(e => e.ReportedShipping).HasPrecision(18, 2).HasColumnName("reported_shipping");
            entity.Property(e => e.ReportedTax).HasPrecision(18, 2).HasColumnName("reported_tax");
            entity.Property(e => e.ReportedTotal).HasPrecision(18, 2).HasColumnName("reported_total");
            entity.Property(e => e.SourceUpdatedAt).HasColumnType("timestamp without time zone").HasColumnName("source_updated_at");
            entity.Property(e => e.IsCancellationTombstone).HasDefaultValue(false).HasColumnName("is_cancellation_tombstone");
            entity.Property(e => e.CancelledAt).HasColumnType("timestamp without time zone").HasColumnName("cancelled_at");
            entity.Property(e => e.CommercialSnapshot).HasColumnType("jsonb").HasColumnName("commercial_snapshot");
            entity.Property(e => e.CommercialSnapshotHash).HasMaxLength(128).HasColumnName("commercial_snapshot_hash");
            entity.Property(e => e.RequiresReview).HasDefaultValue(false).HasColumnName("requires_review");
            entity.Property(e => e.PaymentReference).HasMaxLength(255).HasColumnName("payment_reference");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp without time zone").HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp without time zone").HasColumnName("updated_at");
            entity.HasOne(e => e.Operation).WithOne(e => e.ShopifyOrderLink)
                .HasForeignKey<ShopifyOrderLink>(e => e.OperationId).OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("shopify_order_links_operation_id_fkey");
        });

        modelBuilder.Entity<ShopifyWebhookEvent>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("shopify_webhook_events_pkey");
            entity.ToTable("shopify_webhook_events", "operations");
            entity.HasIndex(e => e.WebhookId, "uq_shopify_webhook_events_webhook").IsUnique();
            entity.HasIndex(e => e.ShopifyOrderId, "idx_shopify_webhook_events_order");
            entity.HasIndex(e => new { e.Status, e.NextAttemptAt }, "idx_shopify_webhook_events_ready");
            entity.Property(e => e.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(e => e.WebhookId).HasMaxLength(100).HasColumnName("webhook_id");
            entity.Property(e => e.Topic).HasMaxLength(100).HasColumnName("topic");
            entity.Property(e => e.ShopDomain).HasMaxLength(255).HasColumnName("shop_domain");
            entity.Property(e => e.VerificationMode).HasMaxLength(30).HasDefaultValue("Hmac").HasColumnName("verification_mode");
            entity.Property(e => e.EventId).HasMaxLength(100).HasColumnName("event_id");
            entity.Property(e => e.ApiVersion).HasMaxLength(30).HasColumnName("api_version");
            entity.Property(e => e.PayloadHash).HasMaxLength(128).HasColumnName("payload_hash");
            entity.Property(e => e.ProtectedPayload).HasColumnName("protected_payload");
            entity.Property(e => e.Status).HasMaxLength(50).HasColumnName("status");
            entity.Property(e => e.Detail).HasColumnName("detail");
            entity.Property(e => e.ShopifyOrderId).HasMaxLength(100).HasColumnName("shopify_order_id");
            entity.Property(e => e.ShopifyRefundId).HasMaxLength(100).HasColumnName("shopify_refund_id");
            entity.Property(e => e.OperationId).HasColumnName("operation_id");
            entity.Property(e => e.ReceivedAt).HasColumnType("timestamp without time zone").HasColumnName("received_at");
            entity.Property(e => e.VerifiedAt).HasColumnType("timestamp without time zone").HasColumnName("verified_at");
            entity.Property(e => e.TriggeredAt).HasColumnType("timestamp without time zone").HasColumnName("triggered_at");
            entity.Property(e => e.ProcessedAt).HasColumnType("timestamp without time zone").HasColumnName("processed_at");
            entity.Property(e => e.NextAttemptAt).HasColumnType("timestamp without time zone").HasColumnName("next_attempt_at");
            entity.Property(e => e.LeaseUntil).HasColumnType("timestamp without time zone").HasColumnName("lease_until");
            entity.Property(e => e.LeaseToken).HasColumnName("lease_token");
            entity.Property(e => e.AttemptCount).HasDefaultValue(0).HasColumnName("attempt_count");
            entity.Property(e => e.ResolvedAt).HasColumnType("timestamp without time zone").HasColumnName("resolved_at");
            entity.Property(e => e.ResolvedBy).HasColumnName("resolved_by");
            entity.Property(e => e.ResolutionNote).HasMaxLength(1000).HasColumnName("resolution_note");
        });

        modelBuilder.Entity<ShopifyVariantMapping>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("shopify_variant_links_pkey");
            entity.ToTable("shopify_variant_links", "operations");
            entity.HasIndex(e => new { e.ShopDomain, e.ShopifyVariantId }, "uq_shopify_variant_links_store_variant").IsUnique();
            entity.HasIndex(e => e.SkuId, "idx_shopify_variant_links_sku");
            entity.Property(e => e.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(e => e.ShopDomain).HasMaxLength(255).HasColumnName("shop_domain");
            entity.Property(e => e.ShopifyVariantId).HasMaxLength(100).HasColumnName("shopify_variant_id");
            entity.Property(e => e.ShopifySku).HasMaxLength(255).HasColumnName("shopify_sku");
            entity.Property(e => e.SkuId).HasColumnName("sku_id");
            entity.Property(e => e.EntryMode).HasMaxLength(20).HasDefaultValue("Pieces").HasColumnName("entry_mode");
            entity.Property(e => e.Status).HasMaxLength(40).HasDefaultValue("Unresolved").HasColumnName("status");
            entity.Property(e => e.Detail).HasMaxLength(1000).HasColumnName("detail");
            entity.Property(e => e.CreatedAt).HasColumnType("timestamp without time zone").HasColumnName("created_at");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp without time zone").HasColumnName("updated_at");
            entity.Property(e => e.Revision).IsConcurrencyToken().HasDefaultValue(1L).HasColumnName("revision");
        });

        modelBuilder.Entity<ShopifyRefundReview>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("shopify_refund_reviews_pkey");
            entity.ToTable("shopify_refund_reviews", "operations");
            entity.HasIndex(e => new { e.ShopDomain, e.ShopifyRefundId }, "uq_shopify_refund_reviews_identity").IsUnique();
            entity.Property(e => e.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(e => e.ShopDomain).HasMaxLength(255).HasColumnName("shop_domain");
            entity.Property(e => e.ShopifyRefundId).HasMaxLength(100).HasColumnName("shopify_refund_id");
            entity.Property(e => e.ShopifyOrderId).HasMaxLength(100).HasColumnName("shopify_order_id");
            entity.Property(e => e.OperationId).HasColumnName("operation_id");
            entity.Property(e => e.Amount).HasPrecision(18, 4).HasColumnName("amount");
            entity.Property(e => e.Currency).HasMaxLength(10).HasColumnName("currency");
            entity.Property(e => e.Status).HasMaxLength(50).HasColumnName("status");
            entity.Property(e => e.ReceivedAt).HasColumnType("timestamp without time zone").HasColumnName("received_at");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp without time zone").HasColumnName("updated_at");
        });

        modelBuilder.Entity<ShopifyReconciliationCheckpoint>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("shopify_reconciliation_checkpoints_pkey");
            entity.ToTable("shopify_reconciliation_checkpoints", "operations");
            entity.HasIndex(e => e.ShopDomain, "uq_shopify_reconciliation_checkpoints_shop").IsUnique();
            entity.Property(e => e.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(e => e.ShopDomain).HasMaxLength(255).HasColumnName("shop_domain");
            entity.Property(e => e.ActivatedAtUtc).HasColumnType("timestamp without time zone").HasColumnName("activated_at_utc");
            entity.Property(e => e.UpdatedThroughUtc).HasColumnType("timestamp without time zone").HasColumnName("updated_through_utc");
            entity.Property(e => e.WindowStartedUtc).HasColumnType("timestamp without time zone").HasColumnName("window_started_utc");
            entity.Property(e => e.WindowEndedUtc).HasColumnType("timestamp without time zone").HasColumnName("window_ended_utc");
            entity.Property(e => e.Cursor).HasColumnName("cursor");
            entity.Property(e => e.NextRunAt).HasColumnType("timestamp without time zone").HasColumnName("next_run_at");
            entity.Property(e => e.RequestedAt).HasColumnType("timestamp without time zone").HasColumnName("requested_at");
            entity.Property(e => e.LeaseUntil).HasColumnType("timestamp without time zone").HasColumnName("lease_until");
            entity.Property(e => e.LastSuccessAt).HasColumnType("timestamp without time zone").HasColumnName("last_success_at");
            entity.Property(e => e.LastError).HasColumnName("last_error");
            entity.Property(e => e.Revision).IsConcurrencyToken().HasDefaultValue(1L).HasColumnName("revision");
        });

        modelBuilder.Entity<ShopifyOrderCancellationTombstone>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("shopify_order_cancellation_tombstones_pkey");
            entity.ToTable("shopify_order_cancellation_tombstones", "operations");
            entity.HasIndex(e => new { e.ShopDomain, e.ShopifyOrderId }, "uq_shopify_order_cancellation_tombstones_order").IsUnique();
            entity.Property(e => e.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(e => e.ShopDomain).HasMaxLength(255).HasColumnName("shop_domain");
            entity.Property(e => e.ShopifyOrderId).HasMaxLength(100).HasColumnName("shopify_order_id");
            entity.Property(e => e.CancelledAt).HasColumnType("timestamp without time zone").HasColumnName("cancelled_at");
        });

        modelBuilder.Entity<OperationVersion>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("operation_versions_pkey");

            entity.ToTable("operation_versions", "operations");

            entity.HasIndex(e => e.OperationId, "idx_op_versions_operation");

            entity.HasIndex(e => new { e.OperationId, e.VersionNumber }, "uq_op_version").IsUnique();

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuid_generate_v4()")
                .HasColumnName("id");
            entity.Property(e => e.EditedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("edited_at");
            entity.Property(e => e.EditedBy).HasColumnName("edited_by");
            entity.Property(e => e.EditedActorName).HasMaxLength(100).HasColumnName("edited_actor_name");
            entity.Property(e => e.OperationId).HasColumnName("operation_id");
            entity.Property(e => e.Reason)
                .HasDefaultValueSql("'Initial'::text")
                .HasColumnName("reason");
            entity.Property(e => e.SnapshotData)
                .HasColumnType("jsonb")
                .HasColumnName("snapshot_data");
            entity.Property(e => e.VersionNumber).HasColumnName("version_number");

            entity.HasOne(d => d.Operation).WithMany(p => p.OperationVersions)
                .HasForeignKey(d => d.OperationId)
                .OnDelete(DeleteBehavior.ClientSetNull)
                .HasConstraintName("operation_versions_operation_id_fkey");
        });

        modelBuilder.Entity<StocktakeAdjustmentLine>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("stocktake_adjustment_lines_pkey");

            entity.ToTable("stocktake_adjustment_lines", "operations");

            entity.HasIndex(e => e.SessionId, "idx_stocktake_adj_session");

            entity.HasIndex(e => new { e.SessionId, e.SkuId, e.LotNumber, e.ExpiryDate }, "uq_stocktake_line_batch")
                .IsUnique();

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuid_generate_v4()")
                .HasColumnName("id");
            entity.Property(e => e.Delta).HasColumnName("delta");
            entity.Property(e => e.ExpiryDate).HasColumnName("expiry_date");
            entity.Property(e => e.LineNote).HasColumnName("line_note");
            entity.Property(e => e.LotNumber)
                .HasMaxLength(100)
                .HasColumnName("lot_number");
            entity.Property(e => e.PhysicalCount).HasColumnName("physical_count");
            entity.Property(e => e.SystemPackCount).HasColumnName("system_pack_count");
            entity.Property(e => e.SystemPieceCount).HasColumnName("system_piece_count");
            entity.Property(e => e.PhysicalPackCount).HasColumnName("physical_pack_count");
            entity.Property(e => e.PhysicalPieceCount).HasColumnName("physical_piece_count");
            entity.Property(e => e.DeltaPackCount).HasColumnName("delta_pack_count");
            entity.Property(e => e.DeltaPieceCount).HasColumnName("delta_piece_count");
            entity.Property(e => e.PiecesPerPackSnapshot).HasColumnName("pieces_per_pack_snapshot");
            entity.Property(e => e.DeltaPhysicalPieces).HasColumnName("delta_physical_pieces");
            entity.Property(e => e.SessionId).HasColumnName("session_id");
            entity.Property(e => e.SkuId).HasColumnName("sku_id");
            entity.Property(e => e.SystemQtyBefore).HasColumnName("system_qty_before");
            entity.Property(e => e.BaselineStockRowVersion).HasColumnName("baseline_stock_row_version");

            entity.HasOne(d => d.Session).WithMany(p => p.StocktakeAdjustmentLines)
                .HasForeignKey(d => d.SessionId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("stocktake_adjustment_lines_session_id_fkey");
        });

        modelBuilder.Entity<StocktakeSession>(entity =>
        {
            entity.Property(e => e.ConcurrencyVersion).HasColumnName("xmin").IsRowVersion();
            entity.HasKey(e => e.Id).HasName("stocktake_sessions_pkey");

            entity.ToTable("stocktake_sessions", "operations", table =>
            {
                table.HasCheckConstraint("chk_stocktake_status", "status in ('Draft','Confirmed')");
                table.HasCheckConstraint("chk_stocktake_purpose", "purpose in ('CycleCount','SupplyReceiving')");
            });

            entity.HasIndex(e => e.LocationId, "idx_stocktake_location");
            entity.HasIndex(e => e.SessionNumber, "ux_stocktake_sessions_session_number").IsUnique();

            entity.Property(e => e.Id)
                .HasDefaultValueSql("uuid_generate_v4()")
                .HasColumnName("id");
            entity.Property(e => e.SessionNumber)
                .HasMaxLength(50)
                .HasColumnName("session_number");
            entity.Property(e => e.ConfirmedAt)
                .HasColumnType("timestamp without time zone")
                .HasColumnName("confirmed_at");
            entity.Property(e => e.ConfirmedBy).HasColumnName("confirmed_by");
            entity.Property(e => e.CreatedAt)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("created_at");
            entity.Property(e => e.LocationId).HasColumnName("location_id");
            entity.Property(e => e.Notes).HasColumnName("notes");
            entity.Property(e => e.Purpose).HasMaxLength(30).HasDefaultValue("CycleCount").HasColumnName("purpose");
            entity.Property(e => e.SupplyShipmentId).HasColumnName("supply_shipment_id");
            entity.Property(e => e.SupplyFinanceLogId).HasColumnName("supply_finance_log_id");
            entity.Property(e => e.InventoryReceiptOperationId).HasColumnName("inventory_receipt_operation_id");
            entity.HasIndex(e => e.SupplyShipmentId, "idx_stocktake_supply_shipment");
            entity.Property(e => e.PerformedBy).HasColumnName("performed_by");
            entity.Property(e => e.ProductsCounted).HasColumnName("products_counted");
            entity.Property(e => e.SessionDate)
                .HasDefaultValueSql("CURRENT_TIMESTAMP")
                .HasColumnType("timestamp without time zone")
                .HasColumnName("session_date");
            entity.Property(e => e.Status)
                .HasMaxLength(50)
                .HasDefaultValueSql("'Draft'::character varying")
                .HasColumnName("status");
            entity.Property(e => e.TotalDiscrepancyUnits).HasColumnName("total_discrepancy_units");
        });

        modelBuilder.Entity<SupplyShipment>(entity =>
        {
            entity.Property(e => e.ConcurrencyVersion).HasColumnName("xmin").IsRowVersion();
            entity.HasKey(e => e.Id).HasName("supply_shipments_pkey");

            entity.ToTable("supply_shipments", "operations", table =>
            {
                table.HasCheckConstraint("chk_supply_shipments_status", "status in ('Draft','Arrived','PartiallyReceived','Received','Cancelled')");
                table.HasCheckConstraint("chk_supply_shipments_product_subtotal", "product_subtotal >= 0");
                table.HasCheckConstraint("chk_supply_shipments_cost_subtotal", "cost_subtotal >= 0");
                table.HasCheckConstraint("chk_supply_shipments_landed_total", "landed_total >= 0");
            });

            entity.HasIndex(e => e.CreatedAt, "idx_supply_shipments_created_at").IsDescending();
            entity.HasIndex(e => e.DestinationLocationId, "idx_supply_shipments_destination");
            entity.HasIndex(e => e.InventoryReceiptOperationId, "uq_supply_shipments_operation")
                .IsUnique()
                .HasFilter("(inventory_receipt_operation_id IS NOT NULL)");
            entity.HasIndex(e => e.ShipmentNumber, "supply_shipments_shipment_number_key").IsUnique();
            entity.HasIndex(e => e.Status, "idx_supply_shipments_status");

            entity.Property(e => e.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(e => e.CancelledAt).HasColumnType("timestamp without time zone").HasColumnName("cancelled_at");
            entity.Property(e => e.CancelledBy).HasColumnName("cancelled_by");
            entity.Property(e => e.ConfirmedAt).HasColumnType("timestamp without time zone").HasColumnName("confirmed_at");
            entity.Property(e => e.ConfirmedBy).HasColumnName("confirmed_by");
            entity.Property(e => e.CostSubtotal).HasPrecision(18, 4).HasColumnName("cost_subtotal");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP").HasColumnType("timestamp without time zone").HasColumnName("created_at");
            entity.Property(e => e.CreatedBy).HasColumnName("created_by");
            entity.Property(e => e.DestinationLocationId).HasColumnName("destination_location_id");
            entity.Property(e => e.InventoryReceiptOperationId).HasColumnName("inventory_receipt_operation_id");
            entity.Property(e => e.InvoiceNumber).HasMaxLength(100).HasColumnName("invoice_number");
            entity.Property(e => e.LandedTotal).HasPrecision(18, 4).HasColumnName("landed_total");
            entity.Property(e => e.Notes).HasColumnName("notes");
            entity.Property(e => e.ProductSubtotal).HasPrecision(18, 4).HasColumnName("product_subtotal");
            entity.Property(e => e.ShipmentDate).HasColumnType("timestamp without time zone").HasColumnName("shipment_date");
            entity.Property(e => e.ShipmentNumber).HasMaxLength(50).HasColumnName("shipment_number");
            entity.Property(e => e.Status).HasMaxLength(50).HasDefaultValueSql("'Draft'::character varying").HasColumnName("status");
            entity.Property(e => e.SupplierName).HasMaxLength(255).HasColumnName("supplier_name");
            entity.Property(e => e.UpdatedAt).HasColumnType("timestamp without time zone").HasColumnName("updated_at");
            entity.Property(e => e.UpdatedBy).HasColumnName("updated_by");

            entity.HasOne(d => d.InventoryReceiptOperation).WithMany()
                .HasForeignKey(d => d.InventoryReceiptOperationId)
                .HasConstraintName("supply_shipments_inventory_receipt_operation_id_fkey");
        });

        modelBuilder.Entity<SupplyShipmentLine>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("supply_shipment_lines_pkey");

            entity.ToTable("supply_shipment_lines", "operations", table =>
            {
                table.HasCheckConstraint("chk_supply_lines_quantity", "quantity > 0");
                table.HasCheckConstraint("chk_supply_lines_unit_price", "unit_price is null or unit_price >= 0");
                table.HasCheckConstraint("chk_supply_lines_line_subtotal", "line_subtotal >= 0");
                table.HasCheckConstraint("chk_supply_lines_allocated_cost", "allocated_cost >= 0");
                table.HasCheckConstraint("chk_supply_lines_landed_unit_cost", "landed_unit_cost >= 0");
            });

            entity.HasIndex(e => e.ShipmentId, "idx_supply_lines_shipment");
            entity.HasIndex(e => e.SkuId, "idx_supply_lines_sku");

            entity.Property(e => e.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(e => e.AllocatedCost).HasPrecision(18, 4).HasColumnName("allocated_cost");
            entity.Property(e => e.ExpiryDate).HasColumnName("expiry_date");
            entity.Property(e => e.LandedUnitCost).HasPrecision(18, 4).HasColumnName("landed_unit_cost");
            entity.Property(e => e.LineSubtotal).HasPrecision(18, 4).HasColumnName("line_subtotal");
            entity.Property(e => e.LotNumber).HasMaxLength(100).HasColumnName("lot_number");
            entity.Property(e => e.Notes).HasColumnName("notes");
            entity.Property(e => e.ProductNameSnapshot).HasMaxLength(255).HasColumnName("product_name_snapshot");
            entity.Property(e => e.Quantity).HasColumnName("quantity");
            entity.Property(e => e.QuantityUnit).HasMaxLength(10).HasDefaultValue("Pack").HasColumnName("quantity_unit");
            entity.Property(e => e.ShipmentId).HasColumnName("shipment_id");
            entity.Property(e => e.SkuCodeSnapshot).HasMaxLength(100).HasColumnName("sku_code_snapshot");
            entity.Property(e => e.SkuId).HasColumnName("sku_id");
            entity.Property(e => e.UnitPrice).HasPrecision(18, 4).HasColumnName("unit_price");

            entity.HasOne(d => d.Shipment).WithMany(p => p.Lines)
                .HasForeignKey(d => d.ShipmentId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("supply_shipment_lines_shipment_id_fkey");
        });

        modelBuilder.Entity<SupplyReceivingSession>(entity =>
        {
            entity.ToTable("supply_receiving_sessions", "operations", table =>
            {
                table.HasCheckConstraint("chk_supply_receiving_status", "status in ('Draft','Confirmed')");
            });
            entity.HasKey(value => value.Id);
            entity.HasIndex(value => new { value.ShipmentId, value.Status }, "idx_supply_receiving_shipment_status");
            entity.HasIndex(value => value.ShipmentId, "ux_supply_receiving_open_session")
                .IsUnique()
                .HasFilter("(status = 'Draft')");
            entity.HasIndex(value => value.InventoryReceiptOperationId, "ux_supply_receiving_operation").IsUnique().HasFilter("(inventory_receipt_operation_id is not null)");
            entity.Property(value => value.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(value => value.ShipmentId).HasColumnName("shipment_id");
            entity.Property(value => value.Status).HasColumnName("status").HasMaxLength(20).HasDefaultValue("Draft");
            entity.Property(value => value.Notes).HasColumnName("notes").HasMaxLength(4000);
            entity.Property(value => value.CreatedBy).HasColumnName("created_by");
            entity.Property(value => value.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp without time zone");
            entity.Property(value => value.ConfirmedBy).HasColumnName("confirmed_by");
            entity.Property(value => value.ConfirmedAt).HasColumnName("confirmed_at").HasColumnType("timestamp without time zone");
            entity.Property(value => value.InventoryReceiptOperationId).HasColumnName("inventory_receipt_operation_id");
            entity.HasOne(value => value.Shipment).WithMany(value => value.ReceivingSessions).HasForeignKey(value => value.ShipmentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SupplyReceivingLine>(entity =>
        {
            entity.ToTable("supply_receiving_lines", "operations", table => table.HasCheckConstraint("chk_supply_receiving_line_quantity", "received_quantity >= 0"));
            entity.HasKey(value => value.Id);
            entity.HasIndex(value => new { value.ReceivingSessionId, value.ShipmentLineId }).IsUnique();
            entity.Property(value => value.LotNumber).HasMaxLength(100).HasColumnName("lot_number");
            entity.Property(value => value.ExpiryDate).HasColumnName("expiry_date");
            entity.Property(value => value.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(value => value.ReceivingSessionId).HasColumnName("receiving_session_id");
            entity.Property(value => value.ShipmentLineId).HasColumnName("shipment_line_id");
            entity.Property(value => value.ReceivedQuantity).HasColumnName("received_quantity");
            entity.Property(value => value.QuantityUnit).HasMaxLength(10).HasDefaultValue("Pack").HasColumnName("quantity_unit");
            entity.Property(value => value.Notes).HasColumnName("notes").HasMaxLength(4000);
            entity.HasOne(value => value.ReceivingSession).WithMany(value => value.Lines).HasForeignKey(value => value.ReceivingSessionId).OnDelete(DeleteBehavior.Cascade);
            entity.HasOne(value => value.ShipmentLine).WithMany().HasForeignKey(value => value.ShipmentLineId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SupplyShipmentCost>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("supply_shipment_costs_pkey");

            entity.ToTable("supply_shipment_costs", "operations", table =>
            {
                table.HasCheckConstraint("chk_supply_costs_amount", "amount >= 0");
            });

            entity.HasIndex(e => e.ShipmentId, "idx_supply_costs_shipment");

            entity.Property(e => e.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(e => e.Amount).HasPrecision(18, 4).HasColumnName("amount");
            entity.Property(e => e.CostType).HasMaxLength(50).HasColumnName("cost_type");
            entity.Property(e => e.Description).HasMaxLength(255).HasColumnName("description");
            entity.Property(e => e.ShipmentId).HasColumnName("shipment_id");

            entity.HasOne(d => d.Shipment).WithMany(p => p.Costs)
                .HasForeignKey(d => d.ShipmentId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("supply_shipment_costs_shipment_id_fkey");
        });

        modelBuilder.Entity<SupplyPayment>(entity =>
        {
            entity.ToTable("supply_payments", "operations", table =>
            {
                table.HasCheckConstraint("chk_supply_payment_amount", "amount > 0");
                table.HasCheckConstraint("chk_supply_payment_category", "category in ('SupplierPurchase','Freight','Customs','Transport','OtherShipmentCost')");
                table.HasCheckConstraint("chk_supply_payment_method", "movement_method in ('CashHandToHand','CashTransaction','BankTransfer','Wallet')");
                table.HasCheckConstraint("chk_supply_payment_status", "status in ('Draft','PendingReview','Posted','Rejected','Corrected')");
            });
            entity.HasKey(value => value.Id);
            entity.HasIndex(value => value.ShipmentId).HasDatabaseName("idx_supply_payments_shipment");
            entity.HasIndex(value => value.SupplyFinanceLogId).HasDatabaseName("idx_supply_payments_finance_log");
            entity.HasIndex(value => value.PostedFinanceLedgerEntryId).IsUnique().HasFilter("(posted_finance_ledger_entry_id is not null)");
            entity.HasIndex(value => value.ReplacedByPaymentId).IsUnique().HasFilter("(replaced_by_payment_id is not null)");
            entity.Property(value => value.Id).HasColumnName("id").HasDefaultValueSql("uuid_generate_v4()");
            entity.Property(value => value.ShipmentId).HasColumnName("shipment_id");
            entity.Property(value => value.SupplyFinanceLogId).HasColumnName("supply_finance_log_id");
            entity.Property(value => value.Category).HasColumnName("category").HasMaxLength(40);
            entity.Property(value => value.Amount).HasColumnName("amount").HasPrecision(18, 4);
            entity.Property(value => value.MovementMethod).HasColumnName("movement_method").HasMaxLength(50);
            entity.Property(value => value.FinanceAccountId).HasColumnName("finance_account_id");
            entity.Property(value => value.ExternalReference).HasColumnName("external_reference").HasMaxLength(200);
            entity.Property(value => value.Status).HasColumnName("status").HasMaxLength(30);
            entity.Property(value => value.Notes).HasColumnName("notes");
            entity.Property(value => value.CreatedBy).HasColumnName("created_by");
            entity.Property(value => value.CreatedAt).HasColumnName("created_at").HasColumnType("timestamp without time zone");
            entity.Property(value => value.SubmittedBy).HasColumnName("submitted_by");
            entity.Property(value => value.SubmittedAt).HasColumnName("submitted_at").HasColumnType("timestamp without time zone");
            entity.Property(value => value.ReviewedBy).HasColumnName("reviewed_by");
            entity.Property(value => value.ReviewedAt).HasColumnName("reviewed_at").HasColumnType("timestamp without time zone");
            entity.Property(value => value.RejectionReason).HasColumnName("rejection_reason");
            entity.Property(value => value.PostedFinanceLedgerEntryId).HasColumnName("posted_finance_ledger_entry_id");
            entity.Property(value => value.ReversesPaymentId).HasColumnName("reverses_payment_id");
            entity.Property(value => value.ReplacedByPaymentId).HasColumnName("replaced_by_payment_id");
            entity.Property(value => value.CorrelationId).HasColumnName("correlation_id").HasMaxLength(100);
            entity.HasOne(value => value.Shipment).WithMany(value => value.Payments).HasForeignKey(value => value.ShipmentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SupplyShipmentHistory>(entity =>
        {
            entity.HasKey(e => e.Id).HasName("supply_shipment_history_pkey");

            entity.ToTable("supply_shipment_history", "operations");

            entity.HasIndex(e => new { e.ShipmentId, e.CreatedAt }, "idx_supply_history_shipment_created").IsDescending(false, true);

            entity.Property(e => e.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(e => e.Action).HasMaxLength(50).HasColumnName("action");
            entity.Property(e => e.ActorUserId).HasColumnName("actor_user_id");
            entity.Property(e => e.CreatedAt).HasDefaultValueSql("CURRENT_TIMESTAMP").HasColumnType("timestamp without time zone").HasColumnName("created_at");
            entity.Property(e => e.ShipmentId).HasColumnName("shipment_id");
            entity.Property(e => e.SnapshotData).HasColumnType("jsonb").HasColumnName("snapshot_data");
            entity.Property(e => e.Summary).HasColumnName("summary");

            entity.HasOne(d => d.Shipment).WithMany(p => p.HistoryLogs)
                .HasForeignKey(d => d.ShipmentId)
                .OnDelete(DeleteBehavior.Cascade)
                .HasConstraintName("supply_shipment_history_shipment_id_fkey");
        });

        modelBuilder.Entity<ReplenishmentRun>(entity =>
        {
            entity.HasKey(value => value.Id).HasName("replenishment_runs_pkey");
            entity.ToTable("replenishment_runs", "operations");
            entity.HasIndex(value => value.RunKey, "uq_replenishment_runs_run_key").IsUnique();
            entity.Property(value => value.Id).HasDefaultValueSql("uuid_generate_v4()").HasColumnName("id");
            entity.Property(value => value.RunKey).HasMaxLength(40).HasColumnName("run_key");
            entity.Property(value => value.CairoDate).HasColumnName("cairo_date");
            entity.Property(value => value.Trigger).HasMaxLength(20).HasColumnName("trigger");
            entity.Property(value => value.Status).HasMaxLength(20).HasColumnName("status");
            entity.Property(value => value.StartedAt).HasColumnType("timestamp without time zone").HasColumnName("started_at");
            entity.Property(value => value.CompletedAt).HasColumnType("timestamp without time zone").HasColumnName("completed_at");
            entity.Property(value => value.CreatedOperations).HasColumnName("created_operations");
            entity.Property(value => value.UncoveredQuantity).HasColumnName("uncovered_quantity");
        });
        modelBuilder.HasSequence("operation_number_seq", "operations").StartsAt(1000L);

        OnModelCreatingPartial(modelBuilder);
    }

    partial void OnModelCreatingPartial(ModelBuilder modelBuilder);

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        AssignCanonicalReferences();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        AssignCanonicalReferences();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void AssignCanonicalReferences()
    {
        var now = DateTime.UtcNow;
        var suffixCounter = 1;

        foreach (var entry in ChangeTracker.Entries<StocktakeSession>()
                     .Where(e => e.State == EntityState.Added && string.IsNullOrWhiteSpace(e.Entity.SessionNumber)))
        {
            var prefix = string.Equals(entry.Entity.Purpose, "SupplyReceiving", StringComparison.OrdinalIgnoreCase)
                ? "RCV"
                : "STK";
            var ts = (entry.Entity.CreatedAt == default ? now : entry.Entity.CreatedAt).ToString("yyyyMMddHHmmss");
            entry.Entity.SessionNumber = $"{prefix}-{ts}-{Random.Shared.Next(100, 999)}";
        }

        foreach (var entry in ChangeTracker.Entries<OperationCorrectionProposal>()
                     .Where(e => e.State == EntityState.Added && string.IsNullOrWhiteSpace(e.Entity.ProposalNumber)))
        {
            var ts = (entry.Entity.RequestedAt == default ? now : entry.Entity.RequestedAt).ToString("yyyyMMddHHmmss");
            entry.Entity.ProposalNumber = $"COR-{ts}-{Random.Shared.Next(100, 999)}";
        }

        if (!Database.IsRelational())
        {
            var pendingRecalls = ChangeTracker.Entries<MerchantExpiryRecall>()
                .Where(e => e.State == EntityState.Added && string.IsNullOrWhiteSpace(e.Entity.Reference))
                .ToList();
            if (pendingRecalls.Count > 0)
            {
                var next = MerchantExpiryRecalls.Local
                    .Select(r => ParseSequentialNumber(r.Reference, "MRC-"))
                    .DefaultIfEmpty(0L)
                    .Max();
                foreach (var entry in pendingRecalls)
                {
                    next += suffixCounter;
                    entry.Entity.Reference = $"MRC-{next:D12}";
                }
            }
        }
    }

    private static long ParseSequentialNumber(string? value, string prefix)
    {
        if (string.IsNullOrWhiteSpace(value) || !value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return 0L;
        }

        return long.TryParse(value[prefix.Length..], out var parsed) ? parsed : 0L;
    }
}
