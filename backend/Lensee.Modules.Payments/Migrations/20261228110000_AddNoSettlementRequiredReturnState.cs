using Lensee.Modules.Payments.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lensee.Modules.Payments.Migrations;

[DbContext(typeof(PaymentsDbContext))]
[Migration("20261228110000_AddNoSettlementRequiredReturnState")]
public sealed class AddNoSettlementRequiredReturnState : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE payments.return_entitlements
            DROP CONSTRAINT chk_return_entitlement_status;
        ALTER TABLE payments.return_entitlements
            ADD CONSTRAINT chk_return_entitlement_status
            CHECK (status in ('PendingValuation','Held','Reserved','Settled','NoSettlementRequired','Cancelled'));

        WITH reclassified AS (
            UPDATE payments.return_entitlements
               SET status = 'NoSettlementRequired',
                   updated_at = CURRENT_TIMESTAMP
             WHERE status = 'Held'
               AND normal_amount = 0
               AND exception_amount = 0
               AND reserved_amount = 0
               AND settled_amount = 0
               AND source_settled_amount = 0
               AND account_level_settled_amount = 0
               AND merchant_account_settled_amount = 0
               AND other_payments_settled_amount = 0
               AND reserved_scope IS NULL
               AND payment_track IS DISTINCT FROM 'FailedDeliveryReconciliationRequired'
            RETURNING id, return_operation_id, merchant_id
        )
        INSERT INTO payments.payment_audit_events
            ("Id", action, previous_status, new_status, merchant_id, operation_id, actor_id, occurred_at, amount, reason, data_json)
        SELECT uuid_generate_v4(),
               'ReturnEntitlementNoSettlementRequired',
               'Held',
               'NoSettlementRequired',
               merchant_id,
               return_operation_id,
               '00000000-0000-0000-0000-000000000000'::uuid,
               CURRENT_TIMESTAMP,
               0,
               'Reclassified automatically because the confirmed return has no payable amount.',
               jsonb_build_object('entitlementId', id)
          FROM reclassified;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE payments.return_entitlements
            DROP CONSTRAINT chk_return_entitlement_status;
        WITH reverted AS (
            UPDATE payments.return_entitlements
               SET status = 'Held',
                   updated_at = CURRENT_TIMESTAMP
             WHERE status = 'NoSettlementRequired'
            RETURNING id, return_operation_id, merchant_id
        )
        INSERT INTO payments.payment_audit_events
            ("Id", action, previous_status, new_status, merchant_id, operation_id, actor_id, occurred_at, amount, reason, data_json)
        SELECT uuid_generate_v4(),
               'ReturnEntitlementNoSettlementRequiredReverted',
               'NoSettlementRequired',
               'Held',
               merchant_id,
               return_operation_id,
               '00000000-0000-0000-0000-000000000000'::uuid,
               CURRENT_TIMESTAMP,
               0,
               'Reverted the zero-value return status migration.',
               jsonb_build_object('entitlementId', id)
          FROM reverted;
        ALTER TABLE payments.return_entitlements
            ADD CONSTRAINT chk_return_entitlement_status
            CHECK (status in ('PendingValuation','Held','Reserved','Settled','Cancelled'));
        """);
}
