using Microsoft.AspNetCore.Mvc;
using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Audit;
using WingKitty.Core.Features.Rbac;
using WingKitty.Core.Security;

namespace WingKitty.Api.Endpoints.Management.Audit;

public sealed record AuditEventQueryParameters(
    [property: FromQuery(Name = "action")] string? Action = null,
    [property: FromQuery(Name = "resourceType")]
    string? ResourceType = null,
    [property: FromQuery(Name = "actor")] string? Actor = null,
    [property: FromQuery(Name = "from")] DateTimeOffset? From = null,
    [property: FromQuery(Name = "to")] DateTimeOffset? To = null,
    [property: FromQuery(Name = "page")] int Page = 1,
    [property: FromQuery(Name = "pageSize")]
    int PageSize = 50);

public sealed record AuditExportQueryParameters(
    [property: FromQuery(Name = "format")] string? Format = null,
    [property: FromQuery(Name = "action")] string? Action = null,
    [property: FromQuery(Name = "resourceType")]
    string? ResourceType = null,
    [property: FromQuery(Name = "actor")] string? Actor = null,
    [property: FromQuery(Name = "from")] DateTimeOffset? From = null,
    [property: FromQuery(Name = "to")] DateTimeOffset? To = null);

public sealed class AuditEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/audit")
            .WithTags("Audit");

        group.MapGet("/events", QueryEventsAsync)
            .WithName("QueryAuditEvents")
            .Produces<AuditEventPageDto>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapGet("/checkpoints", ListCheckpointsAsync)
            .WithName("ListAuditCheckpoints")
            .Produces<IReadOnlyList<AuditCheckpointDto>>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapPost("/checkpoints", CreateCheckpointAsync)
            .WithName("CreateAuditCheckpoint")
            .Produces<AuditCheckpointDto>(StatusCodes.Status201Created)
            .Produces(StatusCodes.Status204NoContent)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapPost("/verify", VerifyChainAsync)
            .WithName("VerifyAuditChain")
            .Produces<AuditChainVerificationResult>(StatusCodes.Status200OK)
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);

        group.MapGet("/export", ExportAsync)
            .WithName("ExportAuditLog")
            .Produces(StatusCodes.Status200OK, contentType: "application/x-ndjson")
            .Produces<ApiErrorResponse>(StatusCodes.Status401Unauthorized)
            .Produces<ApiErrorResponse>(StatusCodes.Status403Forbidden);
    }

    private static async Task<IResult> QueryEventsAsync(
        [AsParameters] AuditEventQueryParameters query,
        HttpContext httpContext,
        IRbacService rbac,
        AuditService audit,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemAuditRead, ct);
        if (denied is not null)
            return denied;

        var result = await audit.QueryEventsAsync(
            new AuditEventQuery(
                query.Action, query.ResourceType, query.Actor, query.From, query.To, query.Page, query.PageSize),
            ct);
        return Results.Ok(result);
    }

    private static async Task<IResult> ListCheckpointsAsync(
        int? limit,
        HttpContext httpContext,
        IRbacService rbac,
        AuditService audit,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemAuditRead, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await audit.ListCheckpointsAsync(limit ?? 50, ct));
    }

    private static async Task<IResult> CreateCheckpointAsync(
        HttpContext httpContext,
        IRbacService rbac,
        AuditService audit,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemSettingsManage, ct);
        if (denied is not null)
            return denied;

        var checkpoint = await audit.CreateCheckpointAsync(ct);
        return checkpoint is null
            ? Results.NoContent()
            : Results.Created("/api/v1/audit/checkpoints", checkpoint);
    }

    private static async Task<IResult> VerifyChainAsync(
        HttpContext httpContext,
        IRbacService rbac,
        AuditService audit,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemAuditRead, ct);
        if (denied is not null)
            return denied;

        return Results.Ok(await audit.VerifyChainAsync(ct));
    }

    private static async Task<IResult> ExportAsync(
        [AsParameters] AuditExportQueryParameters query,
        HttpContext httpContext,
        IRbacService rbac,
        AuditService audit,
        CancellationToken ct)
    {
        var (_, denied) = await EndpointAuth.RequireGlobalPermissionAsync(
            httpContext, rbac, Permissions.SystemAuditRead, ct);
        if (denied is not null)
            return denied;

        var auditQuery = new AuditEventQuery(
            query.Action, query.ResourceType, query.Actor, query.From, query.To, 1, 5_000);

        if (string.Equals(query.Format, "syslog", StringComparison.OrdinalIgnoreCase))
        {
            var syslog = await audit.ExportSyslogAsync(auditQuery, ct);
            httpContext.Response.Headers.ContentDisposition = "attachment; filename=\"wingkitty-audit.syslog.log\"";
            return Results.Text(syslog, "text/plain; charset=utf-8");
        }

        var jsonl = await audit.ExportJsonLinesAsync(auditQuery, ct);
        httpContext.Response.Headers.ContentDisposition = "attachment; filename=\"wingkitty-audit.jsonl\"";
        return Results.Text(jsonl, "application/x-ndjson; charset=utf-8");
    }
}
