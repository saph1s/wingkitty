using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Rbac;

public sealed class UsersEndpoints : IEndpointModule
{
    private static readonly string[] ReadUserPermissions =
    [
        Permissions.SystemUsersManage,
        Permissions.SystemRolesManage,
        Permissions.SystemGroupsManage,
    ];

    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/rbac/users")
            .WithTags("RBAC");

        group.MapGet("/", ListUsersAsync)
            .WithName("ListUsers")
            .Produces<IReadOnlyList<UserDto>>(StatusCodes.Status200OK);

        group.MapPost("/", CreateUserAsync)
            .WithName("CreateLocalUser")
            .Produces<UserDto>(StatusCodes.Status201Created);

        group.MapPatch("/{userId:guid}", UpdateUserAsync)
            .WithName("UpdateUser")
            .Produces<UserDto>(StatusCodes.Status200OK);
    }

    private static async Task<IResult> ListUsersAsync(
        HttpContext httpContext,
        IRbacService rbac,
        UserService userService,
        CancellationToken ct)
    {
        var denied = await EndpointAuth.RequireAnyGlobalPermissionAsync(httpContext, rbac, ReadUserPermissions, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await userService.ListUsersAsync(ct));
    }

    private static async Task<IResult> CreateUserAsync(
        CreateLocalUserRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        UserService userService,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemUsersManage, ct);
        if (denied is not null)
            return denied;

        var created = await userService.CreateLocalUserAsync(
            request.Username, request.Password, request.Email, request.DisplayName, ct);
        return Results.Created($"/api/v1/rbac/users/{created.Id}", created);
    }

    private static async Task<IResult> UpdateUserAsync(
        Guid userId,
        UpdateUserRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        UserService userService,
        CancellationToken ct)
    {
        var (actorId, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemUsersManage, ct);
        if (denied is not null)
            return denied;

        var updated = await userService.UpdateUserAsync(
            actorId, userId, request.IsActive, request.Email, request.DisplayName, request.NewPassword, ct);
        return Results.Ok(updated);
    }
}
