using Lensee.Modules.Operations.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lensee.Modules.Operations.Migrations;

[DbContext(typeof(OperationsDbContext))]
[Migration("20261229010000_RemoveOperationFinancialClosure")]
public sealed class RemoveOperationFinancialClosure : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE operations.operation_logs
            DROP CONSTRAINT IF EXISTS chk_op_financial_closure_status;

        ALTER TABLE operations.operation_logs
            DROP COLUMN IF EXISTS financial_closure_status,
            DROP COLUMN IF EXISTS financial_closure_proposal_id,
            DROP COLUMN IF EXISTS financially_closed_by,
            DROP COLUMN IF EXISTS financially_closed_at;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE operations.operation_logs
            ADD COLUMN IF NOT EXISTS financial_closure_status varchar(30) NOT NULL DEFAULT 'Open',
            ADD COLUMN IF NOT EXISTS financial_closure_proposal_id uuid,
            ADD COLUMN IF NOT EXISTS financially_closed_by uuid,
            ADD COLUMN IF NOT EXISTS financially_closed_at timestamp without time zone;

        ALTER TABLE operations.operation_logs
            DROP CONSTRAINT IF EXISTS chk_op_financial_closure_status;
        ALTER TABLE operations.operation_logs
            ADD CONSTRAINT chk_op_financial_closure_status
            CHECK (financial_closure_status in ('Open','FinanciallyClosed'));
        """);
}
