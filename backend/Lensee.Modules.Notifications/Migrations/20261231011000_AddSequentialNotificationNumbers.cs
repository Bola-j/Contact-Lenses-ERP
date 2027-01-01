using Lensee.Modules.Notifications.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Lensee.Modules.Notifications.Migrations;

[DbContext(typeof(NotificationsDbContext))]
[Migration("20261231011000_AddSequentialNotificationNumbers")]
public partial class AddSequentialNotificationNumbers : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE IF NOT EXISTS notifications.notification_reference_counters (
                prefix character varying(10) NOT NULL PRIMARY KEY,
                next_value bigint NOT NULL
            );

            WITH ordered_notifications AS (
                SELECT id,
                       row_number() OVER (ORDER BY created_at, id) AS seq
                FROM notifications.notification_logs
                WHERE notification_number IS NULL
                   OR btrim(notification_number) = ''
                   OR notification_number ~ '^NOT-[0-9A-Fa-f]{32}$'
            )
            UPDATE notifications.notification_logs n
            SET notification_number = 'NTF-' || lpad(o.seq::text, 12, '0')
            FROM ordered_notifications o
            WHERE n.id = o.id;

            UPDATE notifications.notification_logs
            SET reference_code = NULL
            WHERE reference_code ~ '^[A-Z]+-[0-9A-Fa-f]{32}$';

            INSERT INTO notifications.notification_reference_counters (prefix, next_value)
            VALUES (
                'NTF',
                COALESCE((SELECT MAX(substring(notification_number from 5)::bigint) FROM notifications.notification_logs WHERE notification_number ~ '^NTF-[0-9]+$'), 0) + 1
            )
            ON CONFLICT (prefix) DO UPDATE
            SET next_value = GREATEST(notifications.notification_reference_counters.next_value, EXCLUDED.next_value);

            CREATE OR REPLACE FUNCTION notifications.assign_notification_number()
            RETURNS trigger
            LANGUAGE plpgsql
            AS $$
            DECLARE
                allocated bigint;
            BEGIN
                IF NEW.notification_number IS NULL OR btrim(NEW.notification_number) = '' OR NEW.notification_number ~ '^NOT-[0-9A-Fa-f]{32}$' THEN
                    INSERT INTO notifications.notification_reference_counters (prefix, next_value)
                    VALUES ('NTF', 2)
                    ON CONFLICT (prefix) DO UPDATE
                    SET next_value = notifications.notification_reference_counters.next_value + 1
                    RETURNING next_value - 1 INTO allocated;

                    NEW.notification_number := 'NTF-' || lpad(allocated::text, 12, '0');
                END IF;
                RETURN NEW;
            END;
            $$;

            DROP TRIGGER IF EXISTS trg_notification_logs_assign_number ON notifications.notification_logs;
            CREATE TRIGGER trg_notification_logs_assign_number
            BEFORE INSERT ON notifications.notification_logs
            FOR EACH ROW
            EXECUTE FUNCTION notifications.assign_notification_number();
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trg_notification_logs_assign_number ON notifications.notification_logs;
            DROP FUNCTION IF EXISTS notifications.assign_notification_number();
            DROP TABLE IF EXISTS notifications.notification_reference_counters;
            """);
    }
}
