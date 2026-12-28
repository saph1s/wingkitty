using System.Buffers.Text;
using System.Reflection;
using System.Security.Cryptography;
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

        app.MapGet("/.well-known/jwks.json", GetPublicSigningKeysAsync)
            .AllowAnonymous()
            .DisableValidation()
            .ExcludeFromDescription();
    }

    private static async Task<IResult> GetPublicSigningKeysAsync(
        ISigningKeyProvider signingKeyProvider,
        CancellationToken ct)
    {
        var keys = await signingKeyProvider.GetPublicKeysAsync(ct);
        var jwks = keys.Select(ToRfc7517Jwk).ToArray();
        return Results.Ok(new { keys = jwks });
    }

    private static Dictionary<string, object> ToRfc7517Jwk(PublicSigningKeyInfo key)
    {
        var jwk = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["kid"] = key.KeyId,
            ["alg"] = key.Algorithm,
            ["use"] = "sig",
            ["pqc"] = key.IsPostQuantum,
        };

        if (string.Equals(key.Algorithm, PqcSigningKeyProvider.AlgEcdsaP384, StringComparison.Ordinal))
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportFromPem(key.PublicKeyPem);
            var parameters = ecdsa.ExportParameters(includePrivateParameters: false);

            jwk["kty"] = "EC";
            jwk["crv"] = "P-384";
            jwk["x"] = Base64Url.EncodeToString(PadCoordinate(parameters.Q.X!, 48));
            jwk["y"] = Base64Url.EncodeToString(PadCoordinate(parameters.Q.Y!, 48));
            return jwk;
        }

        if (string.Equals(key.Algorithm, PqcSigningKeyProvider.AlgMlDsa65, StringComparison.Ordinal) &&
            MLDsa.IsSupported)
        {
            // RFC 9881 / draft-ietf-jose-pqc Algorithm Key Pair ("AKP") JWK representation.
            using var mldsa = MLDsa.ImportFromPem(key.PublicKeyPem);
            var pubBytes = mldsa.ExportMLDsaPublicKey();

            jwk["kty"] = "AKP";
            jwk["pub"] = Base64Url.EncodeToString(pubBytes);
            return jwk;
        }

        jwk["kty"] = "AKP";
        jwk["publicKeyPem"] = key.PublicKeyPem;
        return jwk;
    }

    private static byte[] PadCoordinate(byte[] coord, int targetLength)
    {
        if (coord.Length == targetLength)
            return coord;

        var padded = new byte[targetLength];
        if (coord.Length < targetLength)
            Buffer.BlockCopy(coord, 0, padded, targetLength - coord.Length, coord.Length);
        else
            Buffer.BlockCopy(coord, coord.Length - targetLength, padded, 0, targetLength);

        return padded;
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
