using Lensee.Modules.Operations.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lensee.Modules.Operations.Migrations;

[DbContext(typeof(OperationsDbContext))]
[Migration("20261231010500_AddCanonicalOperationsReferences")]
public partial class AddCanonicalOperationsReferences : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "session_number",
            schema: "operations",
            table: "stocktake_sessions",
            type: "character varying(50)",
            maxLength: 50,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "proposal_number",
            schema: "operations",
            table: "operation_correction_proposals",
            type: "character varying(50)",
            maxLength: 50,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "reference",
            schema: "operations",
            table: "merchant_expiry_recalls",
            type: "character varying(24)",
            maxLength: 24,
            nullable: true);

        migrationBuilder.Sql("""
            CREATE TABLE IF NOT EXISTS operations.operations_reference_counters (
                prefix character varying(10) NOT NULL PRIMARY KEY,
                next_value bigint NOT NULL
            );

            WITH ordered_sessions AS (
                SELECT id,
                       CASE WHEN purpose = 'SupplyReceiving' THEN 'RCV' ELSE 'STK' END AS prefix,
                       to_char(COALESCE(created_at, session_date, CURRENT_TIMESTAMP), 'YYYYMMDDHH24MISS') AS ts,
                       row_number() OVER (
                           PARTITION BY CASE WHEN purpose = 'SupplyReceiving' THEN 'RCV' ELSE 'STK' END,
                                        to_char(COALESCE(created_at, session_date, CURRENT_TIMESTAMP), 'YYYYMMDDHH24MISS')
                           ORDER BY created_at, id
                       ) AS seq
                FROM operations.stocktake_sessions
                WHERE session_number IS NULL OR btrim(session_number) = ''
            )
            UPDATE operations.stocktake_sessions s
            SET session_number = o.prefix || '-' || o.ts || '-' || lpad(((o.seq % 900) + 100)::text, 3, '0')
            FROM ordered_sessions o
            WHERE s.id = o.id;

            WITH ordered_proposals AS (
                SELECT id,
                       to_char(COALESCE(requested_at, CURRENT_TIMESTAMP), 'YYYYMMDDHH24MISS') AS ts,
                       row_number() OVER (
                           PARTITION BY to_char(COALESCE(requested_at, CURRENT_TIMESTAMP), 'YYYYMMDDHH24MISS')
                           ORDER BY requested_at, id
                       ) AS seq
                FROM operations.operation_correction_proposals
                WHERE proposal_number IS NULL OR btrim(proposal_number) = ''
            )
            UPDATE operations.operation_correction_proposals p
            SET proposal_number = 'COR-' || o.ts || '-' || lpad(((o.seq % 900) + 100)::text, 3, '0')
            FROM ordered_proposals o
            WHERE p.id = o.id;

            WITH ordered_recalls AS (
                SELECT id,
                       row_number() OVER (ORDER BY created_at, id) AS seq
                FROM operations.merchant_expiry_recalls
                WHERE reference IS NULL OR btrim(reference) = ''
            )
            UPDATE operations.merchant_expiry_recalls r
            SET reference = 'MRC-' || lpad(o.seq::text, 12, '0')
            FROM ordered_recalls o
            WHERE r.id = o.id;

            INSERT INTO operations.operations_reference_counters (prefix, next_value)
            VALUES (
                'MRC',
                COALESCE((SELECT MAX(substring(reference from 5)::bigint) FROM operations.merchant_expiry_recalls WHERE reference ~ '^MRC-[0-9]+$'), 0) + 1
            )
            ON CONFLICT (prefix) DO UPDATE
            SET next_value = GREATEST(operations.operations_reference_counters.next_value, EXCLUDED.next_value);

            CREATE OR REPLACE FUNCTION operations.assign_merchant_expiry_recall_reference()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $$
            DECLARE
                allocated bigint;
            BEGIN
                IF NEW.reference IS NULL OR btrim(NEW.reference) = '' THEN
                    INSERT INTO operations.operations_reference_counters (prefix, next_value)
                    VALUES ('MRC', 2)
                    ON CONFLICT (prefix) DO UPDATE
                    SET next_value = operations.operations_reference_counters.next_value + 1
                    RETURNING next_value - 1 INTO allocated;

                    NEW.reference := 'MRC-' || lpad(allocated::text, 12, '0');
                END IF;
                RETURN NEW;
            END;
            $$;

            DROP TRIGGER IF EXISTS trg_merchant_expiry_recalls_assign_reference ON operations.merchant_expiry_recalls;
            CREATE TRIGGER trg_merchant_expiry_recalls_assign_reference
            BEFORE INSERT ON operations.merchant_expiry_recalls
            FOR EACH ROW
            EXECUTE FUNCTION operations.assign_merchant_expiry_recall_reference();

            WITH hex_ops AS (
                SELECT id,
                       CASE WHEN operation_number LIKE 'OP-REV-%' THEN 'OP-REV' ELSE 'OP-RPL' END AS prefix,
                       to_char(COALESCE(created_at, CURRENT_TIMESTAMP), 'YYYYMMDDHH24MISS') AS ts,
                       row_number() OVER (
                           PARTITION BY CASE WHEN operation_number LIKE 'OP-REV-%' THEN 'OP-REV' ELSE 'OP-RPL' END,
                                        to_char(COALESCE(created_at, CURRENT_TIMESTAMP), 'YYYYMMDDHH24MISS')
                           ORDER BY created_at, id
                       ) AS seq
                FROM operations.operation_logs
                WHERE operation_number ~ '^OP-(REV|RPL)-[0-9a-fA-F]{32}$'
            )
            UPDATE operations.operation_logs o
            SET operation_number = h.prefix || '-' || h.ts || '-' || lpad(((h.seq % 900) + 100)::text, 3, '0')
            FROM hex_ops h
            WHERE o.id = h.id;
            """);

        migrationBuilder.AlterColumn<string>(
            name: "session_number",
            schema: "operations",
            table: "stocktake_sessions",
            type: "character varying(50)",
            maxLength: 50,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(50)",
            oldMaxLength: 50,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "proposal_number",
            schema: "operations",
            table: "operation_correction_proposals",
            type: "character varying(50)",
            maxLength: 50,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(50)",
            oldMaxLength: 50,
            oldNullable: true);

        migrationBuilder.AlterColumn<string>(
            name: "reference",
            schema: "operations",
            table: "merchant_expiry_recalls",
            type: "character varying(24)",
            maxLength: 24,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(24)",
            oldMaxLength: 24,
            oldNullable: true);

        migrationBuilder.CreateIndex(
            name: "ux_stocktake_sessions_session_number",
            schema: "operations",
            table: "stocktake_sessions",
            column: "session_number",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ux_operation_correction_proposals_number",
            schema: "operations",
            table: "operation_correction_proposals",
            column: "proposal_number",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ux_merchant_expiry_recalls_reference",
            schema: "operations",
            table: "merchant_expiry_recalls",
            column: "reference",
            unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trg_merchant_expiry_recalls_assign_reference ON operations.merchant_expiry_recalls;
            DROP FUNCTION IF EXISTS operations.assign_merchant_expiry_recall_reference();
            DROP TABLE IF EXISTS operations.operations_reference_counters;
            """);

        migrationBuilder.DropIndex(name: "ux_stocktake_sessions_session_number", schema: "operations", table: "stocktake_sessions");
        migrationBuilder.DropIndex(name: "ux_operation_correction_proposals_number", schema: "operations", table: "operation_correction_proposals");
        migrationBuilder.DropIndex(name: "ux_merchant_expiry_recalls_reference", schema: "operations", table: "merchant_expiry_recalls");

        migrationBuilder.DropColumn(name: "session_number", schema: "operations", table: "stocktake_sessions");
        migrationBuilder.DropColumn(name: "proposal_number", schema: "operations", table: "operation_correction_proposals");
        migrationBuilder.DropColumn(name: "reference", schema: "operations", table: "merchant_expiry_recalls");
    }
}
