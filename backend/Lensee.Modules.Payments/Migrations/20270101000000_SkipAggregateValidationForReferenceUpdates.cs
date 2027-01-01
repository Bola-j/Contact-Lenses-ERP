using Lensee.Modules.Payments.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lensee.Modules.Payments.Migrations;

[DbContext(typeof(PaymentsDbContext))]
[Migration("20270101000000_SkipAggregateValidationForReferenceUpdates")]
public sealed class SkipAggregateValidationForReferenceUpdates : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE OR REPLACE FUNCTION payments.verify_main_payment_log_aggregates()
        RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE paid numeric(18,4); DECLARE pending numeric(18,4);
        BEGIN
            IF TG_OP = 'UPDATE'
               AND NEW.payment_method IS NOT DISTINCT FROM OLD.payment_method
               AND NEW.is_deleted IS NOT DISTINCT FROM OLD.is_deleted
               AND NEW.amount_paid IS NOT DISTINCT FROM OLD.amount_paid
               AND NEW.pending_amount IS NOT DISTINCT FROM OLD.pending_amount THEN
                RETURN NULL;
            END IF;
            IF NEW.payment_method IS NOT NULL OR NEW.is_deleted THEN RETURN NULL; END IF;
            SELECT coalesce(sum(amount) FILTER (WHERE sub_log_status = 'Confirmed'), 0),
                   coalesce(sum(amount) FILTER (WHERE sub_log_status = 'Draft'), 0)
            INTO paid, pending FROM payments.installment_sub_logs WHERE main_log_id = NEW.id;
            IF NEW.amount_paid <> paid OR NEW.pending_amount <> pending THEN
                RAISE EXCEPTION 'Payment aggregate mismatch for main log %', NEW.id;
            END IF;
            RETURN NULL;
        END $$;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE OR REPLACE FUNCTION payments.verify_main_payment_log_aggregates()
        RETURNS trigger LANGUAGE plpgsql AS $$
        DECLARE paid numeric(18,4); DECLARE pending numeric(18,4);
        BEGIN
            IF NEW.payment_method IS NOT NULL OR NEW.is_deleted THEN RETURN NULL; END IF;
            SELECT coalesce(sum(amount) FILTER (WHERE sub_log_status = 'Confirmed'), 0),
                   coalesce(sum(amount) FILTER (WHERE sub_log_status = 'Draft'), 0)
            INTO paid, pending FROM payments.installment_sub_logs WHERE main_log_id = NEW.id;
            IF NEW.amount_paid <> paid OR NEW.pending_amount <> pending THEN
                RAISE EXCEPTION 'Payment aggregate mismatch for main log %', NEW.id;
            END IF;
            RETURN NULL;
        END $$;
        """);
}

