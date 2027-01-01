using Lensee.Modules.Operations.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lensee.Modules.Operations.Migrations;

[DbContext(typeof(OperationsDbContext))]
[Migration("20261208090000_AddMerchantRecallNoStockApproval")]
public partial class AddMerchantRecallNoStockApproval : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "no_stock_approval_note", schema: "operations", table: "merchant_expiry_recalls", type: "character varying(1000)", maxLength: 1000, nullable: true);
        migrationBuilder.AddColumn<Guid>(name: "no_stock_approval_requested_by", schema: "operations", table: "merchant_expiry_recalls", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<DateTime>(name: "no_stock_approval_requested_at", schema: "operations", table: "merchant_expiry_recalls", type: "timestamp without time zone", nullable: true);
        migrationBuilder.AddColumn<Guid>(name: "no_stock_approval_approved_by", schema: "operations", table: "merchant_expiry_recalls", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<DateTime>(name: "no_stock_approval_approved_at", schema: "operations", table: "merchant_expiry_recalls", type: "timestamp without time zone", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "no_stock_approval_note", schema: "operations", table: "merchant_expiry_recalls");
        migrationBuilder.DropColumn(name: "no_stock_approval_requested_by", schema: "operations", table: "merchant_expiry_recalls");
        migrationBuilder.DropColumn(name: "no_stock_approval_requested_at", schema: "operations", table: "merchant_expiry_recalls");
        migrationBuilder.DropColumn(name: "no_stock_approval_approved_by", schema: "operations", table: "merchant_expiry_recalls");
        migrationBuilder.DropColumn(name: "no_stock_approval_approved_at", schema: "operations", table: "merchant_expiry_recalls");
    }
}
