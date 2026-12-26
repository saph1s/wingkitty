using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Rbac;

public sealed class RolesEndpoints : IEndpointModule
{
    private static readonly string[] ReadRolePermissions =
    [
        Permissions.SystemRolesManage,
        Permissions.SystemUsersManage,
        Permissions.SystemGroupsManage,
    ];

    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/rbac")
            .WithTags("RBAC");

        group.MapGet("/permissions", GetPermissions)
            .WithName("ListPermissions")
            .Produces<IReadOnlyList<PermissionCatalogItem>>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized);

        group.MapGet("/roles", ListRolesAsync)
            .WithName("ListRoles")
            .Produces<IReadOnlyList<RoleDto>>(StatusCodes.Status200OK);

        group.MapPost("/roles", CreateRoleAsync)
            .WithName("CreateRole")
            .Produces<RoleDto>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapPut("/roles/{roleId:guid}", UpdateRoleAsync)
            .WithName("UpdateRole")
            .Produces<RoleDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden)
            .Produces<ApiErrorResponse>(StatusCodes.Status404NotFound);

        group.MapDelete("/roles/{roleId:guid}", DeleteRoleAsync)
            .WithName("DeleteRole")
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);
    }

    private static IResult GetPermissions(HttpContext httpContext)
    {
        if (!httpContext.User.GetUserId().HasValue)
            return ApiErrorResults.Unauthorized(ctx: httpContext);

        return Results.Ok(PermissionCatalog.All);
    }

    private static async Task<IResult> ListRolesAsync(
        HttpContext httpContext,
        IRbacService rbac,
        RoleService roleService,
        CancellationToken ct)
    {
        var denied = await EndpointAuth.RequireAnyGlobalPermissionAsync(httpContext, rbac, ReadRolePermissions, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await roleService.ListRolesAsync(ct));
    }

    private static async Task<IResult> CreateRoleAsync(
        UpsertRoleRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        RoleService roleService,
        CancellationToken ct)
    {
        var (userId, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemRolesManage, ct);
        if (denied is not null)
            return denied;

        var created =
            await roleService.CreateRoleAsync(userId, request.Name, request.Description, request.Permissions, ct);
        return Results.Created($"/api/v1/rbac/roles/{created.Id}", created);
    }

    private static async Task<IResult> UpdateRoleAsync(
        Guid roleId,
        UpsertRoleRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        RoleService roleService,
        CancellationToken ct)
    {
        var (userId, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemRolesManage, ct);
        if (denied is not null)
            return denied;

        var updated = await roleService.UpdateRoleAsync(userId, roleId, request.Name, request.Description,
            request.Permissions, ct);
        return Results.Ok(updated);
    }

    private static async Task<IResult> DeleteRoleAsync(
        Guid roleId,
        HttpContext httpContext,
        IRbacService rbac,
        RoleService roleService,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemRolesManage, ct);
        if (denied is not null)
            return denied;

        await roleService.DeleteRoleAsync(roleId, ct);
        return Results.NoContent();
    }
}
