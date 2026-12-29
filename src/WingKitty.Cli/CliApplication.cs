using System.CommandLine;
using System.Reflection;
using System.Text.Json;
using WingKitty.Analyzers;
using WingKitty.Protocol.Models;

namespace WingKitty.Cli;

internal static class CliApplication
{
    private const int ExitSuccess = 0;
    private const int ExitError = 1;
    private const int ExitSignatureFailed = 2;
    private const int ExitCancelled = 130;

    private static readonly JsonSerializerOptions PrettyJson = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
    };

    private static readonly string[] AllowedArchitectures = ["x64", "x86", "arm64", "arm", "neutral"];
    private static readonly string[] AllowedScopes = ["machine", "user"];

    public static async Task<int> RunAsync(
        string[] args,
        TextWriter? output = null,
        TextWriter? error = null,
        Func<string, string, TextWriter, WingKittyApiClient>? clientFactory = null,
        CancellationToken cancellationToken = default)
    {
        var stdout = output ?? Console.Out;
        var stderr = error ?? Console.Error;
        var factory = clientFactory ?? ((server, token, progress) =>
            new WingKittyApiClient(server, token, progressWriter: progress));

        var rootCommand = BuildRootCommand(factory);
        var invocationConfig = new InvocationConfiguration
        {
            Output = stdout,
            Error = stderr,
            EnableDefaultExceptionHandler = false,
        };

        try
        {
            return await rootCommand.Parse(args).InvokeAsync(invocationConfig, cancellationToken);
        }
        catch (TaskCanceledException ex) when (ex.InnerException is TimeoutException)
        {
            await stderr.WriteLineAsync(
                "Error: Request timed out while communicating with the WingKitty server.".AsMemory(),
                CancellationToken.None);
            return ExitError;
        }
        catch (OperationCanceledException)
        {
            await stderr.WriteLineAsync("Cancelled.".AsMemory(), CancellationToken.None);
            return ExitCancelled;
        }
        catch (Exception ex) when (
            ex is InvalidOperationException
                or HttpRequestException
                or IOException
                or UnauthorizedAccessException
                or ArgumentException
                or UriFormatException
                or JsonException)
        {
            await stderr.WriteLineAsync($"Error: {ex.Message}".AsMemory(), CancellationToken.None);
            return ExitError;
        }
    }

    internal static RootCommand BuildRootCommand(Func<string, string, TextWriter, WingKittyApiClient> clientFactory)
    {
        var rootCommand = new RootCommand("WingKitty CLI — analyze, push, and promote corporate WinGet packages.");
        rootCommand.Subcommands.Add(BuildVersionCommand());
        rootCommand.Subcommands.Add(BuildAnalyzeCommand());
        rootCommand.Subcommands.Add(BuildPushCommand(clientFactory));
        rootCommand.Subcommands.Add(BuildPromoteCommand(clientFactory));
        return rootCommand;
    }

    private static Command BuildVersionCommand()
    {
        var command = new Command("version", "Print CLI version and supported WinGet REST API versions.");
        command.SetAction(parseResult =>
        {
            var stdout = parseResult.InvocationConfiguration.Output;
            var version = typeof(WingKittyApiClient).Assembly
                              .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                          ?? "0.1.0";

            stdout.WriteLine($"wingkitty {version}");
            stdout.WriteLine(
                $"Supported WinGet API versions: {string.Join(", ", WinGetApiVersion.SupportedVersionStrings)}");
            return ExitSuccess;
        });
        return command;
    }

    private static Command BuildAnalyzeCommand()
    {
        var fileArg = new Argument<FileInfo>("file")
        {
            Description = "Path to installer (.msi, .msix, .exe, .zip, .ttf, .otf).",
        };
        var jsonOpt = new Option<bool>("--json")
        {
            Description = "Emit machine-readable JSON output.",
        };
        var requireSignedOpt = new Option<bool>("--require-signed")
        {
            Description = "Exit with code 2 if Authenticode signature is missing or invalid.",
        };

        var command = new Command("analyze", "Inspect an installer binary and verify Authenticode locally.")
        {
            fileArg,
            jsonOpt,
            requireSignedOpt,
        };

        command.SetAction(async (parseResult, ct) =>
            await ExecuteAnalyzeAsync(
                parseResult.GetValue(fileArg),
                parseResult.GetValue(jsonOpt),
                parseResult.GetValue(requireSignedOpt),
                parseResult.InvocationConfiguration.Output,
                parseResult.InvocationConfiguration.Error,
                ct));

        return command;
    }

    private static async Task<int> ExecuteAnalyzeAsync(
        FileInfo? file,
        bool asJson,
        bool requireSigned,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken ct)
    {
        if (file is null || !file.Exists)
        {
            await stderr.WriteLineAsync($"Error: File not found: {file?.FullName}".AsMemory(), ct);
            return ExitError;
        }

        if (file.Length <= 0)
        {
            await stderr.WriteLineAsync($"Error: File is empty (0 bytes): {file.FullName}".AsMemory(), ct);
            return ExitError;
        }

        var registry = new BinaryAnalyzerRegistry();
        var result = await registry.AnalyzeAsync(file.FullName, file.Name, ct);
        if (result is null)
        {
            await stderr.WriteLineAsync($"Error: Unsupported file extension: {file.Extension}".AsMemory(), ct);
            return ExitError;
        }

        if (asJson)
        {
            var json = JsonSerializer.Serialize(new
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
            }, PrettyJson);
            await stdout.WriteLineAsync(json.AsMemory(), ct);
        }
        else
        {
            PrintAnalysisSummary(stdout, file.Name, result);
        }

        if (requireSigned)
        {
            var sigFailure = ValidateRequireSigned(result.Authenticode, DateTimeOffset.UtcNow);
            if (sigFailure is not null)
            {
                await stderr.WriteLineAsync($"Error: {sigFailure}".AsMemory(), ct);
                return ExitSignatureFailed;
            }
        }

        return ExitSuccess;
    }

    internal static string? ValidateRequireSigned(AuthenticodeSignatureInfo? auth, DateTimeOffset now)
    {
        if (auth is not { IsSigned: true, IsCryptographicallyValid: true })
            return "Authenticode verification failed (--require-signed).";

        if (auth.NotAfter.HasValue && auth.NotAfter.Value < now)
            return $"Authenticode signer certificate expired at {auth.NotAfter.Value:O} (--require-signed).";

        if (auth.NotBefore.HasValue && auth.NotBefore.Value > now.AddMinutes(5))
            return $"Authenticode signer certificate is not valid until {auth.NotBefore.Value:O} (--require-signed).";

        return null;
    }

    private static Command BuildPushCommand(Func<string, string, TextWriter, WingKittyApiClient> clientFactory)
    {
        var opts = new PushOptions();
        var command = new Command("push", "Upload an installer (chunked CAS) and publish to a WingKitty feed.")
        {
            opts.File,
            opts.Server,
            opts.Feed,
            opts.FeedId,
            opts.Token,
            opts.PackageId,
            opts.PackageVersion,
            opts.PackageName,
            opts.Publisher,
            opts.License,
            opts.Description,
            opts.Arch,
            opts.Type,
            opts.Scope,
            opts.ProductCode,
            opts.UpgradeCode,
            opts.Silent,
            opts.Tags,
            opts.Mst,
            opts.Companion,
            opts.Yaml,
            opts.Draft,
        };

        command.SetAction(async (parseResult, ct) =>
            await ExecutePushAsync(parseResult, opts, clientFactory, ct));

        return command;
    }

    private static async Task<int> ExecutePushAsync(
        ParseResult parseResult,
        PushOptions opts,
        Func<string, string, TextWriter, WingKittyApiClient> clientFactory,
        CancellationToken ct)
    {
        var stdout = parseResult.InvocationConfiguration.Output;
        var stderr = parseResult.InvocationConfiguration.Error;

        var server = parseResult.GetValue(opts.Server) ?? Environment.GetEnvironmentVariable("WINGKITTY_SERVER");
        var token = parseResult.GetValue(opts.Token) ?? Environment.GetEnvironmentVariable("WINGKITTY_TOKEN");
        var feedSlug = parseResult.GetRequiredValue(opts.Feed);
        var explicitFeedId = parseResult.GetValue(opts.FeedId);
        var file = parseResult.GetValue(opts.File);
        var mstFiles = parseResult.GetValue(opts.Mst) ?? [];
        var companionFiles = parseResult.GetValue(opts.Companion) ?? [];
        var yamlFiles = parseResult.GetValue(opts.Yaml) ?? [];

        var validationError = ValidatePushInputs(server, token, file, mstFiles, companionFiles, yamlFiles);
        if (validationError is not null)
        {
            await stderr.WriteLineAsync($"Error: {validationError}".AsMemory(), ct);
            return ExitError;
        }

        using var client = clientFactory(server!, token!, stderr);
        var needsUpload = file is not null || mstFiles.Length > 0 || companionFiles.Length > 0;
        var feedId = needsUpload
            ? explicitFeedId ?? await client.ResolveFeedIdAsync(feedSlug, ct)
            : Guid.Empty;

        string? primaryBlobSha = null;
        if (file is not null)
        {
            await stderr.WriteLineAsync($"Uploading installer '{file.Name}'...".AsMemory(), ct);
            primaryBlobSha = await client.UploadFileChunkedAsync(feedId, file.FullName, ct);
        }

        var uploadedTransforms = await UploadBundleFilesAsync(client, feedId, mstFiles, "MSI transform", stderr, ct);
        var uploadedCompanions = await UploadBundleFilesAsync(
            client, feedId, companionFiles, "companion file", stderr, ct);

        var yamlPayloads = new List<object>(yamlFiles.Length);
        foreach (var yf in yamlFiles)
        {
            var content = await File.ReadAllTextAsync(yf.FullName, ct);
            yamlPayloads.Add(new { fileName = yf.Name, content });
        }

        var tags = parseResult.GetValue(opts.Tags);
        await stderr.WriteLineAsync($"Pushing package to feed '{feedSlug}'...".AsMemory(), ct);
        var responseJson = await client.PushPackageAsync(
            feedSlug,
            new
            {
                blobSha256 = primaryBlobSha,
                primaryFileName = file?.Name,
                transforms = uploadedTransforms.Count > 0 ? uploadedTransforms : null,
                companionFiles = uploadedCompanions.Count > 0 ? uploadedCompanions : null,
                yamlFiles = yamlPayloads.Count > 0 ? yamlPayloads : null,
                packageIdentifier = parseResult.GetValue(opts.PackageId),
                packageVersion = parseResult.GetValue(opts.PackageVersion),
                packageName = parseResult.GetValue(opts.PackageName),
                publisher = parseResult.GetValue(opts.Publisher),
                license = parseResult.GetValue(opts.License),
                shortDescription = parseResult.GetValue(opts.Description),
                architecture = parseResult.GetValue(opts.Arch),
                installerType = parseResult.GetValue(opts.Type),
                scope = parseResult.GetValue(opts.Scope),
                productCode = parseResult.GetValue(opts.ProductCode),
                upgradeCode = parseResult.GetValue(opts.UpgradeCode),
                silentSwitch = parseResult.GetValue(opts.Silent),
                tags = tags is { Length: > 0 } ? tags : null,
                publishImmediately = !parseResult.GetValue(opts.Draft),
            },
            ct);

        await stdout.WriteLineAsync(responseJson.AsMemory(), ct);
        return ExitSuccess;
    }

    private static string? ValidatePushInputs(
        string? server,
        string? token,
        FileInfo? file,
        FileInfo[] mstFiles,
        FileInfo[] companionFiles,
        FileInfo[] yamlFiles)
    {
        if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(token))
            return "--server (or WINGKITTY_SERVER) and --token (or WINGKITTY_TOKEN) are required.";

        if (file is null && yamlFiles.Length == 0)
            return "Provide either an installer <file> or --yaml manifest file(s).";

        var hasRepackageInputs = mstFiles.Length > 0 || companionFiles.Length > 0;
        if (hasRepackageInputs && yamlFiles.Length > 0)
            return "--mst and --companion cannot be combined with --yaml.";

        if (hasRepackageInputs && (file is null || !file.Extension.Equals(".msi", StringComparison.OrdinalIgnoreCase)))
            return "--mst and --companion require an .msi installer <file>.";

        var invalidMst = mstFiles.FirstOrDefault(f => !f.Extension.Equals(".mst", StringComparison.OrdinalIgnoreCase));
        if (invalidMst is not null)
            return $"Transform file '{invalidMst.Name}' must have a .mst extension.";

        return ValidateLocalFiles(file, mstFiles, companionFiles, yamlFiles);
    }

    private static string? ValidateLocalFiles(
        FileInfo? file,
        FileInfo[] mstFiles,
        FileInfo[] companionFiles,
        FileInfo[] yamlFiles)
    {
        var allFiles = new[] { file }
            .Where(f => f is not null)
            .Select(f => f!)
            .Concat(mstFiles)
            .Concat(companionFiles)
            .Concat(yamlFiles)
            .ToArray();

        var missing = allFiles.FirstOrDefault(f => !f.Exists);
        if (missing is not null)
            return $"File not found: {missing.FullName}";

        var empty = allFiles.FirstOrDefault(f => f.Length <= 0);
        if (empty is not null)
            return $"File is empty (0 bytes): {empty.FullName}";

        if (mstFiles.Length == 0 && companionFiles.Length == 0)
            return null;

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bundleFiles = new[] { file! }.Concat(mstFiles).Concat(companionFiles);
        var duplicate = bundleFiles.FirstOrDefault(f => !seen.Add(f.Name));
        return duplicate is not null
            ? $"Duplicate file name '{duplicate.Name}' in MSI bundle inputs."
            : null;
    }

    private static async Task<List<object>> UploadBundleFilesAsync(
        WingKittyApiClient client,
        Guid feedId,
        FileInfo[] files,
        string label,
        TextWriter stderr,
        CancellationToken ct)
    {
        var uploaded = new List<object>(files.Length);
        foreach (var item in files)
        {
            await stderr.WriteLineAsync($"Uploading {label} '{item.Name}'...".AsMemory(), ct);
            var sha = await client.UploadFileChunkedAsync(feedId, item.FullName, ct);
            uploaded.Add(new { blobSha256 = sha, relativePath = item.Name });
        }

        return uploaded;
    }

    private static Command BuildPromoteCommand(Func<string, string, TextWriter, WingKittyApiClient> clientFactory)
    {
        var serverOpt = new Option<string?>("--server", "-s")
        {
            Description = "WingKitty server URL (or WINGKITTY_SERVER).",
        };
        var fromOpt = new Option<string>("--from") { Description = "Source feed slug.", Required = true };
        var toOpt = new Option<string>("--to") { Description = "Target feed slug.", Required = true };
        var idOpt = new Option<string>("--id") { Description = "PackageIdentifier.", Required = true };
        var versionOpt = new Option<string>("--version") { Description = "PackageVersion.", Required = true };
        var tokenOpt = new Option<string?>("--token", "-t")
        {
            Description = "Target feed token with feed:promote scope (or WINGKITTY_TOKEN).",
        };
        var sourceTokenOpt = new Option<string?>("--source-token")
        {
            Description =
                "Optional source feed token (feed:read) if source feed is private (or WINGKITTY_SOURCE_TOKEN).",
        };
        var commentOpt = new Option<string?>("--comment") { Description = "Optional audit/release comment." };

        var command = new Command("promote", "Promote a published package version from one feed to another.")
        {
            serverOpt,
            fromOpt,
            toOpt,
            idOpt,
            versionOpt,
            tokenOpt,
            sourceTokenOpt,
            commentOpt,
        };

        command.SetAction(async (parseResult, ct) =>
        {
            var stdout = parseResult.InvocationConfiguration.Output;
            var stderr = parseResult.InvocationConfiguration.Error;

            var server = parseResult.GetValue(serverOpt) ?? Environment.GetEnvironmentVariable("WINGKITTY_SERVER");
            var token = parseResult.GetValue(tokenOpt) ?? Environment.GetEnvironmentVariable("WINGKITTY_TOKEN");
            var sourceToken = parseResult.GetValue(sourceTokenOpt) ??
                              Environment.GetEnvironmentVariable("WINGKITTY_SOURCE_TOKEN");
            var fromFeed = parseResult.GetRequiredValue(fromOpt);
            var toFeed = parseResult.GetRequiredValue(toOpt);

            if (string.IsNullOrWhiteSpace(server) || string.IsNullOrWhiteSpace(token))
            {
                await stderr.WriteLineAsync(
                    "Error: --server (or WINGKITTY_SERVER) and --token (or WINGKITTY_TOKEN) are required.".AsMemory(),
                    ct);
                return ExitError;
            }

            if (fromFeed.Trim().Equals(toFeed.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                await stderr.WriteLineAsync("Error: --from and --to feed slugs must be different.".AsMemory(), ct);
                return ExitError;
            }

            using var client = clientFactory(server, token, stderr);
            var json = await client.PromotePackageAsync(
                new PromotePackageRequest(
                    fromFeed,
                    toFeed,
                    parseResult.GetRequiredValue(idOpt),
                    parseResult.GetRequiredValue(versionOpt),
                    parseResult.GetValue(commentOpt),
                    sourceToken),
                ct);

            await stdout.WriteLineAsync(json.AsMemory(), ct);
            return ExitSuccess;
        });

        return command;
    }

    private static void PrintAnalysisSummary(TextWriter stdout, string fileName, BinaryAnalysisResult result)
    {
        stdout.WriteLine($"File:           {fileName}");
        stdout.WriteLine($"InstallerType:  {result.DetectedInstallerType}");
        stdout.WriteLine($"Architecture:   {result.DetectedArchitecture ?? "unknown"}");
        stdout.WriteLine($"ProductName:    {result.ProductName ?? "-"}");
        stdout.WriteLine($"Publisher:      {result.Publisher ?? "-"}");
        stdout.WriteLine($"Version:        {result.ProductVersion ?? "-"}");

        WriteOptionalField(stdout, "ProductCode:    ", result.ProductCode);
        WriteOptionalField(stdout, "UpgradeCode:    ", result.UpgradeCode);
        WriteOptionalField(stdout, "FamilyName:     ", result.PackageFamilyName);
        WriteOptionalField(stdout, "NestedType:     ", result.NestedInstallerType);
        if (result.NestedRelativePaths is { Count: > 0 })
            stdout.WriteLine($"NestedFiles:    {string.Join(", ", result.NestedRelativePaths)}");
        WriteOptionalField(stdout, "SignatureSha256:",
            result.SignatureSha256 is null ? null : $" {result.SignatureSha256}");
        WriteOptionalField(stdout, "SilentSwitch:   ", result.SuggestedSilentSwitch);
        if (result.ExtractedIconPng is { Length: > 0 } icon)
            stdout.WriteLine($"Icon:           extracted ({icon.Length:N0} bytes PNG)");

        PrintAuthenticodeSummary(stdout, result.Authenticode);

        if (result.Warnings is { Count: > 0 })
            stdout.WriteLine($"Warnings:       {string.Join(", ", result.Warnings)}");
    }

    private static void PrintAuthenticodeSummary(TextWriter stdout, AuthenticodeSignatureInfo? auth)
    {
        if (auth is null)
            return;

        var state = (auth.IsSigned, auth.IsCryptographicallyValid) switch
        {
            (false, _) => "UNSIGNED",
            (true, true) => "VALID",
            (true, false) => "INVALID",
        };
        stdout.WriteLine($"Authenticode:   {state}");
        if (!auth.IsSigned)
            return;

        stdout.WriteLine($"  Subject:      {auth.Subject ?? "-"}");
        stdout.WriteLine($"  Issuer:       {auth.Issuer ?? "-"}");
        stdout.WriteLine($"  Thumbprint:   {auth.Thumbprint ?? "-"}");
        stdout.WriteLine($"  Digest/Alg:   {auth.DigestAlgorithm ?? "-"} / {auth.SignatureAlgorithmOid ?? "-"}");
        stdout.WriteLine($"  ChainTrusted: {auth.IsChainTrusted} (CodeSigning EKU: {auth.HasCodeSigningEku})");
        stdout.WriteLine($"  PostQuantum:  {auth.IsPostQuantum}");
        stdout.WriteLine($"  NotBefore:    {(auth.NotBefore.HasValue ? auth.NotBefore.Value.ToString("O") : "-")}");
        stdout.WriteLine($"  NotAfter:     {(auth.NotAfter.HasValue ? auth.NotAfter.Value.ToString("O") : "-")}");
    }

    private static void WriteOptionalField(TextWriter stdout, string label, string? value)
    {
        if (!string.IsNullOrEmpty(value))
            stdout.WriteLine($"{label}{value}");
    }

    private sealed class PushOptions
    {
        public Argument<FileInfo?> File { get; } = new("file")
        {
            Description =
                "Installer binary to upload (.msi, .msix, .exe, .zip, .ttf, .otf). Optional when --yaml is supplied.",
            Arity = ArgumentArity.ZeroOrOne,
        };

        public Option<string?> Server { get; } = new("--server", "-s")
        {
            Description = "WingKitty server URL (or WINGKITTY_SERVER).",
        };

        public Option<string> Feed { get; } = new("--feed", "-f")
        {
            Description = "Target feed slug.",
            Required = true,
        };

        public Option<Guid?> FeedId { get; } = new("--feed-id")
        {
            Description = "Optional target feed UUID (skips feed lookup).",
        };

        public Option<string?> Token { get; } = new("--token", "-t")
        {
            Description = "Feed token with feed:push scope (or WINGKITTY_TOKEN).",
        };

        public Option<string?> PackageId { get; } = new("--id") { Description = "WinGet PackageIdentifier override." };
        public Option<string?> PackageVersion { get; } = new("--version") { Description = "PackageVersion override." };
        public Option<string?> PackageName { get; } = new("--name") { Description = "PackageName override." };
        public Option<string?> Publisher { get; } = new("--publisher") { Description = "Publisher override." };

        public Option<string?> License { get; } = new("--license")
            { Description = "License string (default: Proprietary)." };

        public Option<string?> Description { get; } =
            new("--description") { Description = "ShortDescription override." };

        public Option<string?> Arch { get; } = new Option<string?>("--arch")
        {
            Description = "Architecture override (x64, x86, arm64, arm, neutral).",
        }.AcceptOnlyFromAmong(StringComparer.OrdinalIgnoreCase, AllowedArchitectures);

        public Option<string?> Type { get; } = new("--type") { Description = "InstallerType override." };

        public Option<string?> Scope { get; } = new Option<string?>("--scope")
        {
            Description = "Install scope (machine, user).",
        }.AcceptOnlyFromAmong(StringComparer.OrdinalIgnoreCase, AllowedScopes);

        public Option<string?> ProductCode { get; } =
            new("--product-code") { Description = "MSI ProductCode override." };

        public Option<string?> UpgradeCode { get; } =
            new("--upgrade-code") { Description = "MSI UpgradeCode override." };

        public Option<string?> Silent { get; } = new("--silent") { Description = "Silent installer switch override." };

        public Option<string[]?> Tags { get; } = new("--tag")
        {
            Description = "Package search tag (repeatable: pass --tag multiple times).",
        };

        public Option<FileInfo[]?> Mst { get; } = new("--mst")
        {
            Description = "MSI .mst transform file to repackage (repeatable: pass --mst multiple times).",
        };

        public Option<FileInfo[]?> Companion { get; } = new("--companion")
        {
            Description = "Companion file to bundle with an MSI (repeatable: pass --companion multiple times).",
        };

        public Option<FileInfo[]?> Yaml { get; } = new("--yaml")
        {
            Description = "WinGet YAML manifest file (repeatable for multi-file manifests).",
        };

        public Option<bool> Draft { get; } = new("--draft")
        {
            Description = "Create version as Draft instead of publishing immediately.",
        };
    }
}
