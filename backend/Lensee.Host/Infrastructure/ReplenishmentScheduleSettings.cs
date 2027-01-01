using Lensee.SharedKernel.Data;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Host.Infrastructure;

internal static class ReplenishmentScheduleSettings
{
    private const string SettingKey = "inventory.automatic-replenishment-drafts";

    public static async Task<bool> IsEnabledAsync(SharedDbContext db, CancellationToken cancellationToken)
    {
        var value = await db.SystemSettings.AsNoTracking()
            .Where(setting => setting.Key == SettingKey)
            .Select(setting => setting.Value)
            .SingleOrDefaultAsync(cancellationToken);
        return value is null || string.Equals(value, "true", StringComparison.Ordinal);
    }

    public static Task SetEnabledAsync(SharedDbContext db, bool enabled, DateTime now, CancellationToken cancellationToken) =>
        SharedDbTransaction.ExecuteAsync(db, async () =>
        {
            if (db.Database.IsRelational())
            {
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"select pg_advisory_xact_lock(hashtextextended({SettingKey}, 0))", cancellationToken);
            }

            var setting = await db.SystemSettings.SingleOrDefaultAsync(value => value.Key == SettingKey, cancellationToken);
            if (setting is null)
            {
                setting = new SystemSetting { Key = SettingKey, Description = "Create scheduled daily replenishment drafts." };
                db.SystemSettings.Add(setting);
            }

            setting.Value = enabled ? "true" : "false";
            setting.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
        }, cancellationToken);
}
