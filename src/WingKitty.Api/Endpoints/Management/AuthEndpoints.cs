using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Options;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Auth;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Options;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management;

public sealed record AuthMeResponse(
    bool Authenticated,
    bool SetupRequired,
    bool OidcEnabled,
    Guid? UserId,
    string? Username,
    string? Email,
    string? DisplayName,
    string? IdentitySource,
    IReadOnlyList<string> Groups,
    IReadOnlyList<string> GlobalPermissions,
    bool CanBrowseUpstream = false);

public sealed record LocalLoginRequest(
    [property: Required, StringLength(128, MinimumLength = 1)]
    string Username,
    [property: Required, StringLength(256, MinimumLength = 1)]
    string Password);

public sealed record InitialSetupRequest(
    [property: Required, StringLength(128, MinimumLength = 3)]
    string Username,
    [property: Required, StringLength(256, MinimumLength = 10)]
    string Password,
    [property: EmailAddress, StringLength(256)]
    string? Email,
    [property: StringLength(256)] string? DisplayName);

public sealed class AuthEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/auth")
            .WithTags("Auth");

        group.MapGet("/me", GetCurrentSessionAsync)
            .WithName("GetCurrentSession")
            .Produces<AuthMeResponse>(StatusCodes.Status200OK);

        group.MapPost("/setup", InitialSetupAsync)
            .WithName("InitialAdminSetup")
            .RequireRateLimiting("auth")
            .Produces<AuthMeResponse>(StatusCodes.Status201Created)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status409Conflict);

        group.MapPost("/login", LocalLoginAsync)
            .WithName("LocalLogin")
            .RequireRateLimiting("auth")
            .Produces<AuthMeResponse>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized);

        group.MapPost("/logout", (Delegate)LogoutAsync)
            .WithName("Logout")
            .Produces(StatusCodes.Status204NoContent);

        group.MapGet("/oidc/login", ChallengeOidc)
            .WithName("OidcLogin")
            .Produces(StatusCodes.Status302Found)
            .Produces<ApiErrorResponse>(StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> GetCurrentSessionAsync(
        HttpContext httpContext,
        AuthService authService,
        IRbacService rbac,
        IOptions<WingKittyOptions> options,
        CancellationToken cancellationToken)
    {
        var oidcEnabled = IsOidcConfigured(options.Value);
        var userId = httpContext.User.GetUserId();

        if (!userId.HasValue)
        {
            var hasUsers = await authService.HasAnyUsersAsync(cancellationToken);
            return Results.Ok(new AuthMeResponse(
                Authenticated: false,
                SetupRequired: !hasUsers,
                OidcEnabled: oidcEnabled,
                UserId: null,
                Username: null,
                Email: null,
                DisplayName: null,
                IdentitySource: null,
                Groups: [],
                GlobalPermissions: []));
        }

        var effective = await rbac.GetEffectivePermissionsAsync(userId.Value, null, null, cancellationToken);
        var profile = effective is { IsActive: true }
            ? await authService.GetUserProfileAsync(userId.Value, cancellationToken)
            : null;
        if (effective is not { IsActive: true } || profile is null)
        {
            await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            var hasUsers = await authService.HasAnyUsersAsync(cancellationToken);
            return Results.Ok(new AuthMeResponse(
                false, !hasUsers, oidcEnabled, null, null, null, null, null, [], []));
        }

        var canBrowseUpstream = await CanBrowseUpstreamAsync(
            userId.Value, effective.EffectivePermissions, rbac, cancellationToken);

        return Results.Ok(new AuthMeResponse(
            Authenticated: true,
            SetupRequired: false,
            OidcEnabled: oidcEnabled,
            UserId: effective.UserId,
            Username: profile.Username,
            Email: profile.Email,
            DisplayName: profile.DisplayName ?? profile.Username,
            IdentitySource: profile.IdentitySource.ToString(),
            Groups: effective.Groups,
            GlobalPermissions: effective.EffectivePermissions,
            CanBrowseUpstream: canBrowseUpstream));
    }

    private static async Task<IResult> InitialSetupAsync(
        InitialSetupRequest request,
        HttpContext httpContext,
        AuthService authService,
        IRbacService rbac,
        IOptions<WingKittyOptions> options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var user = await authService.InitialSetupAdminAsync(
            request.Username,
            request.Password,
            request.Email,
            request.DisplayName,
            cancellationToken);

        await SignInCookieAsync(httpContext, user, options.Value, timeProvider);
        var effective = await rbac.GetEffectivePermissionsAsync(user.Id, null, null, cancellationToken);
        var perms = effective?.EffectivePermissions ?? [];
        var canBrowseUpstream = await CanBrowseUpstreamAsync(user.Id, perms, rbac, cancellationToken);

        var response = new AuthMeResponse(
            Authenticated: true,
            SetupRequired: false,
            OidcEnabled: IsOidcConfigured(options.Value),
            UserId: user.Id,
            Username: user.Username,
            Email: user.Email,
            DisplayName: user.DisplayName,
            IdentitySource: user.IdentitySource.ToString(),
            Groups: effective?.Groups ?? [],
            GlobalPermissions: perms,
            CanBrowseUpstream: canBrowseUpstream);

        return Results.Created("/api/v1/auth/me", response);
    }

    private static async Task<IResult> LocalLoginAsync(
        LocalLoginRequest request,
        HttpContext httpContext,
        AuthService authService,
        IRbacService rbac,
        IOptions<WingKittyOptions> options,
        TimeProvider timeProvider,
        CancellationToken cancellationToken)
    {
        var user = await authService.AuthenticateLocalAsync(request.Username, request.Password, cancellationToken);
        if (user is null)
        {
            return ApiErrorResults.Unauthorized(
                "Invalid username or password, or account is deactivated.",
                httpContext);
        }

        await SignInCookieAsync(httpContext, user, options.Value, timeProvider);
        var effective = await rbac.GetEffectivePermissionsAsync(user.Id, null, null, cancellationToken);
        var perms = effective?.EffectivePermissions ?? [];
        var canBrowseUpstream = await CanBrowseUpstreamAsync(user.Id, perms, rbac, cancellationToken);

        return Results.Ok(new AuthMeResponse(
            Authenticated: true,
            SetupRequired: false,
            OidcEnabled: IsOidcConfigured(options.Value),
            UserId: user.Id,
            Username: user.Username,
            Email: user.Email,
            DisplayName: user.DisplayName,
            IdentitySource: user.IdentitySource.ToString(),
            Groups: effective?.Groups ?? [],
            GlobalPermissions: perms,
            CanBrowseUpstream: canBrowseUpstream));
    }

    private static async Task<IResult> LogoutAsync(HttpContext httpContext)
    {
        await httpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.NoContent();
    }

    private static IResult ChallengeOidc(
        string? returnUrl,
        HttpContext httpContext,
        IOptions<WingKittyOptions> options)
    {
        if (!IsOidcConfigured(options.Value))
            return ApiErrorResults.BadRequest("OIDC authentication is not enabled on this server.", httpContext);

        var safeReturn = IsSafeLocalReturnUrl(returnUrl) ? returnUrl! : "/";

        return Results.Challenge(
            new AuthenticationProperties { RedirectUri = safeReturn },
            [OpenIdConnectDefaults.AuthenticationScheme]);
    }

    private static bool IsSafeLocalReturnUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url[0] != '/')
            return false;

        if (url.Length > 1 && url[1] is '/' or '\\')
            return false;

        return !url.Any(char.IsControl);
    }

    private static async Task SignInCookieAsync(
        HttpContext httpContext,
        AuthenticatedUser user,
        WingKittyOptions options,
        TimeProvider timeProvider)
    {
        var principal = AuthClaims.CreatePrincipal(user);
        var hours = Math.Clamp(options.Auth.SessionCookieExpireHours, 1, 720);

        await httpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            principal,
            new AuthenticationProperties
            {
                IsPersistent = true,
                AllowRefresh = true,
                ExpiresUtc = timeProvider.GetUtcNow().AddHours(hours),
            });
    }

    private static bool IsOidcConfigured(WingKittyOptions options) =>
        options.Auth.Oidc.Enabled &&
        !string.IsNullOrWhiteSpace(options.Auth.Oidc.Authority) &&
        !string.IsNullOrWhiteSpace(options.Auth.Oidc.ClientId);

    private static async Task<bool> CanBrowseUpstreamAsync(
        Guid userId,
        IReadOnlyList<string> globalPermissions,
        IRbacService rbac,
        CancellationToken ct) =>
        globalPermissions.Contains(Permissions.SystemSettingsManage, StringComparer.Ordinal) ||
        globalPermissions.Contains(Permissions.SystemFeedsCreate, StringComparer.Ordinal) ||
        await rbac.HasPermissionAnywhereAsync(userId, Permissions.MirrorImport, ct);
}
