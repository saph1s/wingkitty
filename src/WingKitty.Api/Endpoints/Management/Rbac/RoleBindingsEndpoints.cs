using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Rbac;

public sealed class RoleBindingsEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/rbac")
            .WithTags("RBAC");

        group.MapGet("/bindings", ListBindingsAsync)
            .WithName("ListRoleBindings")
            .Produces<IReadOnlyList<RoleBindingDto>>(StatusCodes.Status200OK);

        group.MapPost("/bindings", CreateBindingAsync)
            .WithName("CreateRoleBinding")
            .Produces<RoleBindingDto>(StatusCodes.Status201Created);

        group.MapDelete("/bindings/{bindingId:guid}", DeleteBindingAsync)
            .WithName("DeleteRoleBinding")
            .Produces(StatusCodes.Status204NoContent);

        group.MapGet("/effective-permissions", InspectEffectivePermissionsAsync)
            .WithName("InspectEffectivePermissions")
            .Produces<EffectivePermissionsResult>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);
    }

    private static async Task<IResult> ListBindingsAsync(
        HttpContext httpContext,
        IRbacService rbac,
        RoleBindingService bindingService,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemRolesManage, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await bindingService.ListBindingsAsync(ct));
    }

    private static async Task<IResult> CreateBindingAsync(
        CreateRoleBindingRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        RoleBindingService bindingService,
        CancellationToken ct)
    {
        var (actorId, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemRolesManage, ct);
        if (denied is not null)
            return denied;

        var created = await bindingService.CreateBindingAsync(
            actorId,
            new CreateRoleBindingCommand(
                request.RoleId,
                request.UserId,
                request.GroupId,
                request.ScopeType,
                request.FeedId,
                request.PackagePrefix),
            ct);
        return Results.Created($"/api/v1/rbac/bindings/{created.Id}", created);
    }

    private static async Task<IResult> DeleteBindingAsync(
        Guid bindingId,
        HttpContext httpContext,
        IRbacService rbac,
        RoleBindingService bindingService,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemRolesManage, ct);
        if (denied is not null)
            return denied;

        await bindingService.DeleteBindingAsync(bindingId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> InspectEffectivePermissionsAsync(
        Guid userId,
        Guid? feedId,
        string? packageIdentifier,
        HttpContext httpContext,
        IRbacService rbac,
        CancellationToken ct)
    {
        var currentUserId = httpContext.User.GetUserId();
        if (!currentUserId.HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        if (currentUserId.Value != userId)
        {
            var canInspect =
                await rbac.HasPermissionAsync(currentUserId.Value, Permissions.SystemRolesManage, null, null, ct) ||
                await rbac.HasPermissionAsync(currentUserId.Value, Permissions.SystemUsersManage, null, null, ct);
            if (!canInspect)
            {
                return ApiErrorResults.Forbidden(
                    "Missing permission to inspect other users' permissions.",
                    httpContext);
            }
        }

        var result = await rbac.GetEffectivePermissionsAsync(userId, feedId, packageIdentifier, ct);
        return result is null
            ? ApiErrorResults.NotFound($"User '{userId}' was not found.", httpContext)
            : Results.Ok(result);
    }
}
