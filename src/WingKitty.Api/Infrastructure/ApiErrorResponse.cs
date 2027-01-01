using System.Security.Claims;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using WingKitty.Core.Features.Auth;
using WingKitty.Core.Features.Upstream;
using WingKitty.Core.Storage;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;
using WingKitty.Protocol.Yaml;

namespace WingKitty.Api.Infrastructure;

public sealed record ApiErrorResponse(
    string Code,
    string Message,
    IReadOnlyDictionary<string, string[]>? Errors = null,
    string? TraceId = null);

public static class ApiErrorResults
{
    public static IResult BadRequest(string message, HttpContext? ctx = null,
        IReadOnlyDictionary<string, string[]>? errors = null) =>
        Results.Json(
            new ApiErrorResponse("bad_request", message, errors, ctx?.TraceIdentifier),
            statusCode: StatusCodes.Status400BadRequest);

    public static IResult Unauthorized(string message = "Authentication is required.", HttpContext? ctx = null) =>
        Results.Json(
            new ApiErrorResponse("unauthorized", message, null, ctx?.TraceIdentifier),
            statusCode: StatusCodes.Status401Unauthorized);

    public static IResult Forbidden(string message = "You do not have permission to perform this action.",
        HttpContext? ctx = null) =>
        Results.Json(
            new ApiErrorResponse("forbidden", message, null, ctx?.TraceIdentifier),
            statusCode: StatusCodes.Status403Forbidden);

    public static IResult NotFound(string message, HttpContext? ctx = null) =>
        Results.Json(
            new ApiErrorResponse("not_found", message, null, ctx?.TraceIdentifier),
            statusCode: StatusCodes.Status404NotFound);

    public static IResult Conflict(string message, HttpContext? ctx = null) =>
        Results.Json(
            new ApiErrorResponse("conflict", message, null, ctx?.TraceIdentifier),
            statusCode: StatusCodes.Status409Conflict);
}

public static class AuthClaims
{
    public const string UserId = ClaimTypes.NameIdentifier;
    public const string Username = ClaimTypes.Name;
    public const string IdentitySource = "wk:identity_source";

    extension(ClaimsPrincipal principal)
    {
        public Guid? GetUserId()
        {
            if (principal.Identity?.IsAuthenticated != true)
                return null;

            var value = principal.FindFirstValue(UserId);
            return Guid.TryParse(value, out var id) ? id : null;
        }
    }

    public static ClaimsPrincipal CreatePrincipal(AuthenticatedUser user)
    {
        var claims = new List<Claim>
        {
            new(UserId, user.Id.ToString()),
            new(Username, user.Username),
            new(IdentitySource, user.IdentitySource.ToString()),
        };

        if (!string.IsNullOrWhiteSpace(user.Email))
            claims.Add(new Claim(ClaimTypes.Email, user.Email));

        if (!string.IsNullOrWhiteSpace(user.DisplayName))
            claims.Add(new Claim(ClaimTypes.GivenName, user.DisplayName));

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        return new ClaimsPrincipal(identity);
    }
}

/// <summary>
/// Translates domain exceptions into the consistent <see cref="ApiErrorResponse"/> shape on
/// Management API routes (<c>/api/v1/...</c>), while preserving strict <see cref="WinGetError"/>
/// wire formatting on WinGet REST routes (<c>/s/...</c>).
/// </summary>
public sealed partial class WingKittyExceptionHandler(ILogger<WingKittyExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext,
        Exception exception,
        CancellationToken cancellationToken)
    {
        var (statusCode, code, message) = exception switch
        {
            PayloadTooLargeException ex => (StatusCodes.Status413PayloadTooLarge, "chunk_too_large", ex.Message),
            UpstreamRequestException ex => (ex.StatusCode, "upstream_error", ex.Message),
            ManifestParseException ex => (StatusCodes.Status400BadRequest, "manifest_invalid", ex.Message),
            ArgumentException ex => (StatusCodes.Status400BadRequest, "validation_error", ex.Message),
            UnauthorizedAccessException ex => (StatusCodes.Status403Forbidden, "forbidden", ex.Message),
            KeyNotFoundException ex => (StatusCodes.Status404NotFound, "not_found", ex.Message),
            InvalidOperationException ex => (StatusCodes.Status409Conflict, "conflict", ex.Message),
            DbUpdateConcurrencyException =>
                (StatusCodes.Status409Conflict, "conflict",
                    "The resource was modified concurrently by another request. Refresh and try again."),
            DbUpdateException { InnerException: PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } } =>
                (StatusCodes.Status409Conflict, "conflict", "A conflicting resource with the same key already exists."),
            DbUpdateException
                {
                    InnerException: PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation }
                } =>
                (StatusCodes.Status409Conflict, "conflict", "Operation violates a resource reference constraint."),
            _ => (StatusCodes.Status500InternalServerError, "internal_error", "An unexpected server error occurred."),
        };

        if (statusCode >= 500)
            LogUnhandledError(logger, exception, httpContext.Request.Path);

        httpContext.Response.StatusCode = statusCode;

        if (httpContext.Request.Path.StartsWithSegments("/s", StringComparison.OrdinalIgnoreCase))
        {
            var negotiated = WinGetApiVersion.Negotiate(httpContext.Request.Headers["Version"].FirstOrDefault());
            httpContext.Response.Headers["Version"] = negotiated.ToString();
            httpContext.Response.ContentType = "application/json; charset=utf-8";
            IReadOnlyList<WinGetError> errors = [new WinGetError(statusCode, message)];
            var json = WinGetJsonSerializer.Serialize(errors);
            await httpContext.Response.WriteAsync(json, cancellationToken);
            return true;
        }

        await httpContext.Response.WriteAsJsonAsync(
            new ApiErrorResponse(code, message, null, httpContext.TraceIdentifier),
            cancellationToken);
        return true;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled exception processing request {Path}")]
    private static partial void LogUnhandledError(ILogger logger, Exception exception, PathString path);
}

/// <summary>
/// Converts ASP.NET Core Minimal API validation (<c>AddValidation()</c>) ProblemDetails
/// into WingKitty's uniform <see cref="ApiErrorResponse"/> envelope on Management API routes.
/// </summary>
public sealed class ManagementValidationProblemWriter : IProblemDetailsWriter
{
    public bool CanWrite(ProblemDetailsContext context) =>
        context.HttpContext.Request.Path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase);

    public async ValueTask WriteAsync(ProblemDetailsContext context)
    {
        var httpContext = context.HttpContext;
        var status = context.ProblemDetails.Status ?? httpContext.Response.StatusCode;
        if (status < 400)
            status = StatusCodes.Status400BadRequest;

        IReadOnlyDictionary<string, string[]>? fieldErrors = null;
        if (context.ProblemDetails is HttpValidationProblemDetails validation)
            fieldErrors = new Dictionary<string, string[]>(validation.Errors);

        var code = status switch
        {
            StatusCodes.Status400BadRequest => "validation_error",
            StatusCodes.Status401Unauthorized => "unauthorized",
            StatusCodes.Status403Forbidden => "forbidden",
            StatusCodes.Status404NotFound => "not_found",
            StatusCodes.Status409Conflict => "conflict",
            _ => "api_error",
        };

        var message = context.ProblemDetails.Detail ?? context.ProblemDetails.Title ?? "Request validation failed.";
        httpContext.Response.StatusCode = status;
        await httpContext.Response.WriteAsJsonAsync(
            new ApiErrorResponse(code, message, fieldErrors, httpContext.TraceIdentifier),
            httpContext.RequestAborted);
    }
}
