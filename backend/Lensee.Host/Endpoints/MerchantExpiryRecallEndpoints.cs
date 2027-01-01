using Lensee.Host.Infrastructure;
using Lensee.SharedKernel.Abstractions;
using Microsoft.AspNetCore.Mvc;

namespace Lensee.Host.Endpoints;

public static class MerchantExpiryRecallEndpoints
{
    public static IEndpointRouteBuilder MapMerchantExpiryRecallEndpoints(this IEndpointRouteBuilder routes)
    {
        var recalls = routes.MapGroup("/api/v1/merchant-expiry-recalls").WithTags("Merchant expiry recalls");
        recalls.MapGet("/", ListAsync).RequireAuthorization("merchant-recalls.read");
        recalls.MapPost("/scan", ScanAsync).RequireAuthorization("merchant-recalls.manage");
        recalls.MapPost("/{id:guid}/return-draft", CreateReturnDraftAsync).RequireAuthorization("merchant-recalls.manage");
        recalls.MapPost("/{id:guid}/no-stock", RecordNoStockAsync).RequireAuthorization("merchant-recalls.manage");
        recalls.MapPost("/{id:guid}/no-stock/approve", ApproveNoStockAsync).RequireAuthorization("merchant-recalls.approve");

        var config = routes.MapGroup("/api/v1/alerts/config/merchant-expiry-recall").WithTags("Alerts");
        config.MapGet("/", GetConfigAsync).RequireAuthorization("merchant-recalls.read");
        config.MapPut("/", UpdateConfigAsync).RequireAuthorization("merchant-recalls.manage");
        return routes;
    }

    private static async Task<IResult> ListAsync(
        [FromQuery] string? status,
        [FromQuery] Guid? merchantId,
        MerchantExpiryRecallService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.ListAsync(status, merchantId, cancellationToken));

    private static async Task<IResult> ScanAsync(
        MerchantExpiryRecallService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.ScanAsync(cancellationToken));

    private static async Task<IResult> CreateReturnDraftAsync(
        Guid id,
        CreateMerchantRecallReturnDraftRequest request,
        MerchantExpiryRecallService service,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } actorId)
        {
            return Results.Unauthorized();
        }
        var isWarehouseClerk = string.Equals(currentUser.Role, Lensee.SharedKernel.Security.LenseeRoles.WarehouseClerk, StringComparison.Ordinal);
        if (isWarehouseClerk && (currentUser.LocationId is not { } assignedLocationId || assignedLocationId != request.ReceivingLocationId))
        {
            return Results.Forbid();
        }

        var result = await service.CreateReturnDraftAsync(id, request, actorId, currentUser.LocationId, isWarehouseClerk, cancellationToken);
        return ToResult(result, value => Results.Created($"/api/v1/operations/{value.OperationId}", value));
    }

    private static async Task<IResult> RecordNoStockAsync(
        Guid id,
        MerchantRecallNoStockRequest request,
        MerchantExpiryRecallService service,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } actorId)
        {
            return Results.Unauthorized();
        }

        var result = await service.RecordNoStockAsync(id, request.Note, actorId,
            string.Equals(currentUser.Role, Lensee.SharedKernel.Security.LenseeRoles.WarehouseClerk, StringComparison.Ordinal), cancellationToken);
        return ToResult(result, Results.Ok);
    }

    private static async Task<IResult> ApproveNoStockAsync(
        Guid id,
        MerchantExpiryRecallService service,
        ICurrentUser currentUser,
        CancellationToken cancellationToken)
    {
        if (currentUser.UserId is not { } actorId) return Results.Unauthorized();
        var result = await service.ApproveNoStockAsync(id, actorId, cancellationToken);
        return ToResult(result, Results.Ok);
    }

    private static async Task<IResult> GetConfigAsync(
        MerchantExpiryRecallService service,
        CancellationToken cancellationToken) =>
        Results.Ok(await service.GetConfigAsync(cancellationToken));

    private static async Task<IResult> UpdateConfigAsync(
        MerchantExpiryRecallConfigRequest request,
        MerchantExpiryRecallService service,
        IAuditLogWriter auditLogWriter,
        CancellationToken cancellationToken)
    {
        try
        {
            var before = await service.GetConfigAsync(cancellationToken);
            var after = await service.UpdateConfigAsync(
                request.ThresholdValue,
                request.ThresholdUnit,
                request.IsActive,
                cancellationToken);
            await auditLogWriter.WriteAsync("SystemSetting", Guid.Empty, "Updated", new
            {
                Summary = "Updated merchant expiry recall settings.",
                RecordName = "Merchant expiry recall settings",
                Changes = new[]
                {
                    new { Field = "Threshold Value", Before = (string?)before.ThresholdValue.ToString(), After = (string?)after.ThresholdValue.ToString() },
                    new { Field = "Threshold Unit", Before = (string?)before.ThresholdUnit, After = (string?)after.ThresholdUnit },
                    new { Field = "Is Active", Before = (string?)before.IsActive.ToString(), After = (string?)after.IsActive.ToString() }
                }
            }, cancellationToken: cancellationToken);
            return Results.Ok(after);
        }
        catch (ArgumentException)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["thresholdValue"] = ["The recall threshold is not valid."] });
        }
    }

    private static IResult ToResult<T>(MerchantRecallCommandResult<T> result, Func<T, IResult> success)
    {
        if (result.NotFound)
        {
            return Results.NotFound();
        }
        if (result.Errors.Count > 0)
        {
            return Results.ValidationProblem(result.Errors.ToDictionary(pair => pair.Key, pair => pair.Value));
        }
        return success(result.Value!);
    }
}

public sealed record MerchantRecallLineRequest(Guid SkuId, int Quantity, string? EntryMode = null);
public sealed record CreateMerchantRecallReturnDraftRequest(Guid ReceivingLocationId, IReadOnlyList<MerchantRecallLineRequest>? Lines, IReadOnlyList<MerchantRecallLineRequest>? ReplacementLines, string? Mode, string? Notes);
public sealed record MerchantRecallNoStockRequest(string? Note);
public sealed record MerchantExpiryRecallConfigRequest(int ThresholdValue, string? ThresholdUnit, bool IsActive);
