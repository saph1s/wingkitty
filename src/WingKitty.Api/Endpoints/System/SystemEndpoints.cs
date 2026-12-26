using System.Reflection;
using Microsoft.Extensions.Options;
using WingKitty.Core.Options;
using WingKitty.Core.Security;
using WingKitty.Protocol.Models;

namespace WingKitty.Api.Endpoints.System;

public sealed record SystemInfoResponse(
    string Name,
    string Version,
    bool AirGap,
    string StorageProvider,
    string DeliveryMode,
    bool PostQuantumSupported,
    string ActiveSigningAlgorithm,
    bool HasExternalKek,
    bool OidcEnabled,
    IReadOnlyList<string> SupportedWinGetApiVersions);

public sealed class SystemEndpoints : IEndpointModule
{
    public void MapEndpoints(IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/system")
            .WithTags("System");

        group.MapGet("/info", GetSystemInfo)
            .WithName("GetSystemInfo")
            .WithSummary("Returns runtime status, storage/delivery mode, and cryptography posture.")
            .Produces<SystemInfoResponse>(StatusCodes.Status200OK);
    }

    private static IResult GetSystemInfo(
        IOptions<WingKittyOptions> options,
        ISigningKeyProvider signingKeyProvider,
        IEnvelopeEncryptor encryptor)
    {
        var opt = options.Value;
        var version = typeof(SystemEndpoints).Assembly
                          .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                      ?? "0.1.0";

        var response = new SystemInfoResponse(
            Name: "WingKitty",
            Version: version,
            AirGap: opt.Network.AirGap,
            StorageProvider: opt.Storage.Provider.ToString(),
            DeliveryMode: opt.Storage.DeliveryMode.ToString(),
            PostQuantumSupported: signingKeyProvider.IsPostQuantumSupported,
            ActiveSigningAlgorithm: signingKeyProvider.ActiveAlgorithmName,
            HasExternalKek: encryptor.HasExternalKek,
            OidcEnabled: opt.Auth.Oidc.Enabled,
            SupportedWinGetApiVersions: WinGetApiVersion.SupportedVersionStrings);

        return Results.Ok(response);
    }
}
