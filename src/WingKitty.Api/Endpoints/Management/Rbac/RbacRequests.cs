using System.ComponentModel.DataAnnotations;
using WingKitty.Core.Data.Enums;

namespace WingKitty.Api.Endpoints.Management.Rbac;

public sealed record UpsertRoleRequest(
    [property: Required, StringLength(128, MinimumLength = 2)]
    string Name,
    [property: StringLength(512)] string? Description,
    [property: Required, MinLength(1)] string[] Permissions);

public sealed record UpsertGroupRequest(
    [property: Required, StringLength(128, MinimumLength = 2)]
    string Name,
    [property: StringLength(512)] string? Description);

public sealed record AddGroupMemberRequest(
    [property: Required] Guid UserId);

public sealed record CreateLocalUserRequest(
    [property: Required, StringLength(128, MinimumLength = 3)]
    string Username,
    [property: Required, StringLength(256, MinimumLength = 10)]
    string Password,
    [property: EmailAddress, StringLength(256)]
    string? Email,
    [property: StringLength(256)] string? DisplayName);

public sealed record UpdateUserRequest(
    bool? IsActive,
    [property: EmailAddress, StringLength(256)]
    string? Email,
    [property: StringLength(256)] string? DisplayName,
    [property: StringLength(256, MinimumLength = 10)]
    string? NewPassword);

public sealed record CreateRoleBindingRequest(
    [property: Required] Guid RoleId,
    Guid? UserId,
    Guid? GroupId,
    RoleScopeType ScopeType,
    Guid? FeedId,
    [property: StringLength(128)] string? PackagePrefix);
