using Lensee.Modules.Payments.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lensee.Modules.Payments.Migrations;

[DbContext(typeof(PaymentsDbContext))]
[Migration("20261220160000_AddCanonicalPaymentReferences")]
public sealed class AddCanonicalPaymentReferences : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE payments.payment_reference_counters (
                kind varchar(8) PRIMARY KEY,
                next_value bigint NOT NULL CHECK (next_value BETWEEN 1 AND 1000000000000)
            );
            CREATE TABLE payments.payment_references (
                kind varchar(8) NOT NULL,
                record_id uuid NOT NULL,
                code varchar(24) NOT NULL UNIQUE CHECK (code ~ '^(PAY|COL|SUB|CASH|REF|ADJ)-[0-9]{12}$'),
                PRIMARY KEY (kind, record_id)
            );
            CREATE TABLE payments.payment_reference_aliases (
                alias varchar(100) NOT NULL,
                code varchar(24) NOT NULL REFERENCES payments.payment_references(code),
                PRIMARY KEY (alias, code)
            );

            CREATE UNIQUE INDEX ux_payment_references_upper_code ON payments.payment_references (upper(code));
            CREATE INDEX ix_payment_reference_aliases_upper_alias ON payments.payment_reference_aliases (upper(alias));

            CREATE FUNCTION payments.document_record_code(prefix text, id uuid)
            RETURNS text LANGUAGE plpgsql IMMUTABLE AS $fn$
            DECLARE
              raw bytea := uuid_send(id);
              alphabet constant text := '0123456789ABCDEFGHJKMNPQRSTVWXYZ';
              -- Matches .NET new BigInteger(id.ToByteArray(), isUnsigned: true, isBigEndian: false)
              le_order constant int[] := ARRAY[3,2,1,0,5,4,7,6,8,9,10,11,12,13,14,15];
              val numeric := 0;
              i int;
              rem int;
              chars text := '';
            BEGIN
              FOR i IN REVERSE 16..1 LOOP
                val := val * 256 + get_byte(raw, le_order[i]);
              END LOOP;
              FOR i IN 1..26 LOOP
                rem := mod(val, 32)::int;
                chars := substr(alphabet, rem + 1, 1) || chars;
                val := div(val, 32);
              END LOOP;
              RETURN prefix || '-' || chars;
            END $fn$;

            WITH source AS (
              SELECT 'PAY'::text AS kind, id AS record_id, initialized_at AS created_at, 'PAY-' || upper(left(replace(id::text, '-', ''), 8)) AS alias
                FROM payments.main_payment_logs
              UNION ALL
              SELECT 'COL'::text, "Id", drafted_at, 'COL-' || upper(left(replace("Id"::text, '-', ''), 8))
                FROM payments.merchant_account_collection_drafts
              UNION ALL
              SELECT 'SUB'::text, id, drafted_at, 'SUB-' || upper(left(replace(id::text, '-', ''), 8))
                FROM payments.installment_sub_logs
              UNION ALL
              SELECT CASE WHEN payment_type = 'CashRefund' THEN 'REF'::text ELSE 'CASH'::text END, id, payment_date, 'CASH-' || upper(left(replace(id::text, '-', ''), 8))
                FROM payments.cash_records
              UNION ALL
              SELECT 'ADJ'::text, id, created_at, 'ADJ-' || upper(left(replace(id::text, '-', ''), 8))
                FROM payments.financial_adjustments
            ), numbered AS (
              SELECT kind, record_id, alias, row_number() OVER (PARTITION BY kind ORDER BY created_at ASC, record_id ASC) AS number
                FROM source
            ), inserted AS (
              INSERT INTO payments.payment_references(kind, record_id, code)
              SELECT kind, record_id, kind || '-' || lpad(number::text, 12, '0') FROM numbered
              RETURNING kind, record_id, code
            )
            INSERT INTO payments.payment_reference_aliases(alias, code)
            SELECT numbered.alias, inserted.code FROM numbered JOIN inserted USING (kind, record_id)
            ON CONFLICT DO NOTHING;

            INSERT INTO payments.payment_reference_aliases(alias, code)
              SELECT 'COL-' || upper(left(replace(r.record_id::text, '-', ''), 12)), r.code
              FROM payments.payment_references r WHERE r.kind = 'COL'
              ON CONFLICT DO NOTHING;

            INSERT INTO payments.payment_reference_aliases(alias, code)
              SELECT 'REF-' || upper(left(replace(r.record_id::text, '-', ''), 8)), r.code
              FROM payments.payment_references r WHERE r.kind = 'REF'
              ON CONFLICT DO NOTHING;

            INSERT INTO payments.payment_reference_aliases(alias, code)
              SELECT payments.document_record_code('PAY', r.record_id), r.code
              FROM payments.payment_references r WHERE r.kind = 'PAY'
              ON CONFLICT DO NOTHING;

            INSERT INTO payments.payment_reference_aliases(alias, code)
              SELECT payments.document_record_code('CASH', r.record_id), r.code
              FROM payments.payment_references r WHERE r.kind = 'PAY'
              ON CONFLICT DO NOTHING;

            INSERT INTO payments.payment_reference_counters(kind, next_value)
              SELECT kind, count(*) + 1 FROM payments.payment_references GROUP BY kind;

            ALTER TABLE payments.main_payment_logs ADD COLUMN reference varchar(24);
            ALTER TABLE payments.merchant_account_collection_drafts ADD COLUMN reference varchar(24);
            ALTER TABLE payments.installment_sub_logs ADD COLUMN reference varchar(24);
            ALTER TABLE payments.cash_records ADD COLUMN reference varchar(24);
            ALTER TABLE payments.financial_adjustments ADD COLUMN reference varchar(24);

            -- Create unique indexes before updating rows: main_payment_logs has a
            -- deferrable aggregate constraint trigger whose queued UPDATE events
            -- block CREATE INDEX in the same transaction (PostgreSQL 55006).
            CREATE UNIQUE INDEX ux_main_payment_logs_reference ON payments.main_payment_logs(reference);
            CREATE UNIQUE INDEX ux_merchant_collection_drafts_reference ON payments.merchant_account_collection_drafts(reference);
            CREATE UNIQUE INDEX ux_installment_sub_logs_reference ON payments.installment_sub_logs(reference);
            CREATE UNIQUE INDEX ux_cash_records_reference ON payments.cash_records(reference);
            CREATE UNIQUE INDEX ux_financial_adjustments_reference ON payments.financial_adjustments(reference);

            -- The deferred aggregate constraint also fires for unrelated UPDATEs.
            -- Reference backfill must not validate historical rows whose aggregates
            -- are intentionally preserved; install a guard before touching reference.
            CREATE OR REPLACE FUNCTION payments.verify_main_payment_log_aggregates()
            RETURNS trigger LANGUAGE plpgsql AS $guard$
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
            END $guard$;

            UPDATE payments.main_payment_logs t SET reference = r.code FROM payments.payment_references r WHERE r.kind = 'PAY' AND r.record_id = t.id;
            UPDATE payments.merchant_account_collection_drafts t SET reference = r.code FROM payments.payment_references r WHERE r.kind = 'COL' AND r.record_id = t."Id";
            UPDATE payments.installment_sub_logs t SET reference = r.code FROM payments.payment_references r WHERE r.kind = 'SUB' AND r.record_id = t.id;
            UPDATE payments.cash_records t SET reference = r.code FROM payments.payment_references r WHERE r.record_id = t.id AND r.kind IN ('CASH', 'REF');
            UPDATE payments.financial_adjustments t SET reference = r.code FROM payments.payment_references r WHERE r.kind = 'ADJ' AND r.record_id = t.id;

            -- Flush deferrable constraint trigger events queued by the backfill UPDATEs
            -- before adding triggers or altering main_payment_logs to NOT NULL.
            SET CONSTRAINTS ALL IMMEDIATE;

            CREATE FUNCTION payments.assign_payment_reference() RETURNS trigger LANGUAGE plpgsql AS $body$
            DECLARE
              kind_value text;
              serial_value bigint;
              legacy_alias text;
              record_id_value uuid;
            BEGIN
              record_id_value := COALESCE(to_jsonb(NEW)->>'id', to_jsonb(NEW)->>'Id')::uuid;
              kind_value := CASE TG_TABLE_NAME
                WHEN 'main_payment_logs' THEN 'PAY'
                WHEN 'merchant_account_collection_drafts' THEN 'COL'
                WHEN 'installment_sub_logs' THEN 'SUB'
                WHEN 'financial_adjustments' THEN 'ADJ'
                WHEN 'cash_records' THEN CASE WHEN to_jsonb(NEW)->>'payment_type' = 'CashRefund' THEN 'REF' ELSE 'CASH' END
              END;
              INSERT INTO payments.payment_reference_counters(kind, next_value) VALUES (kind_value, 2)
                ON CONFLICT (kind) DO UPDATE SET next_value = payments.payment_reference_counters.next_value + 1
                RETURNING next_value - 1 INTO serial_value;
              NEW.reference := kind_value || '-' || lpad(serial_value::text, 12, '0');
              INSERT INTO payments.payment_references(kind, record_id, code) VALUES (kind_value, record_id_value, NEW.reference);
              legacy_alias := CASE WHEN TG_TABLE_NAME = 'cash_records' THEN 'CASH-' ELSE kind_value || '-' END || upper(left(replace(record_id_value::text, '-', ''), 8));
              INSERT INTO payments.payment_reference_aliases(alias, code) VALUES (legacy_alias, NEW.reference) ON CONFLICT DO NOTHING;
              IF kind_value = 'COL' THEN
                INSERT INTO payments.payment_reference_aliases(alias, code)
                  VALUES ('COL-' || upper(left(replace(record_id_value::text, '-', ''), 12)), NEW.reference) ON CONFLICT DO NOTHING;
              ELSIF kind_value = 'REF' THEN
                INSERT INTO payments.payment_reference_aliases(alias, code)
                  VALUES ('REF-' || upper(left(replace(record_id_value::text, '-', ''), 8)), NEW.reference) ON CONFLICT DO NOTHING;
              ELSIF kind_value = 'PAY' THEN
                INSERT INTO payments.payment_reference_aliases(alias, code)
                  VALUES (payments.document_record_code('PAY', record_id_value), NEW.reference) ON CONFLICT DO NOTHING;
                INSERT INTO payments.payment_reference_aliases(alias, code)
                  VALUES (payments.document_record_code('CASH', record_id_value), NEW.reference) ON CONFLICT DO NOTHING;
              END IF;
              RETURN NEW;
            END $body$;

            CREATE FUNCTION payments.prevent_payment_reference_change() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
              IF NEW.reference IS DISTINCT FROM OLD.reference THEN
                RAISE EXCEPTION 'Payment reference is immutable and cannot be modified (old: %, new: %).', OLD.reference, NEW.reference;
              END IF;
              IF TG_TABLE_NAME = 'cash_records' THEN
                IF (to_jsonb(OLD)->>'payment_type' = 'CashRefund') IS DISTINCT FROM (to_jsonb(NEW)->>'payment_type' = 'CashRefund') THEN
                  RAISE EXCEPTION 'Cannot change cash record payment_type between CashReceived and CashRefund after reference assignment (%).', OLD.reference;
                END IF;
              END IF;
              RETURN NEW;
            END $body$;

            CREATE FUNCTION payments.prevent_payment_reference_registry_change() RETURNS trigger LANGUAGE plpgsql AS $body$
            BEGIN
              IF NEW.kind IS DISTINCT FROM OLD.kind OR NEW.record_id IS DISTINCT FROM OLD.record_id OR NEW.code IS DISTINCT FROM OLD.code THEN
                RAISE EXCEPTION 'Payment reference registry entry is immutable (%).', OLD.code;
              END IF;
              RETURN NEW;
            END $body$;

            CREATE TRIGGER payment_reference_before_insert BEFORE INSERT ON payments.main_payment_logs FOR EACH ROW EXECUTE FUNCTION payments.assign_payment_reference();
            CREATE TRIGGER payment_reference_before_insert BEFORE INSERT ON payments.merchant_account_collection_drafts FOR EACH ROW EXECUTE FUNCTION payments.assign_payment_reference();
            CREATE TRIGGER payment_reference_before_insert BEFORE INSERT ON payments.installment_sub_logs FOR EACH ROW EXECUTE FUNCTION payments.assign_payment_reference();
            CREATE TRIGGER payment_reference_before_insert BEFORE INSERT ON payments.cash_records FOR EACH ROW EXECUTE FUNCTION payments.assign_payment_reference();
            CREATE TRIGGER payment_reference_before_insert BEFORE INSERT ON payments.financial_adjustments FOR EACH ROW EXECUTE FUNCTION payments.assign_payment_reference();

            CREATE TRIGGER payment_reference_immutable BEFORE UPDATE ON payments.main_payment_logs FOR EACH ROW EXECUTE FUNCTION payments.prevent_payment_reference_change();
            CREATE TRIGGER payment_reference_immutable BEFORE UPDATE ON payments.merchant_account_collection_drafts FOR EACH ROW EXECUTE FUNCTION payments.prevent_payment_reference_change();
            CREATE TRIGGER payment_reference_immutable BEFORE UPDATE ON payments.installment_sub_logs FOR EACH ROW EXECUTE FUNCTION payments.prevent_payment_reference_change();
            CREATE TRIGGER payment_reference_immutable BEFORE UPDATE ON payments.cash_records FOR EACH ROW EXECUTE FUNCTION payments.prevent_payment_reference_change();
            CREATE TRIGGER payment_reference_immutable BEFORE UPDATE ON payments.financial_adjustments FOR EACH ROW EXECUTE FUNCTION payments.prevent_payment_reference_change();
            CREATE TRIGGER payment_reference_registry_immutable BEFORE UPDATE ON payments.payment_references FOR EACH ROW EXECUTE FUNCTION payments.prevent_payment_reference_registry_change();

            ALTER TABLE payments.main_payment_logs ALTER COLUMN reference SET NOT NULL;
            ALTER TABLE payments.merchant_account_collection_drafts ALTER COLUMN reference SET NOT NULL;
            ALTER TABLE payments.installment_sub_logs ALTER COLUMN reference SET NOT NULL;
            ALTER TABLE payments.cash_records ALTER COLUMN reference SET NOT NULL;
            ALTER TABLE payments.financial_adjustments ALTER COLUMN reference SET NOT NULL;

            DO $$
            DECLARE
              table_total bigint;
              registry_total bigint;
              bad_count bigint;
            BEGIN
              SELECT count(*) INTO bad_count FROM (
                SELECT 1 FROM payments.main_payment_logs WHERE reference IS NULL OR reference !~ '^PAY-[0-9]{12}$'
                UNION ALL SELECT 1 FROM payments.merchant_account_collection_drafts WHERE reference IS NULL OR reference !~ '^COL-[0-9]{12}$'
                UNION ALL SELECT 1 FROM payments.installment_sub_logs WHERE reference IS NULL OR reference !~ '^SUB-[0-9]{12}$'
                UNION ALL SELECT 1 FROM payments.cash_records WHERE reference IS NULL OR (payment_type = 'CashRefund' AND reference !~ '^REF-[0-9]{12}$') OR (payment_type <> 'CashRefund' AND reference !~ '^CASH-[0-9]{12}$')
                UNION ALL SELECT 1 FROM payments.financial_adjustments WHERE reference IS NULL OR reference !~ '^ADJ-[0-9]{12}$'
              ) invalid_refs;
              IF bad_count > 0 THEN
                RAISE EXCEPTION 'Payment reference reconciliation failed: % invalid or null references found.', bad_count;
              END IF;

              SELECT
                (SELECT count(*) FROM payments.main_payment_logs) +
                (SELECT count(*) FROM payments.merchant_account_collection_drafts) +
                (SELECT count(*) FROM payments.installment_sub_logs) +
                (SELECT count(*) FROM payments.cash_records) +
                (SELECT count(*) FROM payments.financial_adjustments)
              INTO table_total;

              SELECT count(*) INTO registry_total FROM payments.payment_references;
              IF table_total <> registry_total THEN
                RAISE EXCEPTION 'Payment reference reconciliation failed: table_total (%) <> registry_total (%).', table_total, registry_total;
              END IF;

              SELECT count(*) INTO bad_count FROM (
                SELECT 1 FROM payments.main_payment_logs t LEFT JOIN payments.payment_references r ON r.kind = 'PAY' AND r.record_id = t.id AND r.code = t.reference WHERE r.code IS NULL
                UNION ALL SELECT 1 FROM payments.merchant_account_collection_drafts t LEFT JOIN payments.payment_references r ON r.kind = 'COL' AND r.record_id = t."Id" AND r.code = t.reference WHERE r.code IS NULL
                UNION ALL SELECT 1 FROM payments.installment_sub_logs t LEFT JOIN payments.payment_references r ON r.kind = 'SUB' AND r.record_id = t.id AND r.code = t.reference WHERE r.code IS NULL
                UNION ALL SELECT 1 FROM payments.cash_records t LEFT JOIN payments.payment_references r ON r.kind = CASE WHEN t.payment_type = 'CashRefund' THEN 'REF' ELSE 'CASH' END AND r.record_id = t.id AND r.code = t.reference WHERE r.code IS NULL
                UNION ALL SELECT 1 FROM payments.financial_adjustments t LEFT JOIN payments.payment_references r ON r.kind = 'ADJ' AND r.record_id = t.id AND r.code = t.reference WHERE r.code IS NULL
              ) mismatches;
              IF bad_count > 0 THEN
                RAISE EXCEPTION 'Payment reference reconciliation failed: % table-to-registry mismatches found.', bad_count;
              END IF;

              SELECT count(*) INTO bad_count
              FROM (
                SELECT kind, max(substring(code FROM '-([0-9]{12})$')::bigint) AS max_val
                FROM payments.payment_references
                GROUP BY kind
              ) r
              LEFT JOIN payments.payment_reference_counters c ON c.kind = r.kind
              WHERE c.next_value IS NULL OR c.next_value <= r.max_val;
              IF bad_count > 0 THEN
                RAISE EXCEPTION 'Payment reference reconciliation failed: % counter rows out of sync.', bad_count;
              END IF;
            END $$;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS payment_reference_registry_immutable ON payments.payment_references;
            DROP TRIGGER IF EXISTS payment_reference_immutable ON payments.main_payment_logs;
            DROP TRIGGER IF EXISTS payment_reference_immutable ON payments.merchant_account_collection_drafts;
            DROP TRIGGER IF EXISTS payment_reference_immutable ON payments.installment_sub_logs;
            DROP TRIGGER IF EXISTS payment_reference_immutable ON payments.cash_records;
            DROP TRIGGER IF EXISTS payment_reference_immutable ON payments.financial_adjustments;
            DROP TRIGGER IF EXISTS payment_reference_before_insert ON payments.main_payment_logs;
            DROP TRIGGER IF EXISTS payment_reference_before_insert ON payments.merchant_account_collection_drafts;
            DROP TRIGGER IF EXISTS payment_reference_before_insert ON payments.installment_sub_logs;
            DROP TRIGGER IF EXISTS payment_reference_before_insert ON payments.cash_records;
            DROP TRIGGER IF EXISTS payment_reference_before_insert ON payments.financial_adjustments;
            DROP FUNCTION IF EXISTS payments.prevent_payment_reference_registry_change();
            DROP FUNCTION IF EXISTS payments.prevent_payment_reference_change();
            DROP FUNCTION IF EXISTS payments.assign_payment_reference();
            DROP FUNCTION IF EXISTS payments.document_record_code(text, uuid);
            ALTER TABLE payments.main_payment_logs DROP COLUMN IF EXISTS reference;
            ALTER TABLE payments.merchant_account_collection_drafts DROP COLUMN IF EXISTS reference;
            ALTER TABLE payments.installment_sub_logs DROP COLUMN IF EXISTS reference;
            ALTER TABLE payments.cash_records DROP COLUMN IF EXISTS reference;
            ALTER TABLE payments.financial_adjustments DROP COLUMN IF EXISTS reference;
            DROP TABLE IF EXISTS payments.payment_reference_aliases;
            DROP TABLE IF EXISTS payments.payment_references;
            DROP TABLE IF EXISTS payments.payment_reference_counters;
            """);
    }
}
