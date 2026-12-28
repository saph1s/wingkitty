using System.CommandLine;
using System.Reflection;
using System.Text.Json;
using WingKitty.Analyzers;
using WingKitty.Cli;
using WingKitty.Protocol.Models;

var prettyJson = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };

var rootCommand = new RootCommand("WingKitty CLI — analyze, push, and promote corporate WinGet packages.");

// -----------------------------------------------------------------------------
// wingkitty version
// -----------------------------------------------------------------------------
var versionCommand = new Command("version", "Print CLI version and supported WinGet REST API versions.");
versionCommand.SetAction(_ =>
{
    var version = typeof(WingKittyApiClient).Assembly
                      .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                  ?? "0.1.0";

    Console.WriteLine($"wingkitty {version}");
    Console.WriteLine($"Supported WinGet API versions: {string.Join(", ", WinGetApiVersion.SupportedVersionStrings)}");
});

// -----------------------------------------------------------------------------
// wingkitty analyze <file> [--json] [--require-signed]
// -----------------------------------------------------------------------------
var analyzeFileArg = new Argument<FileInfo>("file")
    { Description = "Path to installer (.msi, .msix, .exe, .zip, .ttf, .otf)." };
var analyzeJsonOpt = new Option<bool>("--json") { Description = "Emit machine-readable JSON output." };
var analyzeRequireSignedOpt = new Option<bool>("--require-signed")
{
    Description = "Exit non-zero if Authenticode signature is missing or invalid.",
};
var analyzeCommand = new Command("analyze", "Inspect an installer binary and verify Authenticode locally.")
{
    analyzeFileArg,
    analyzeJsonOpt,
    analyzeRequireSignedOpt,
};
analyzeCommand.SetAction(async (parseResult, ct) =>
{
    var file = parseResult.GetValue(analyzeFileArg);
    var asJson = parseResult.GetValue(analyzeJsonOpt);
    var requireSigned = parseResult.GetValue(analyzeRequireSignedOpt);
    if (file is null || !file.Exists)
    {
        Console.Error.WriteLine($"Error: File not found: {file?.FullName}");
        return 1;
    }

    var registry = new BinaryAnalyzerRegistry();
    var result = await registry.AnalyzeAsync(file.FullName, file.Name, ct);
    if (result is null)
    {
        Console.Error.WriteLine($"Unsupported file extension: {file.Extension}");
        return 1;
    }

    if (asJson)
    {
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            file = file.Name,
            result.DetectedInstallerType,
            result.DetectedArchitecture,
            result.ProductName,
            result.Publisher,
            result.ProductVersion,
            result.ProductCode,
            result.UpgradeCode,
            result.PackageFamilyName,
            result.NestedInstallerType,
            result.NestedRelativePaths,
            result.SignatureSha256,
            result.SuggestedSilentSwitch,
            result.Authenticode,
            hasExtractedIcon = result.ExtractedIconPng is { Length: > 0 },
            result.Warnings,
        }, prettyJson));
    }
    else
    {
        PrintAnalysisSummary(file.Name, result);
    }

    if (requireSigned && result.Authenticode is not { IsSigned: true, IsCryptographicallyValid: true })
    {
        Console.Error.WriteLine("Error: Authenticode verification failed (--require-signed).");
        return 2;
    }

    return 0;
});

// -----------------------------------------------------------------------------
// wingkitty push <file> --server <url> --feed <slug> --token <token> [...]
// -----------------------------------------------------------------------------
var pushFileArg = new Argument<FileInfo?>("file")
{
    Description = "Installer binary to upload (.msi, .msix, .exe, .zip, .ttf, .otf). Optional when --yaml is supplied.",
    Arity = ArgumentArity.ZeroOrOne,
};
var serverOpt = new Option<string?>("--server", "-s") { Description = "WingKitty server URL (or WINGKITTY_SERVER)." };
var feedOpt = new Option<string>("--feed", "-f") { Description = "Target feed slug.", Required = true };
var feedIdOpt = new Option<Guid?>("--feed-id") { Description = "Optional target feed UUID (skips feed lookup)." };
var tokenOpt = new Option<string?>("--token", "-t")
    { Description = "Feed token with feed:push scope (or WINGKITTY_TOKEN)." };
var pkgIdOpt = new Option<string?>("--id") { Description = "WinGet PackageIdentifier override." };
var pkgVersionOpt = new Option<string?>("--version") { Description = "PackageVersion override." };
var pkgNameOpt = new Option<string?>("--name") { Description = "PackageName override." };
var publisherOpt = new Option<string?>("--publisher") { Description = "Publisher override." };
var licenseOpt = new Option<string?>("--license") { Description = "License string (default: Proprietary)." };
var descOpt = new Option<string?>("--description") { Description = "ShortDescription override." };
var archOpt = new Option<string?>("--arch") { Description = "Architecture override (x64, arm64, x86, neutral)." };
var typeOpt = new Option<string?>("--type") { Description = "InstallerType override." };
var scopeOpt = new Option<string?>("--scope") { Description = "Install scope (machine, user)." };
var silentOpt = new Option<string?>("--silent") { Description = "Silent installer switch override." };
var mstOpt = new Option<FileInfo[]?>("--mst")
    { Description = "One or more .mst transform files to repackage with the MSI." };
var companionOpt = new Option<FileInfo[]?>("--companion")
    { Description = "Additional companion files to bundle with an MSI." };
var yamlOpt = new Option<FileInfo[]?>("--yaml")
    { Description = "WinGet YAML manifest file(s) (singleton or multi-file)." };
var draftOpt = new Option<bool>("--draft")
    { Description = "Create version as Draft instead of publishing immediately." };

var pushCommand = new Command("push", "Upload an installer (chunked CAS) and publish to a WingKitty feed.")
{
    pushFileArg,
    serverOpt,
    feedOpt,
    feedIdOpt,
    tokenOpt,
    pkgIdOpt,
    pkgVersionOpt,
    pkgNameOpt,
    publisherOpt,
    licenseOpt,
    descOpt,
    archOpt,
    typeOpt,
    scopeOpt,
    silentOpt,
    mstOpt,
    companionOpt,
    yamlOpt,
    draftOpt,
};
pushCommand.SetAction(async (parseResult, ct) =>
{
    var server = parseResult.GetValue(serverOpt) ?? Environment.GetEnvironmentVariable("WINGKITTY_SERVER");
    var token = parseResult.GetValue(tokenOpt) ?? Environment.GetEnvironmentVariable("WINGKITTY_TOKEN");
    var feedSlug = parseResult.GetValue(feedOpt)!;
    var explicitFeedId = parseResult.GetValue(feedIdOpt);
    var file = parseResult.GetValue(pushFileArg);
    var mstFiles = parseResult.GetValue(mstOpt) ?? [];
    var companionFiles = parseResult.GetValue(companionOpt) ?? [];
    var yamlFiles = parseResult.GetValue(yamlOpt) ?? [];

    if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(token))
    {
        Console.Error.WriteLine("Error: --server (or WINGKITTY_SERVER) and --token (or WINGKITTY_TOKEN) are required.");
        return 1;
    }

    if (file is null && yamlFiles.Length == 0)
    {
        Console.Error.WriteLine("Error: Provide either an installer <file> or --yaml manifest file(s).");
        return 1;
    }

    // Validate all local input files exist before starting any network uploads.
    var allFiles = new[] { file }
        .Where(f => f is not null)
        .Select(f => f!)
        .Concat(mstFiles)
        .Concat(companionFiles)
        .Concat(yamlFiles);
    var missingFile = allFiles.FirstOrDefault(f => !f.Exists);
    if (missingFile is not null)
    {
        Console.Error.WriteLine($"Error: File not found: {missingFile.FullName}");
        return 1;
    }

    using var client = new WingKittyApiClient(server, token);
    var feedId = explicitFeedId ?? await client.ResolveFeedIdAsync(feedSlug, ct);

    string? primaryBlobSha = null;
    if (file is not null)
    {
        Console.WriteLine($"Uploading installer '{file.Name}'...");
        primaryBlobSha = await client.UploadFileChunkedAsync(feedId, file.FullName, ct);
    }

    var uploadedTransforms = new List<object>();
    foreach (var mst in mstFiles)
    {
        Console.WriteLine($"Uploading MSI transform '{mst.Name}'...");
        var sha = await client.UploadFileChunkedAsync(feedId, mst.FullName, ct);
        uploadedTransforms.Add(new { blobSha256 = sha, relativePath = mst.Name });
    }

    var uploadedCompanions = new List<object>();
    foreach (var comp in companionFiles)
    {
        Console.WriteLine($"Uploading companion file '{comp.Name}'...");
        var sha = await client.UploadFileChunkedAsync(feedId, comp.FullName, ct);
        uploadedCompanions.Add(new { blobSha256 = sha, relativePath = comp.Name });
    }

    var yamlPayloads = new List<object>();
    foreach (var yf in yamlFiles)
    {
        var content = await File.ReadAllTextAsync(yf.FullName, ct);
        yamlPayloads.Add(new { fileName = yf.Name, content });
    }

    Console.WriteLine($"Pushing package to feed '{feedSlug}'...");
    var responseJson = await client.PushPackageAsync(
        feedSlug,
        new
        {
            blobSha256 = primaryBlobSha,
            primaryFileName = file?.Name,
            transforms = uploadedTransforms.Count > 0 ? uploadedTransforms : null,
            companionFiles = uploadedCompanions.Count > 0 ? uploadedCompanions : null,
            yamlFiles = yamlPayloads.Count > 0 ? yamlPayloads : null,
            packageIdentifier = parseResult.GetValue(pkgIdOpt),
            packageVersion = parseResult.GetValue(pkgVersionOpt),
            packageName = parseResult.GetValue(pkgNameOpt),
            publisher = parseResult.GetValue(publisherOpt),
            license = parseResult.GetValue(licenseOpt),
            shortDescription = parseResult.GetValue(descOpt),
            architecture = parseResult.GetValue(archOpt),
            installerType = parseResult.GetValue(typeOpt),
            scope = parseResult.GetValue(scopeOpt),
            silentSwitch = parseResult.GetValue(silentOpt),
            publishImmediately = !parseResult.GetValue(draftOpt),
        },
        ct);

    Console.WriteLine(responseJson);
    return 0;
});

// -----------------------------------------------------------------------------
// wingkitty promote --from <feed> --to <feed> --id <pkg> --version <ver>
// -----------------------------------------------------------------------------
var promoteServerOpt = new Option<string?>("--server", "-s")
    { Description = "WingKitty server URL (or WINGKITTY_SERVER)." };
var promoteFromOpt = new Option<string>("--from") { Description = "Source feed slug.", Required = true };
var promoteToOpt = new Option<string>("--to") { Description = "Target feed slug.", Required = true };
var promoteIdOpt = new Option<string>("--id") { Description = "PackageIdentifier.", Required = true };
var promoteVersionOpt = new Option<string>("--version") { Description = "PackageVersion.", Required = true };
var promoteTokenOpt = new Option<string?>("--token", "-t")
    { Description = "Target feed token with feed:promote scope (or WINGKITTY_TOKEN)." };
var promoteSourceTokenOpt = new Option<string?>("--source-token")
    { Description = "Optional source feed token (feed:read) if source feed is private." };
var promoteCommentOpt = new Option<string?>("--comment") { Description = "Optional audit/release comment." };

var promoteCommand = new Command("promote", "Promote a published package version from one feed to another.")
{
    promoteServerOpt,
    promoteFromOpt,
    promoteToOpt,
    promoteIdOpt,
    promoteVersionOpt,
    promoteTokenOpt,
    promoteSourceTokenOpt,
    promoteCommentOpt,
};
promoteCommand.SetAction(async (parseResult, ct) =>
{
    var server = parseResult.GetValue(promoteServerOpt) ?? Environment.GetEnvironmentVariable("WINGKITTY_SERVER");
    var token = parseResult.GetValue(promoteTokenOpt) ?? Environment.GetEnvironmentVariable("WINGKITTY_TOKEN");
    var sourceToken = parseResult.GetValue(promoteSourceTokenOpt) ??
                      Environment.GetEnvironmentVariable("WINGKITTY_SOURCE_TOKEN");

    if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(token))
    {
        Console.Error.WriteLine("Error: --server (or WINGKITTY_SERVER) and --token (or WINGKITTY_TOKEN) are required.");
        return 1;
    }

    using var client = new WingKittyApiClient(server, token);
    var json = await client.PromotePackageAsync(
        parseResult.GetValue(promoteFromOpt)!,
        parseResult.GetValue(promoteToOpt)!,
        parseResult.GetValue(promoteIdOpt)!,
        parseResult.GetValue(promoteVersionOpt)!,
        parseResult.GetValue(promoteCommentOpt),
        sourceToken,
        ct);

    Console.WriteLine(json);
    return 0;
});

rootCommand.Subcommands.Add(versionCommand);
rootCommand.Subcommands.Add(analyzeCommand);
rootCommand.Subcommands.Add(pushCommand);
rootCommand.Subcommands.Add(promoteCommand);

try
{
    return await rootCommand.Parse(args).InvokeAsync();
}
catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException or IOException or ArgumentException)
{
    Console.Error.WriteLine($"Error: {ex.Message}");
    return 1;
}

static void PrintAnalysisSummary(string fileName, BinaryAnalysisResult result)
{
    Console.WriteLine($"File:           {fileName}");
    Console.WriteLine($"InstallerType:  {result.DetectedInstallerType}");
    Console.WriteLine($"Architecture:   {result.DetectedArchitecture ?? "unknown"}");
    Console.WriteLine($"ProductName:    {result.ProductName ?? "-"}");
    Console.WriteLine($"Publisher:      {result.Publisher ?? "-"}");
    Console.WriteLine($"Version:        {result.ProductVersion ?? "-"}");
    if (!string.IsNullOrEmpty(result.ProductCode))
        Console.WriteLine($"ProductCode:    {result.ProductCode}");
    if (!string.IsNullOrEmpty(result.UpgradeCode))
        Console.WriteLine($"UpgradeCode:    {result.UpgradeCode}");
    if (!string.IsNullOrEmpty(result.PackageFamilyName))
        Console.WriteLine($"FamilyName:     {result.PackageFamilyName}");
    if (!string.IsNullOrEmpty(result.NestedInstallerType))
        Console.WriteLine($"NestedType:     {result.NestedInstallerType}");
    if (!string.IsNullOrEmpty(result.SuggestedSilentSwitch))
        Console.WriteLine($"SilentSwitch:   {result.SuggestedSilentSwitch}");

    if (result.Authenticode is not null)
    {
        var auth = result.Authenticode;
        var state = (auth.IsSigned, auth.IsCryptographicallyValid) switch
        {
            (false, _) => "UNSIGNED",
            (true, true) => "VALID",
            (true, false) => "INVALID",
        };
        Console.WriteLine($"Authenticode:   {state}");
        if (auth.IsSigned)
        {
            Console.WriteLine($"  Subject:      {auth.Subject ?? "-"}");
            Console.WriteLine($"  Thumbprint:   {auth.Thumbprint ?? "-"}");
            Console.WriteLine($"  Digest/Alg:   {auth.DigestAlgorithm ?? "-"} / {auth.SignatureAlgorithmOid ?? "-"}");
            Console.WriteLine($"  PostQuantum:  {auth.IsPostQuantum}");
            Console.WriteLine($"  NotAfter:     {(auth.NotAfter.HasValue ? auth.NotAfter.Value.ToString("O") : "-")}");
        }
    }

    if (result.Warnings is { Count: > 0 })
        Console.WriteLine($"Warnings:       {string.Join(", ", result.Warnings)}");
}
