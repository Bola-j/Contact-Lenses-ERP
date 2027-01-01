using Lensee.Modules.Payments.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
namespace Lensee.Modules.Payments.Migrations;

[DbContext(typeof(PaymentsDbContext))]
[Migration("20261224120000_AddClosureCancellationAudit")]
public sealed class AddClosureCancellationAudit : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE payments.merchant_financial_closure_items DROP CONSTRAINT chk_financial_closure_item_decision;
        ALTER TABLE payments.merchant_financial_closure_items ADD CONSTRAINT chk_financial_closure_item_decision CHECK (decision IN ('Pending','Approved','Rejected','Cancelled'));
        ALTER TABLE payments.merchant_financial_closure_proposals DROP CONSTRAINT chk_financial_closure_proposal_status;
        ALTER TABLE payments.merchant_financial_closure_proposals ADD CONSTRAINT chk_financial_closure_proposal_status CHECK (status IN ('PendingAdminReview','PartiallyApproved','Approved','Rejected','Cancelled'));
        CREATE TABLE payments.merchant_financial_closure_cancellations (
            id uuid PRIMARY KEY, operation_id uuid NOT NULL, proposal_id uuid NOT NULL,
            item_id uuid NOT NULL, movement_entry_id uuid NOT NULL, actor_id uuid NOT NULL,
            cancelled_at timestamp without time zone NOT NULL, previous_decision text NOT NULL,
            remaining_amount numeric(18,4) NOT NULL);
        """);
    protected override void Down(MigrationBuilder migrationBuilder) => throw new NotSupportedException("Closure audit history must be preserved.");
}
