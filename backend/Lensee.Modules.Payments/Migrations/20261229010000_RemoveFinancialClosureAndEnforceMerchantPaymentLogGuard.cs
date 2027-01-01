using Lensee.Modules.Payments.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lensee.Modules.Payments.Migrations;

[DbContext(typeof(PaymentsDbContext))]
[Migration("20261229010000_RemoveFinancialClosureAndEnforceMerchantPaymentLogGuard")]
public sealed class RemoveFinancialClosureAndEnforceMerchantPaymentLogGuard : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE IF EXISTS payments.merchant_financial_closure_cancellations;
        DROP TABLE IF EXISTS payments.merchant_financial_closure_items;
        DROP TABLE IF EXISTS payments.merchant_financial_closure_proposals;

        CREATE OR REPLACE FUNCTION payments.prevent_merchant_main_payment_log_insert()
        RETURNS trigger AS $$
        BEGIN
            IF NEW.merchant_id IS NOT NULL OR NEW.scope = 'MerchantAccount' THEN
                RAISE EXCEPTION 'Merchant operations must not create main_payment_logs rows; use the merchant account ledger.'
                    USING ERRCODE = '23514';
            END IF;
            RETURN NEW;
        END;
        $$ LANGUAGE plpgsql;

        DROP TRIGGER IF EXISTS trg_main_payment_logs_block_merchant_insert ON payments.main_payment_logs;
        CREATE TRIGGER trg_main_payment_logs_block_merchant_insert
            BEFORE INSERT ON payments.main_payment_logs
            FOR EACH ROW
            EXECUTE FUNCTION payments.prevent_merchant_main_payment_log_insert();
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER IF EXISTS trg_main_payment_logs_block_merchant_insert ON payments.main_payment_logs;
        DROP FUNCTION IF EXISTS payments.prevent_merchant_main_payment_log_insert();
        """);
}
