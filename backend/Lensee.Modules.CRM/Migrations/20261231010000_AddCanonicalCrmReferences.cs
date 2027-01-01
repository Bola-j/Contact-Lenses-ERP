using Lensee.Modules.CRM.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Lensee.Modules.CRM.Migrations;

[DbContext(typeof(CrmDbContext))]
[Migration("20261231010000_AddCanonicalCrmReferences")]
public sealed class AddCanonicalCrmReferences : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE IF NOT EXISTS crm.crm_reference_counters (
                kind varchar(8) PRIMARY KEY,
                next_value bigint NOT NULL CHECK (next_value BETWEEN 1 AND 1000000000000)
            );

            ALTER TABLE crm.merchants ADD COLUMN IF NOT EXISTS reference varchar(24);
            ALTER TABLE crm.representatives ADD COLUMN IF NOT EXISTS reference varchar(24);

            WITH numbered AS (
                SELECT id, row_number() OVER (ORDER BY created_at ASC, id ASC) AS seq
                FROM crm.merchants
                WHERE reference IS NULL OR trim(reference) = ''
            )
            UPDATE crm.merchants t
            SET reference = 'MER-' || lpad(numbered.seq::text, 12, '0')
            FROM numbered
            WHERE t.id = numbered.id;

            WITH numbered AS (
                SELECT id, row_number() OVER (ORDER BY id ASC) AS seq
                FROM crm.representatives
                WHERE reference IS NULL OR trim(reference) = ''
            )
            UPDATE crm.representatives t
            SET reference = 'REP-' || lpad(numbered.seq::text, 12, '0')
            FROM numbered
            WHERE t.id = numbered.id;

            INSERT INTO crm.crm_reference_counters(kind, next_value)
            VALUES (
                'MER',
                COALESCE((SELECT max(substring(reference FROM '-([0-9]{12})$')::bigint) FROM crm.merchants WHERE reference ~ '^MER-[0-9]{12}$'), 0) + 1
            )
            ON CONFLICT (kind) DO UPDATE SET next_value = GREATEST(crm.crm_reference_counters.next_value, EXCLUDED.next_value);

            INSERT INTO crm.crm_reference_counters(kind, next_value)
            VALUES (
                'REP',
                COALESCE((SELECT max(substring(reference FROM '-([0-9]{12})$')::bigint) FROM crm.representatives WHERE reference ~ '^REP-[0-9]{12}$'), 0) + 1
            )
            ON CONFLICT (kind) DO UPDATE SET next_value = GREATEST(crm.crm_reference_counters.next_value, EXCLUDED.next_value);

            CREATE UNIQUE INDEX IF NOT EXISTS ux_merchants_reference ON crm.merchants(reference);
            CREATE UNIQUE INDEX IF NOT EXISTS ux_representatives_reference ON crm.representatives(reference);

            CREATE OR REPLACE FUNCTION crm.assign_crm_reference() RETURNS trigger LANGUAGE plpgsql AS $body$
            DECLARE
                kind_value text;
                serial_value bigint;
            BEGIN
                kind_value := CASE TG_TABLE_NAME
                    WHEN 'merchants' THEN 'MER'
                    WHEN 'representatives' THEN 'REP'
                END;
                IF NEW.reference IS NULL OR trim(NEW.reference) = '' THEN
                    INSERT INTO crm.crm_reference_counters(kind, next_value) VALUES (kind_value, 2)
                    ON CONFLICT (kind) DO UPDATE SET next_value = crm.crm_reference_counters.next_value + 1
                    RETURNING next_value - 1 INTO serial_value;
                    NEW.reference := kind_value || '-' || lpad(serial_value::text, 12, '0');
                END IF;
                RETURN NEW;
            END $body$;

            DROP TRIGGER IF EXISTS crm_reference_before_insert ON crm.merchants;
            CREATE TRIGGER crm_reference_before_insert BEFORE INSERT ON crm.merchants FOR EACH ROW EXECUTE FUNCTION crm.assign_crm_reference();

            DROP TRIGGER IF EXISTS crm_reference_before_insert ON crm.representatives;
            CREATE TRIGGER crm_reference_before_insert BEFORE INSERT ON crm.representatives FOR EACH ROW EXECUTE FUNCTION crm.assign_crm_reference();

            ALTER TABLE crm.merchants ALTER COLUMN reference SET NOT NULL;
            ALTER TABLE crm.representatives ALTER COLUMN reference SET NOT NULL;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS crm_reference_before_insert ON crm.merchants;
            DROP TRIGGER IF EXISTS crm_reference_before_insert ON crm.representatives;
            DROP FUNCTION IF EXISTS crm.assign_crm_reference();
            DROP INDEX IF EXISTS crm.ux_merchants_reference;
            DROP INDEX IF EXISTS crm.ux_representatives_reference;
            ALTER TABLE crm.merchants DROP COLUMN IF EXISTS reference;
            ALTER TABLE crm.representatives DROP COLUMN IF EXISTS reference;
            DROP TABLE IF EXISTS crm.crm_reference_counters;
            """);
    }
}
