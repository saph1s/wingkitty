using System.Text.Json;
using WingKitty.Core.Features.WinGetSearch;
using WingKitty.Protocol;
using WingKitty.Protocol.Models;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace WingKitty.UnitTests;

/// <summary>
/// Validates WingKitty's serialized WinGet REST Source JSON responses directly against the official
/// OpenAPI YAML schemas (<c>docs/schemas/WinGet-1.4.0.yaml</c>, <c>1.7.0</c>, <c>1.10.0</c>).
/// </summary>
public sealed class WinGetContractTests
{
    private static readonly string SchemasDir = ResolveSchemasDirectory();

    [Theory]
    [InlineData("WinGet-1.4.0.yaml", "1.4.0", false)]
    [InlineData("WinGet-1.7.0.yaml", "1.7.0", true)]
    [InlineData("WinGet-1.10.0.yaml", "1.10.0", true)]
    public void InformationResponse_ConformsToOfficialOpenApiSchema(
        string schemaFile,
        string clientVersion,
        bool expectsAuthenticationProperty)
    {
        var negotiated = WinGetApiVersion.Negotiate(clientVersion);
        var info = new SourceInformation
        {
            SourceIdentifier = "WingKitty.corp-prod",
            ServerSupportedVersions = WinGetApiVersion.SupportedVersionStrings,
            Authentication = new SourceAuthentication { AuthenticationType = "none" },
        };

        var payload = new InformationResponse
        {
            Data = ManifestVersionDowngrader.DowngradeInformation(info, negotiated),
        };

        var json = WinGetJsonSerializer.Serialize(payload);
        using var doc = JsonDocument.Parse(json);

        var hasAuth = doc.RootElement.GetProperty("Data").TryGetProperty("Authentication", out _);
        Assert.Equal(expectsAuthenticationProperty, hasAuth);

        var validator = OpenApiSchemaValidator.Load(Path.Combine(SchemasDir, schemaFile));
        var errors = validator.ValidateAgainstSchema(doc.RootElement, "InformationResponseSchema");
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("WinGet-1.4.0.yaml")]
    [InlineData("WinGet-1.7.0.yaml")]
    [InlineData("WinGet-1.10.0.yaml")]
    public void ManifestSearchResponse_ConformsToOfficialOpenApiSchema(string schemaFile)
    {
        var payload = new ManifestSearchResponse
        {
            Data =
            [
                new ManifestSearchPackage
                {
                    PackageIdentifier = "Contoso.SecureAgent",
                    PackageName = "Contoso Secure Agent",
                    Publisher = "Contoso Corp",
                    Versions =
                    [
                        new ManifestSearchVersion
                        {
                            PackageVersion = "2.4.1",
                            ProductCodes = ["{11111111-2222-3333-4444-555555555555}"],
                            UpgradeCodes = ["{99999999-8888-7777-6666-555555555555}"],
                        },
                    ],
                },
            ],
            ContinuationToken = "eyJvIjoyMH0",
        };

        var json = WinGetJsonSerializer.Serialize(payload);
        using var doc = JsonDocument.Parse(json);

        var validator = OpenApiSchemaValidator.Load(Path.Combine(SchemasDir, schemaFile));
        var errors = validator.ValidateAgainstSchema(doc.RootElement, "ManifestSearchResultSchema");
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData("WinGet-1.4.0.yaml", "1.4.0")]
    [InlineData("WinGet-1.7.0.yaml", "1.7.0")]
    [InlineData("WinGet-1.10.0.yaml", "1.10.0")]
    public void PackageManifestResponse_DowngradedConformsToOfficialOpenApiSchema(string schemaFile,
        string clientVersion)
    {
        var negotiated = WinGetApiVersion.Negotiate(clientVersion);
        var canonical = new PackageManifestData
        {
            PackageIdentifier = "Contoso.SecureAgent",
            Versions =
            [
                new ManifestVersion
                {
                    PackageVersion = "2.4.1",
                    DefaultLocale = new DefaultLocaleManifest
                    {
                        PackageLocale = "en-US",
                        Publisher = "Contoso Corp",
                        PackageName = "Contoso Secure Agent",
                        License = "Proprietary",
                        ShortDescription = "Enterprise security agent",
                        Tags = ["security"],
                        Icons =
                        [
                            new PackageIcon
                            {
                                IconUrl = "https://winget.corp.local/dl/icon/agent.png",
                                IconFileType = "png",
                            },
                        ],
                    },
                    Installers =
                    [
                        new InstallerManifest
                        {
                            InstallerIdentifier = "x64-msi-1",
                            Architecture = "x64",
                            InstallerType = "msi",
                            InstallerUrl = "https://winget.corp.local/dl/token/agent.msi",
                            InstallerSha256 = new string('a', 64),
                            ProductCode = "{11111111-2222-3333-4444-555555555555}",
                            InstallerSwitches = new InstallerSwitches
                            {
                                Silent = "/qn",
                                Repair = "/fa",
                            },
                            DownloadCommandProhibited = false,
                            RepairBehavior = "modify",
                            ArchiveBinariesDependOnPath = true,
                        },
                        new InstallerManifest
                        {
                            InstallerIdentifier = "neutral-font-2",
                            Architecture = "neutral",
                            InstallerType = "font",
                            InstallerUrl = "https://winget.corp.local/dl/token/font.otf",
                            InstallerSha256 = new string('b', 64),
                        },
                    ],
                },
            ],
        };

        var downgraded = ManifestVersionDowngrader.DowngradeManifest(canonical, negotiated);
        var response = new PackageManifestResponse { Data = downgraded };
        var json = WinGetJsonSerializer.Serialize(response);
        using var doc = JsonDocument.Parse(json);

        var validator = OpenApiSchemaValidator.Load(Path.Combine(SchemasDir, schemaFile));
        var errors = validator.ValidateAgainstSchema(doc.RootElement, "ManifestSingleResponseSchema");
        Assert.Empty(errors);
    }

    [Fact]
    public void WinGetErrorArray_ConformsToOfficialErrorSchema()
    {
        IReadOnlyList<WinGetError> payload = [new WinGetError(404, "Package not found")];
        var json = WinGetJsonSerializer.Serialize(payload);
        using var doc = JsonDocument.Parse(json);

        var validator = OpenApiSchemaValidator.Load(Path.Combine(SchemasDir, "WinGet-1.10.0.yaml"));
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        foreach (var item in doc.RootElement.EnumerateArray())
        {
            var errors = validator.ValidateAgainstSchema(item, "Error");
            Assert.Empty(errors);
        }
    }

    [Theory]
    [InlineData("Contoso.App", "Contoso.App", "Exact", true)]
    [InlineData("Contoso.App", "contoso.app", "Exact", false)]
    [InlineData("Contoso.App", "contoso.app", "CaseInsensitive", true)]
    [InlineData("Contoso.App", "contoso", "StartsWith", true)]
    [InlineData("Contoso.App", "oso.A", "Substring", true)]
    [InlineData("Contoso.App", "Con*App", "Wildcard", true)]
    [InlineData("Contoso.SecureAgent", "Contoso SecurAgnt", "Fuzzy", true)]
    public void WinGetSearch_MatchTypes_WorkAsSpecified(string candidate, string keyword, string matchType,
        bool expected)
    {
        Assert.Equal(expected, WinGetMatchEvaluator.MatchesText(candidate, keyword, matchType));
    }

    private static string ResolveSchemasDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "docs", "schemas");
            if (Directory.Exists(candidate))
                return candidate;

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate docs/schemas directory from test output.");
    }

    /// <summary>
    /// Minimal OpenAPI 3.0 YAML structural validator checking PascalCase property names,
    /// unknown properties, required fields, primitive types, enums, and <c>minItems</c>.
    /// </summary>
    private sealed class OpenApiSchemaValidator(Dictionary<string, YamlMappingNode> schemas)
    {
        public static OpenApiSchemaValidator Load(string yamlPath)
        {
            var yaml = new YamlStream();
            using var reader = File.OpenText(yamlPath);
            yaml.Load(reader);

            var root = (YamlMappingNode)yaml.Documents[0].RootNode;
            var components = (YamlMappingNode)root.Children[new YamlScalarNode("components")];
            var schemasNode = (YamlMappingNode)components.Children[new YamlScalarNode("schemas")];

            var map = new Dictionary<string, YamlMappingNode>(StringComparer.Ordinal);
            foreach (var entry in schemasNode.Children)
            {
                if (entry.Key is YamlScalarNode k && k.Value is not null && entry.Value is YamlMappingNode v)
                    map[k.Value] = v;
            }

            return new OpenApiSchemaValidator(map);
        }

        public List<string> ValidateAgainstSchema(JsonElement element, string schemaName)
        {
            var errors = new List<string>();
            if (!schemas.TryGetValue(schemaName, out var schema))
            {
                errors.Add($"Schema '{schemaName}' not found.");
                return errors;
            }

            ValidateNode(element, schema, "$", errors);
            return errors;
        }

        private void ValidateNode(JsonElement element, YamlMappingNode schema, string path, List<string> errors)
        {
            schema = ResolveRef(schema);

            if (element.ValueKind == JsonValueKind.Null)
                return;

            var mergedProps = new Dictionary<string, YamlMappingNode>(StringComparer.Ordinal);
            var requiredProps = new HashSet<string>(StringComparer.Ordinal);
            string? declaredType = null;
            YamlMappingNode? itemsSchema = null;
            int? minItems = null;
            HashSet<string>? enumValues = null;

            CollectSchemaConstraints(schema, mergedProps, requiredProps, ref declaredType, ref itemsSchema,
                ref minItems, ref enumValues);

            if (declaredType is null && mergedProps.Count > 0)
                declaredType = "object";

            switch (declaredType)
            {
                case "object":
                {
                    if (element.ValueKind != JsonValueKind.Object)
                    {
                        errors.Add($"{path}: expected object, got {element.ValueKind}");
                        return;
                    }

                    foreach (var req in requiredProps.Where(req => !element.TryGetProperty(req, out _)))
                        errors.Add($"{path}: missing required property '{req}'");

                    foreach (var prop in element.EnumerateObject())
                    {
                        if (!mergedProps.TryGetValue(prop.Name, out var propSchema))
                        {
                            errors.Add($"{path}: property '{prop.Name}' is not allowed in this schema version");
                            continue;
                        }

                        ValidateNode(prop.Value, propSchema, $"{path}.{prop.Name}", errors);
                    }

                    break;
                }

                case "array":
                {
                    if (element.ValueKind != JsonValueKind.Array)
                    {
                        errors.Add($"{path}: expected array, got {element.ValueKind}");
                        return;
                    }

                    var count = element.GetArrayLength();
                    if (minItems.HasValue && count < minItems.Value)
                        errors.Add($"{path}: array length {count} is less than minItems {minItems.Value}");

                    if (itemsSchema is not null)
                    {
                        var idx = 0;
                        foreach (var item in element.EnumerateArray())
                            ValidateNode(item, itemsSchema, $"{path}[{idx++}]", errors);
                    }

                    break;
                }

                case "string":
                {
                    if (element.ValueKind != JsonValueKind.String)
                    {
                        errors.Add($"{path}: expected string, got {element.ValueKind}");
                        return;
                    }

                    if (enumValues is not null && !enumValues.Contains(element.GetString() ?? string.Empty))
                        errors.Add($"{path}: value '{element.GetString()}' not in allowed enum");

                    break;
                }

                case "integer":
                {
                    if (element.ValueKind != JsonValueKind.Number)
                        errors.Add($"{path}: expected integer, got {element.ValueKind}");
                    break;
                }

                case "boolean":
                {
                    if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        errors.Add($"{path}: expected boolean, got {element.ValueKind}");
                    break;
                }
            }
        }

        private void CollectSchemaConstraints(
            YamlMappingNode node,
            Dictionary<string, YamlMappingNode> properties,
            HashSet<string> required,
            ref string? declaredType,
            ref YamlMappingNode? itemsSchema,
            ref int? minItems,
            ref HashSet<string>? enumValues)
        {
            node = ResolveRef(node);

            if (TryGet(node, "allOf") is YamlSequenceNode allOf)
            {
                foreach (var part in allOf.Children.OfType<YamlMappingNode>())
                {
                    CollectSchemaConstraints(
                        part, properties, required, ref declaredType, ref itemsSchema, ref minItems, ref enumValues);
                }
            }

            if (TryGet(node, "type") is YamlScalarNode typeScalar && !string.IsNullOrEmpty(typeScalar.Value))
                declaredType ??= typeScalar.Value;

            if (TryGet(node, "items") is YamlMappingNode items)
                itemsSchema ??= items;

            if (TryGet(node, "minItems") is YamlScalarNode minScalar &&
                int.TryParse(minScalar.Value, out var parsedMin))
            {
                minItems = parsedMin;
            }

            if (TryGet(node, "enum") is YamlSequenceNode enumSeq)
            {
                enumValues ??= new HashSet<string>(StringComparer.Ordinal);
                enumValues.UnionWith(
                    enumSeq.Children.OfType<YamlScalarNode>()
                        .Where(s => s.Value is not null)
                        .Select(s => s.Value!));
            }

            if (TryGet(node, "required") is YamlSequenceNode reqSeq)
            {
                required.UnionWith(
                    reqSeq.Children.OfType<YamlScalarNode>()
                        .Where(s => !string.IsNullOrEmpty(s.Value))
                        .Select(s => s.Value!));
            }

            if (TryGet(node, "properties") is YamlMappingNode propsNode)
            {
                foreach (var entry in propsNode.Children)
                {
                    if (entry.Key is YamlScalarNode k && k.Value is not null && entry.Value is YamlMappingNode v)
                        properties[k.Value] = v;
                }
            }
        }

        private YamlMappingNode ResolveRef(YamlMappingNode node)
        {
            while (TryGet(node, "$ref") is YamlScalarNode refScalar &&
                   refScalar.Value is not null &&
                   refScalar.Value.StartsWith("#/components/schemas/", StringComparison.Ordinal))
            {
                var name = refScalar.Value["#/components/schemas/".Length..];
                if (!schemas.TryGetValue(name, out var resolved))
                    break;

                node = resolved;
            }

            return node;
        }

        private static YamlNode? TryGet(YamlMappingNode node, string key) =>
            node.Children.TryGetValue(new YamlScalarNode(key), out var val) ? val : null;
    }
}
