using WingKitty.Api.Infrastructure;
using WingKitty.Core.Features.Dashboard;
using WingKitty.Core.Features.Rbac;

namespace WingKitty.Api.Endpoints.Management;

public sealed class DashboardEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/dashboard/summary", GetSummaryAsync)
            .WithTags("Dashboard")
            .WithName("GetDashboardSummary")
            .Produces<DashboardSummaryDto>(StatusCodes.Status200OK);
    }

    private static async Task<IResult> GetSummaryAsync(
        HttpContext httpContext,
        IRbacService rbac,
        DashboardService dashboardService,
        CancellationToken ct)
    {
        var userId = httpContext.User.GetUserId();
        var readableFeeds = await rbac.GetReadableFeedIdsAsync(userId, ct);
        return Results.Ok(await dashboardService.GetSummaryAsync(readableFeeds, ct));
    }
}
