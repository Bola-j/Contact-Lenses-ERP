using Lensee.Modules.Finance.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lensee.Modules.Finance.Migrations;

[DbContext(typeof(FinanceDbContext))]
[Migration("20261231011500_AddCanonicalFinanceReferences")]
public partial class AddCanonicalFinanceReferences : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "account_code", schema: "finance", table: "finance_accounts", type: "character varying(24)", maxLength: 24, nullable: true);
        migrationBuilder.AddColumn<string>(name: "reference", schema: "finance", table: "finance_expenses", type: "character varying(24)", maxLength: 24, nullable: true);
        migrationBuilder.AddColumn<string>(name: "reference", schema: "finance", table: "c_level_withdrawals", type: "character varying(24)", maxLength: 24, nullable: true);
        migrationBuilder.AddColumn<string>(name: "reference", schema: "finance", table: "c_level_withdrawal_repayments", type: "character varying(24)", maxLength: 24, nullable: true);
        migrationBuilder.AddColumn<string>(name: "reference", schema: "finance", table: "finance_transfers", type: "character varying(24)", maxLength: 24, nullable: true);
        migrationBuilder.AddColumn<string>(name: "reference", schema: "finance", table: "finance_opening_balances", type: "character varying(24)", maxLength: 24, nullable: true);
        migrationBuilder.AddColumn<string>(name: "reference", schema: "finance", table: "finance_ledger_entries", type: "character varying(24)", maxLength: 24, nullable: true);

        migrationBuilder.Sql("""
            CREATE TABLE IF NOT EXISTS finance.finance_reference_counters (
                prefix character varying(10) NOT NULL PRIMARY KEY,
                next_value bigint NOT NULL
            );

            WITH ordered AS (SELECT id, row_number() OVER (ORDER BY created_at, id) AS seq FROM finance.finance_accounts WHERE account_code IS NULL OR btrim(account_code) = '')
            UPDATE finance.finance_accounts t SET account_code = 'ACC-' || lpad(o.seq::text, 12, '0') FROM ordered o WHERE t.id = o.id;

            WITH ordered AS (SELECT id, row_number() OVER (ORDER BY created_at, id) AS seq FROM finance.finance_expenses WHERE reference IS NULL OR btrim(reference) = '')
            UPDATE finance.finance_expenses t SET reference = 'EXP-' || lpad(o.seq::text, 12, '0') FROM ordered o WHERE t.id = o.id;

            WITH ordered AS (SELECT id, row_number() OVER (ORDER BY created_at, id) AS seq FROM finance.c_level_withdrawals WHERE reference IS NULL OR btrim(reference) = '')
            UPDATE finance.c_level_withdrawals t SET reference = 'WDR-' || lpad(o.seq::text, 12, '0') FROM ordered o WHERE t.id = o.id;

            WITH ordered AS (SELECT id, row_number() OVER (ORDER BY created_at, id) AS seq FROM finance.c_level_withdrawal_repayments WHERE reference IS NULL OR btrim(reference) = '')
            UPDATE finance.c_level_withdrawal_repayments t SET reference = 'RPY-' || lpad(o.seq::text, 12, '0') FROM ordered o WHERE t.id = o.id;

            WITH ordered AS (SELECT id, row_number() OVER (ORDER BY created_at, id) AS seq FROM finance.finance_transfers WHERE reference IS NULL OR btrim(reference) = '')
            UPDATE finance.finance_transfers t SET reference = 'TRF-' || lpad(o.seq::text, 12, '0') FROM ordered o WHERE t.id = o.id;

            WITH ordered AS (SELECT id, row_number() OVER (ORDER BY created_at, id) AS seq FROM finance.finance_opening_balances WHERE reference IS NULL OR btrim(reference) = '')
            UPDATE finance.finance_opening_balances t SET reference = 'FOB-' || lpad(o.seq::text, 12, '0') FROM ordered o WHERE t.id = o.id;

            WITH ordered AS (SELECT id, row_number() OVER (ORDER BY created_at, id) AS seq FROM finance.finance_ledger_entries WHERE reference IS NULL OR btrim(reference) = '')
            UPDATE finance.finance_ledger_entries t SET reference = 'FLE-' || lpad(o.seq::text, 12, '0') FROM ordered o WHERE t.id = o.id;

            INSERT INTO finance.finance_reference_counters (prefix, next_value)
            VALUES
                ('ACC', COALESCE((SELECT MAX(substring(account_code from 5)::bigint) FROM finance.finance_accounts WHERE account_code ~ '^ACC-[0-9]+$'), 0) + 1),
                ('EXP', COALESCE((SELECT MAX(substring(reference from 5)::bigint) FROM finance.finance_expenses WHERE reference ~ '^EXP-[0-9]+$'), 0) + 1),
                ('WDR', COALESCE((SELECT MAX(substring(reference from 5)::bigint) FROM finance.c_level_withdrawals WHERE reference ~ '^WDR-[0-9]+$'), 0) + 1),
                ('RPY', COALESCE((SELECT MAX(substring(reference from 5)::bigint) FROM finance.c_level_withdrawal_repayments WHERE reference ~ '^RPY-[0-9]+$'), 0) + 1),
                ('TRF', COALESCE((SELECT MAX(substring(reference from 5)::bigint) FROM finance.finance_transfers WHERE reference ~ '^TRF-[0-9]+$'), 0) + 1),
                ('FOB', COALESCE((SELECT MAX(substring(reference from 5)::bigint) FROM finance.finance_opening_balances WHERE reference ~ '^FOB-[0-9]+$'), 0) + 1),
                ('FLE', COALESCE((SELECT MAX(substring(reference from 5)::bigint) FROM finance.finance_ledger_entries WHERE reference ~ '^FLE-[0-9]+$'), 0) + 1)
            ON CONFLICT (prefix) DO UPDATE
            SET next_value = GREATEST(finance.finance_reference_counters.next_value, EXCLUDED.next_value);

            CREATE OR REPLACE FUNCTION finance.assign_finance_reference()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $$
            DECLARE
                prefix_code text := TG_ARGV[0];
                allocated bigint;
            BEGIN
                IF TG_TABLE_NAME = 'finance_accounts' THEN
                    IF NEW.account_code IS NULL OR btrim(NEW.account_code) = '' THEN
                        INSERT INTO finance.finance_reference_counters (prefix, next_value)
                        VALUES (prefix_code, 2)
                        ON CONFLICT (prefix) DO UPDATE
                        SET next_value = finance.finance_reference_counters.next_value + 1
                        RETURNING next_value - 1 INTO allocated;

                        NEW.account_code := prefix_code || '-' || lpad(allocated::text, 12, '0');
                    END IF;
                ELSE
                    IF NEW.reference IS NULL OR btrim(NEW.reference) = '' THEN
                        INSERT INTO finance.finance_reference_counters (prefix, next_value)
                        VALUES (prefix_code, 2)
                        ON CONFLICT (prefix) DO UPDATE
                        SET next_value = finance.finance_reference_counters.next_value + 1
                        RETURNING next_value - 1 INTO allocated;

                        NEW.reference := prefix_code || '-' || lpad(allocated::text, 12, '0');
                    END IF;
                END IF;
                RETURN NEW;
            END;
            $$;

            DROP TRIGGER IF EXISTS trg_finance_accounts_assign_reference ON finance.finance_accounts;
            CREATE TRIGGER trg_finance_accounts_assign_reference BEFORE INSERT ON finance.finance_accounts FOR EACH ROW EXECUTE FUNCTION finance.assign_finance_reference('ACC');

            DROP TRIGGER IF EXISTS trg_finance_expenses_assign_reference ON finance.finance_expenses;
            CREATE TRIGGER trg_finance_expenses_assign_reference BEFORE INSERT ON finance.finance_expenses FOR EACH ROW EXECUTE FUNCTION finance.assign_finance_reference('EXP');

            DROP TRIGGER IF EXISTS trg_c_level_withdrawals_assign_reference ON finance.c_level_withdrawals;
            CREATE TRIGGER trg_c_level_withdrawals_assign_reference BEFORE INSERT ON finance.c_level_withdrawals FOR EACH ROW EXECUTE FUNCTION finance.assign_finance_reference('WDR');

            DROP TRIGGER IF EXISTS trg_c_level_withdrawal_repayments_assign_reference ON finance.c_level_withdrawal_repayments;
            CREATE TRIGGER trg_c_level_withdrawal_repayments_assign_reference BEFORE INSERT ON finance.c_level_withdrawal_repayments FOR EACH ROW EXECUTE FUNCTION finance.assign_finance_reference('RPY');

            DROP TRIGGER IF EXISTS trg_finance_transfers_assign_reference ON finance.finance_transfers;
            CREATE TRIGGER trg_finance_transfers_assign_reference BEFORE INSERT ON finance.finance_transfers FOR EACH ROW EXECUTE FUNCTION finance.assign_finance_reference('TRF');

            DROP TRIGGER IF EXISTS trg_finance_opening_balances_assign_reference ON finance.finance_opening_balances;
            CREATE TRIGGER trg_finance_opening_balances_assign_reference BEFORE INSERT ON finance.finance_opening_balances FOR EACH ROW EXECUTE FUNCTION finance.assign_finance_reference('FOB');

            DROP TRIGGER IF EXISTS trg_finance_ledger_entries_assign_reference ON finance.finance_ledger_entries;
            CREATE TRIGGER trg_finance_ledger_entries_assign_reference BEFORE INSERT ON finance.finance_ledger_entries FOR EACH ROW EXECUTE FUNCTION finance.assign_finance_reference('FLE');
            """);

        migrationBuilder.AlterColumn<string>(name: "account_code", schema: "finance", table: "finance_accounts", type: "character varying(24)", maxLength: 24, nullable: false, oldClrType: typeof(string), oldType: "character varying(24)", oldMaxLength: 24, oldNullable: true);
        migrationBuilder.AlterColumn<string>(name: "reference", schema: "finance", table: "finance_expenses", type: "character varying(24)", maxLength: 24, nullable: false, oldClrType: typeof(string), oldType: "character varying(24)", oldMaxLength: 24, oldNullable: true);
        migrationBuilder.AlterColumn<string>(name: "reference", schema: "finance", table: "c_level_withdrawals", type: "character varying(24)", maxLength: 24, nullable: false, oldClrType: typeof(string), oldType: "character varying(24)", oldMaxLength: 24, oldNullable: true);
        migrationBuilder.AlterColumn<string>(name: "reference", schema: "finance", table: "c_level_withdrawal_repayments", type: "character varying(24)", maxLength: 24, nullable: false, oldClrType: typeof(string), oldType: "character varying(24)", oldMaxLength: 24, oldNullable: true);
        migrationBuilder.AlterColumn<string>(name: "reference", schema: "finance", table: "finance_transfers", type: "character varying(24)", maxLength: 24, nullable: false, oldClrType: typeof(string), oldType: "character varying(24)", oldMaxLength: 24, oldNullable: true);
        migrationBuilder.AlterColumn<string>(name: "reference", schema: "finance", table: "finance_opening_balances", type: "character varying(24)", maxLength: 24, nullable: false, oldClrType: typeof(string), oldType: "character varying(24)", oldMaxLength: 24, oldNullable: true);
        migrationBuilder.AlterColumn<string>(name: "reference", schema: "finance", table: "finance_ledger_entries", type: "character varying(24)", maxLength: 24, nullable: false, oldClrType: typeof(string), oldType: "character varying(24)", oldMaxLength: 24, oldNullable: true);

        migrationBuilder.CreateIndex(name: "ux_finance_accounts_account_code", schema: "finance", table: "finance_accounts", column: "account_code", unique: true);
        migrationBuilder.CreateIndex(name: "ux_finance_expenses_reference", schema: "finance", table: "finance_expenses", column: "reference", unique: true);
        migrationBuilder.CreateIndex(name: "ux_c_level_withdrawals_reference", schema: "finance", table: "c_level_withdrawals", column: "reference", unique: true);
        migrationBuilder.CreateIndex(name: "ux_c_level_withdrawal_repayments_reference", schema: "finance", table: "c_level_withdrawal_repayments", column: "reference", unique: true);
        migrationBuilder.CreateIndex(name: "ux_finance_transfers_reference", schema: "finance", table: "finance_transfers", column: "reference", unique: true);
        migrationBuilder.CreateIndex(name: "ux_finance_opening_balances_reference", schema: "finance", table: "finance_opening_balances", column: "reference", unique: true);
        migrationBuilder.CreateIndex(name: "ux_finance_ledger_entries_reference", schema: "finance", table: "finance_ledger_entries", column: "reference", unique: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trg_finance_accounts_assign_reference ON finance.finance_accounts;
            DROP TRIGGER IF EXISTS trg_finance_expenses_assign_reference ON finance.finance_expenses;
            DROP TRIGGER IF EXISTS trg_c_level_withdrawals_assign_reference ON finance.c_level_withdrawals;
            DROP TRIGGER IF EXISTS trg_c_level_withdrawal_repayments_assign_reference ON finance.c_level_withdrawal_repayments;
            DROP TRIGGER IF EXISTS trg_finance_transfers_assign_reference ON finance.finance_transfers;
            DROP TRIGGER IF EXISTS trg_finance_opening_balances_assign_reference ON finance.finance_opening_balances;
            DROP TRIGGER IF EXISTS trg_finance_ledger_entries_assign_reference ON finance.finance_ledger_entries;
            DROP FUNCTION IF EXISTS finance.assign_finance_reference();
            DROP TABLE IF EXISTS finance.finance_reference_counters;
            """);

        migrationBuilder.DropIndex(name: "ux_finance_accounts_account_code", schema: "finance", table: "finance_accounts");
        migrationBuilder.DropIndex(name: "ux_finance_expenses_reference", schema: "finance", table: "finance_expenses");
        migrationBuilder.DropIndex(name: "ux_c_level_withdrawals_reference", schema: "finance", table: "c_level_withdrawals");
        migrationBuilder.DropIndex(name: "ux_c_level_withdrawal_repayments_reference", schema: "finance", table: "c_level_withdrawal_repayments");
        migrationBuilder.DropIndex(name: "ux_finance_transfers_reference", schema: "finance", table: "finance_transfers");
        migrationBuilder.DropIndex(name: "ux_finance_opening_balances_reference", schema: "finance", table: "finance_opening_balances");
        migrationBuilder.DropIndex(name: "ux_finance_ledger_entries_reference", schema: "finance", table: "finance_ledger_entries");

        migrationBuilder.DropColumn(name: "account_code", schema: "finance", table: "finance_accounts");
        migrationBuilder.DropColumn(name: "reference", schema: "finance", table: "finance_expenses");
        migrationBuilder.DropColumn(name: "reference", schema: "finance", table: "c_level_withdrawals");
        migrationBuilder.DropColumn(name: "reference", schema: "finance", table: "c_level_withdrawal_repayments");
        migrationBuilder.DropColumn(name: "reference", schema: "finance", table: "finance_transfers");
        migrationBuilder.DropColumn(name: "reference", schema: "finance", table: "finance_opening_balances");
        migrationBuilder.DropColumn(name: "reference", schema: "finance", table: "finance_ledger_entries");
    }
}
