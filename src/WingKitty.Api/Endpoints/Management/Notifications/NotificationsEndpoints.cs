using System.ComponentModel.DataAnnotations;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Notifications;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Notifications;

public sealed record NotificationProvidersResponse(
    IReadOnlyList<NotificationProviderDescriptor> Providers,
    IReadOnlyList<string> EventTypes);

public sealed record SaveNotificationRuleRequest(
    [property: Required, StringLength(128, MinimumLength = 2)]
    string Name,
    [property: Required, StringLength(64, MinimumLength = 2)]
    string Provider,
    [property: Required, MaxLength(32)] Dictionary<string, string> Config,
    [property: MaxLength(32)] string[]? SubscribedEvents = null,
    Guid? FeedId = null,
    bool Enabled = true);

public sealed class NotificationsEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/notifications")
            .WithTags("Notifications");

        group.MapGet("/providers", GetProvidersAsync)
            .WithName("ListNotificationProviders")
            .Produces<NotificationProvidersResponse>(StatusCodes.Status200OK);

        group.MapGet("/rules", ListRulesAsync)
            .WithName("ListNotificationRules")
            .Produces<IReadOnlyList<NotificationRuleDto>>(StatusCodes.Status200OK);

        group.MapPost("/rules", CreateRuleAsync)
            .WithName("CreateNotificationRule")
            .Produces<NotificationRuleDto>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest);

        group.MapPut("/rules/{ruleId:guid}", UpdateRuleAsync)
            .WithName("UpdateNotificationRule")
            .Produces<NotificationRuleDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapDelete("/rules/{ruleId:guid}", DeleteRuleAsync)
            .WithName("DeleteNotificationRule")
            .Produces(StatusCodes.Status204NoContent);

        group.MapPost("/rules/{ruleId:guid}/test", TestRuleAsync)
            .WithName("TestNotificationRule")
            .Produces<NotificationDeliveryDto>(StatusCodes.Status200OK);

        group.MapGet("/rules/{ruleId:guid}/deliveries", GetDeliveriesAsync)
            .WithName("ListNotificationDeliveries")
            .Produces<IReadOnlyList<NotificationDeliveryDto>>(StatusCodes.Status200OK);
    }

    private static async Task<IResult> GetProvidersAsync(
        HttpContext httpContext,
        IRbacService rbac,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemWebhooksManage, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(new NotificationProvidersResponse(
            NotificationRuleService.GetProviders(),
            NotificationEventTypes.All));
    }

    private static async Task<IResult> ListRulesAsync(
        HttpContext httpContext,
        IRbacService rbac,
        NotificationRuleService service,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemWebhooksManage, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await service.ListRulesAsync(ct));
    }

    private static async Task<IResult> CreateRuleAsync(
        SaveNotificationRuleRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        NotificationRuleService service,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemWebhooksManage, ct);
        if (denied is not null)
            return denied;

        var created = await service.CreateRuleAsync(
            new SaveNotificationRuleCommand(
                request.Name,
                request.Provider,
                request.Config,
                request.SubscribedEvents ?? ["*"],
                request.FeedId,
                request.Enabled),
            ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "notification.rule_created",
            "NotificationRule",
            created.Id.ToString("D"),
            new { created.Name, created.Provider, created.Enabled },
            ct: ct);

        return Results.Created("/api/v1/notifications/rules", created);
    }

    private static async Task<IResult> UpdateRuleAsync(
        Guid ruleId,
        SaveNotificationRuleRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        NotificationRuleService service,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemWebhooksManage, ct);
        if (denied is not null)
            return denied;

        var updated = await service.UpdateRuleAsync(
            ruleId,
            new SaveNotificationRuleCommand(
                request.Name,
                request.Provider,
                request.Config,
                request.SubscribedEvents ?? ["*"],
                request.FeedId,
                request.Enabled),
            ct);

        await EndpointAuth.RecordAuditAsync(
            httpContext,
            "notification.rule_updated",
            "NotificationRule",
            updated.Id.ToString("D"),
            new { updated.Name, updated.Provider, updated.Enabled },
            ct: ct);

        return Results.Ok(updated);
    }

    private static async Task<IResult> DeleteRuleAsync(
        Guid ruleId,
        HttpContext httpContext,
        IRbacService rbac,
        NotificationRuleService service,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemWebhooksManage, ct);
        if (denied is not null)
            return denied;

        await service.DeleteRuleAsync(ruleId, ct);
        await EndpointAuth.RecordAuditAsync(
            httpContext, "notification.rule_deleted", "NotificationRule", ruleId.ToString("D"), ct: ct);

        return Results.NoContent();
    }

    private static async Task<IResult> TestRuleAsync(
        Guid ruleId,
        HttpContext httpContext,
        IRbacService rbac,
        NotificationRuleService service,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemWebhooksManage, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await service.SendTestAsync(ruleId, ct));
    }

    private static async Task<IResult> GetDeliveriesAsync(
        Guid ruleId,
        int? limit,
        HttpContext httpContext,
        IRbacService rbac,
        NotificationRuleService service,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemWebhooksManage, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await service.GetDeliveriesAsync(ruleId, limit ?? 50, ct));
    }
}
