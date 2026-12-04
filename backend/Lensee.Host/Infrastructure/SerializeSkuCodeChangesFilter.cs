using Lensee.Modules.Catalog.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Lensee.Host.Infrastructure;

/// <summary>
/// Serializes catalog mutations that can change generated SKU codes.
/// </summary>
public sealed class SerializeSkuCodeChangesFilter(CatalogDbContext dbContext) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (!dbContext.Database.IsNpgsql()) return await next(context);

        var cancellationToken = context.HttpContext.RequestAborted;
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);
        await dbContext.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(734905213)", cancellationToken);
        var result = await next(context);
        await transaction.CommitAsync(cancellationToken);
        return result;
    }
}
