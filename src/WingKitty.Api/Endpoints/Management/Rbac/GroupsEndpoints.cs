using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Rbac;

public sealed class GroupsEndpoints : IEndpointModule
{
    private static readonly string[] ReadGroupPermissions =
    [
        Permissions.SystemGroupsManage,
        Permissions.SystemRolesManage,
        Permissions.SystemUsersManage,
    ];

    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/rbac/groups")
            .WithTags("RBAC");

        group.MapGet("/", ListGroupsAsync)
            .WithName("ListGroups")
            .Produces<IReadOnlyList<GroupDto>>(StatusCodes.Status200OK);

        group.MapPost("/", CreateGroupAsync)
            .WithName("CreateGroup")
            .Produces<GroupDto>(StatusCodes.Status201Created);

        group.MapPut("/{groupId:guid}", UpdateGroupAsync)
            .WithName("UpdateGroup")
            .Produces<GroupDto>(StatusCodes.Status200OK);

        group.MapDelete("/{groupId:guid}", DeleteGroupAsync)
            .WithName("DeleteGroup")
            .Produces(StatusCodes.Status204NoContent);

        group.MapPost("/{groupId:guid}/members", AddGroupMemberAsync)
            .WithName("AddGroupMember")
            .Produces(StatusCodes.Status204NoContent);

        group.MapDelete("/{groupId:guid}/members/{userId:guid}", RemoveGroupMemberAsync)
            .WithName("RemoveGroupMember")
            .Produces(StatusCodes.Status204NoContent);
    }

    private static async Task<IResult> ListGroupsAsync(
        HttpContext httpContext,
        IRbacService rbac,
        GroupService groupService,
        CancellationToken ct)
    {
        var denied = await EndpointAuth.RequireAnyGlobalPermissionAsync(httpContext, rbac, ReadGroupPermissions, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await groupService.ListGroupsAsync(ct));
    }

    private static async Task<IResult> CreateGroupAsync(
        UpsertGroupRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        GroupService groupService,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemGroupsManage, ct);
        if (denied is not null)
            return denied;

        var created = await groupService.CreateLocalGroupAsync(request.Name, request.Description, ct);
        return Results.Created($"/api/v1/rbac/groups/{created.Id}", created);
    }

    private static async Task<IResult> UpdateGroupAsync(
        Guid groupId,
        UpsertGroupRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        GroupService groupService,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemGroupsManage, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await groupService.UpdateLocalGroupAsync(groupId, request.Name, request.Description, ct));
    }

    private static async Task<IResult> DeleteGroupAsync(
        Guid groupId,
        HttpContext httpContext,
        IRbacService rbac,
        GroupService groupService,
        CancellationToken ct)
    {
        var (actorId, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemGroupsManage, ct);
        if (denied is not null)
            return denied;

        await groupService.DeleteGroupAsync(actorId, groupId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> AddGroupMemberAsync(
        Guid groupId,
        AddGroupMemberRequest request,
        HttpContext httpContext,
        IRbacService rbac,
        GroupService groupService,
        CancellationToken ct)
    {
        var (actorId, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemGroupsManage, ct);
        if (denied is not null)
            return denied;

        await groupService.AddLocalGroupMemberAsync(actorId, groupId, request.UserId, ct);
        return Results.NoContent();
    }

    private static async Task<IResult> RemoveGroupMemberAsync(
        Guid groupId,
        Guid userId,
        HttpContext httpContext,
        IRbacService rbac,
        GroupService groupService,
        CancellationToken ct)
    {
        var (actorId, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemGroupsManage, ct);
        if (denied is not null)
            return denied;

        await groupService.RemoveLocalGroupMemberAsync(actorId, groupId, userId, ct);
        return Results.NoContent();
    }
}
