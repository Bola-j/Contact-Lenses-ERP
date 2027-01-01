using Lensee.Modules.Payments.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lensee.Modules.Payments.Migrations;

[DbContext(typeof(PaymentsDbContext))]
[Migration("20261224190000_AddCollectionApprovalFifoEffect")]
public sealed class AddCollectionApprovalFifoEffect : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>(name: "approval_fifo_effect_json", schema: "payments", table: "merchant_account_collection_drafts", type: "jsonb", nullable: true);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "approval_fifo_effect_json", schema: "payments", table: "merchant_account_collection_drafts");
}
