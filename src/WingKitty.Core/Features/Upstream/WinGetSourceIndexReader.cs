using System.IO.Compression;
using Microsoft.Data.Sqlite;
using WingKitty.Analyzers;
using WingKitty.Protocol.Versioning;

namespace WingKitty.Core.Features.Upstream;

/// <summary>
/// Hardened, strictly read-only reader for the external <c>microsoft/winget-pkgs</c>
/// <c>Public/index.db</c> cache artifact packaged inside <c>source.msix</c> / <c>source2.msix</c>.
/// <para>
/// NOTE: <c>Microsoft.Data.Sqlite</c> is intentionally isolated here to parse Microsoft's
/// prebuilt upstream index file and MUST NEVER be used as WingKitty's application database.
/// </para>
/// </summary>
public static partial class WinGetSourceIndexReader
{
    private const string IndexDbEntryPath = "Public/index.db";
    private const int MaxMsixEntries = 512;
    private const int MaxPackages = 250_000;
    private const int MaxManifestRows = 1_000_000;
    private const int MaxMappedRows = 2_000_000;
    private const int MaxVersionsPerPackage = 256;
    private const int MaxTagsPerPackage = 64;
    private const int MaxCommandsPerPackage = 64;
    private const int MaxPackageIdLength = 128;
    private const int MaxNameLength = 256;
    private const int MaxPublisherLength = 256;
    private const int MaxMonikerLength = 256;
    private const int MaxVersionLength = 128;
    private const int MaxTagLength = 64;
    private const int MaxCommandLength = 64;
    private const int QueryTimeoutSeconds = 30;

    public static async Task ExtractIndexDbFromMsixAsync(
        string msixFilePath,
        string destinationIndexDbPath,
        long maxIndexDbBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(msixFilePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationIndexDbPath);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxIndexDbBytes);

        var maxTotalBytes = maxIndexDbBytes > long.MaxValue / 2 ? long.MaxValue : maxIndexDbBytes * 2;

        await using var fs = new FileStream(
            msixFilePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            81_920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);

        // Enforce Zip-bomb, traversal, and collision checks before extracting Public/index.db.
        ZipSafetyGuard.InspectArchive(
            archive,
            maxEntries: MaxMsixEntries,
            maxSingleEntryBytes: maxIndexDbBytes,
            maxTotalUncompressedBytes: maxTotalBytes);

        var entry = archive.Entries.FirstOrDefault(e =>
                        string.Equals(e.FullName.Replace('\\', '/'), IndexDbEntryPath,
                            StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidOperationException(
                        $"Upstream source.msix archive does not contain '{IndexDbEntryPath}'.");

        await ZipSafetyGuard.ExtractEntryBoundedAsync(entry, destinationIndexDbPath, maxIndexDbBytes, cancellationToken);
    }

    public static async Task<IReadOnlyList<UpstreamIndexRecord>> ReadPackagesAsync(
        string indexDbPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(indexDbPath);

        var indexUri = new Uri(Path.GetFullPath(indexDbPath)).AbsoluteUri + "?mode=ro&immutable=1";
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = indexUri,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = QueryTimeoutSeconds,
        }.ToString();

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        connection.EnableExtensions(false);

        await ExecutePragmaAsync(connection, "PRAGMA trusted_schema = OFF;", cancellationToken);
        await ExecutePragmaAsync(connection, "PRAGMA cell_size_check = ON;", cancellationToken);
        await ExecutePragmaAsync(connection, "PRAGMA query_only = ON;", cancellationToken);
        await ExecutePragmaAsync(connection, "PRAGMA cache_size = -16384;", cancellationToken);
        await ExecutePragmaAsync(connection, "PRAGMA hard_heap_limit = 268435456;", cancellationToken);

        var realTables = await LoadRealBaseTableNamesAsync(connection, cancellationToken);
        if (realTables.Contains("packages"))
            return await ReadV2IndexAsync(connection, realTables, cancellationToken);

        if (realTables.Contains("manifest") &&
            realTables.Contains("ids") &&
            realTables.Contains("names") &&
            realTables.Contains("versions"))
        {
            return await ReadV1IndexAsync(connection, realTables, cancellationToken);
        }

        throw new InvalidOperationException(
            "Unsupported WinGet index.db schema: expected either v1 ('manifest', 'ids', 'names', 'versions') or v2 ('packages') base tables.");
    }

    private static async Task ExecutePragmaAsync(
        SqliteConnection connection,
        string pragmaSql,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = QueryTimeoutSeconds;
        cmd.CommandText = pragmaSql;
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<HashSet<string>> LoadRealBaseTableNamesAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken)
    {
        var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = QueryTimeoutSeconds;
        // Reject VIEWs and CREATE VIRTUAL TABLE definitions (including whitespace/comment variants in DDL).
        cmd.CommandText = "SELECT name, sql FROM sqlite_master WHERE type = 'table';";

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(0))
                continue;

            var name = reader.IsDBNull(0) ? null : TryReadString(reader, 0);
            if (string.IsNullOrEmpty(name))
                continue;

            var sql = reader.IsDBNull(1) ? null : TryReadString(reader, 1);
            if (sql is not null && IsVirtualTableDdl(sql))
                continue;

            tables.Add(name);
        }

        return tables;
    }

    internal static bool IsVirtualTableDdl(string sql) =>
        VirtualTableDdlRegex().IsMatch(StripSqlComments(sql));

    private static string StripSqlComments(string sql)
    {
        var sb = new System.Text.StringBuilder(sql.Length);
        for (var i = 0; i < sql.Length; i++)
        {
            var c = sql[i];
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                sb.Append(' ');
                i += 2;
                while (i < sql.Length && sql[i] is not ('\r' or '\n'))
                    i++;
                continue;
            }

            if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                sb.Append(' ');
                i += 2;
                while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/'))
                    i++;
                if (i + 1 < sql.Length)
                    i++;
                else
                    break;
                continue;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    [System.Text.RegularExpressions.GeneratedRegex(
        @"^\s*CREATE\s+VIRTUAL\s+TABLE\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase |
        System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex VirtualTableDdlRegex();

    private static async Task<HashSet<string>> LoadTableColumnsAsync(
        SqliteConnection connection,
        string safeTableName,
        CancellationToken cancellationToken)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = QueryTimeoutSeconds;
        // Callers only pass hardcoded constant table identifiers from this class.
        cmd.CommandText = $"PRAGMA table_info(\"{safeTableName}\");";

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var colName = TryReadString(reader, 1);
            if (!string.IsNullOrEmpty(colName))
                cols.Add(colName);
        }

        return cols;
    }

    private static async Task<IReadOnlyList<UpstreamIndexRecord>> ReadV1IndexAsync(
        SqliteConnection connection,
        HashSet<string> realTables,
        CancellationToken cancellationToken)
    {
        var manifestCols = await LoadTableColumnsAsync(connection, "manifest", cancellationToken);
        var idCols = await LoadTableColumnsAsync(connection, "ids", cancellationToken);
        var nameCols = await LoadTableColumnsAsync(connection, "names", cancellationToken);
        var versionCols = await LoadTableColumnsAsync(connection, "versions", cancellationToken);

        if (!manifestCols.Contains("id") || !manifestCols.Contains("name") || !manifestCols.Contains("version") ||
            !idCols.Contains("id") || !nameCols.Contains("name") || !versionCols.Contains("version"))
        {
            throw new InvalidOperationException(
                "Unsupported WinGet v1 index.db: required columns missing from manifest/ids/names/versions tables.");
        }

        var hasMonikers = realTables.Contains("monikers") &&
                          manifestCols.Contains("moniker") &&
                          (await LoadTableColumnsAsync(connection, "monikers", cancellationToken)).Contains("moniker");

        var hasPublishersMap = realTables.Contains("norm_publishers_map") &&
                               realTables.Contains("norm_publishers") &&
                               (await LoadTableColumnsAsync(connection, "norm_publishers_map", cancellationToken))
                                   is var pubMapCols &&
                               pubMapCols.Contains("manifest") && pubMapCols.Contains("norm_publisher") &&
                               (await LoadTableColumnsAsync(connection, "norm_publishers", cancellationToken))
                                   .Contains("norm_publisher");

        var hasTagsMap = realTables.Contains("tags_map") &&
                         realTables.Contains("tags") &&
                         (await LoadTableColumnsAsync(connection, "tags_map", cancellationToken)) is var tagMapCols &&
                         tagMapCols.Contains("manifest") && tagMapCols.Contains("tag") &&
                         (await LoadTableColumnsAsync(connection, "tags", cancellationToken)).Contains("tag");

        var hasCommandsMap = realTables.Contains("commands_map") &&
                             realTables.Contains("commands") &&
                             (await LoadTableColumnsAsync(connection, "commands_map", cancellationToken))
                                 is var cmdMapCols &&
                             cmdMapCols.Contains("manifest") && cmdMapCols.Contains("command") &&
                             (await LoadTableColumnsAsync(connection, "commands", cancellationToken)).Contains("command");

        var builders = new Dictionary<string, PackageRecordBuilder>(StringComparer.OrdinalIgnoreCase);
        var manifestToPackageId = new Dictionary<long, string>();
        var manifestToVersion = new Dictionary<long, string>();
        var manifestRows = 0;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandTimeout = QueryTimeoutSeconds;
            cmd.CommandText = hasMonikers
                ? """
                  SELECT m.rowid, i.id, n.name, v.version, mk.moniker
                  FROM manifest m
                  INNER JOIN ids i ON i.rowid = m.id
                  INNER JOIN names n ON n.rowid = m.name
                  INNER JOIN versions v ON v.rowid = m.version
                  LEFT JOIN monikers mk ON mk.rowid = m.moniker;
                  """
                : """
                  SELECT m.rowid, i.id, n.name, v.version, NULL
                  FROM manifest m
                  INNER JOIN ids i ON i.rowid = m.id
                  INNER JOIN names n ON n.rowid = m.name
                  INNER JOIN versions v ON v.rowid = m.version;
                  """;

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (++manifestRows > MaxManifestRows)
                    throw new InvalidOperationException($"Upstream index exceeds maximum allowed manifest row count ({MaxManifestRows}).");

                if (!TryReadInt64(reader, 0, out var manifestRowId))
                    continue;

                var packageId = Truncate(TryReadString(reader, 1), MaxPackageIdLength);
                if (string.IsNullOrEmpty(packageId))
                    continue;

                var name = Truncate(TryReadString(reader, 2), MaxNameLength) ?? packageId;
                var version = Truncate(TryReadString(reader, 3), MaxVersionLength);
                var moniker = Truncate(TryReadString(reader, 4), MaxMonikerLength);

                if (!builders.TryGetValue(packageId, out var builder))
                {
                    if (builders.Count >= MaxPackages)
                        throw new InvalidOperationException($"Upstream index exceeds maximum allowed package count ({MaxPackages}).");

                    builder = new PackageRecordBuilder(
                        packageId,
                        string.IsNullOrEmpty(name) ? packageId : name,
                        Truncate(InferPublisherFromIdentifier(packageId), MaxPublisherLength) ?? packageId,
                        string.IsNullOrWhiteSpace(moniker) ? null : moniker,
                        version);
                    builders[packageId] = builder;
                }
                else
                {
                    var isNewerVersion = !string.IsNullOrWhiteSpace(version) &&
                                         (string.IsNullOrWhiteSpace(builder.LatestVersionSeen) ||
                                          WinGetVersionComparer.Instance.Compare(version, builder.LatestVersionSeen) > 0);
                    if (isNewerVersion)
                    {
                        builder.LatestVersionSeen = version;
                        if (!string.IsNullOrWhiteSpace(name))
                            builder.Name = name;
                        if (!string.IsNullOrWhiteSpace(moniker))
                            builder.Moniker = moniker;
                    }
                    else if (string.IsNullOrWhiteSpace(builder.Moniker) && !string.IsNullOrWhiteSpace(moniker))
                    {
                        builder.Moniker = moniker;
                    }
                }

                if (!string.IsNullOrWhiteSpace(version))
                {
                    if (builder.Versions.Count < MaxVersionsPerPackage)
                        builder.Versions.Add(version);
                    manifestToVersion[manifestRowId] = version;
                }

                manifestToPackageId[manifestRowId] = packageId;
            }
        }

        if (hasPublishersMap)
        {
            await LoadMappedStringsAsync(
                connection,
                """
                SELECT pm.manifest, p.norm_publisher
                FROM norm_publishers_map pm
                INNER JOIN norm_publishers p ON p.rowid = pm.norm_publisher;
                """,
                manifestToPackageId,
                builders,
                MaxPublisherLength,
                (ownerId, b, val) =>
                {
                    // Prefer publisher attached to the latest version row for determinism.
                    if (!b.HasPublisherFromLatest &&
                        manifestToVersion.TryGetValue(ownerId, out var ver) &&
                        string.Equals(ver, b.LatestVersionSeen, StringComparison.OrdinalIgnoreCase))
                    {
                        b.Publisher = val;
                        b.HasPublisherFromLatest = true;
                    }
                    else if (!b.HasAnyPublisher)
                    {
                        b.Publisher = val;
                    }

                    b.HasAnyPublisher = true;
                },
                cancellationToken);
        }

        if (hasTagsMap)
        {
            await LoadMappedStringsAsync(
                connection,
                """
                SELECT tm.manifest, t.tag
                FROM tags_map tm
                INNER JOIN tags t ON t.rowid = tm.tag;
                """,
                manifestToPackageId,
                builders,
                MaxTagLength,
                (_, b, val) =>
                {
                    if (b.Tags.Count < MaxTagsPerPackage)
                        b.Tags.Add(val);
                },
                cancellationToken);
        }

        if (hasCommandsMap)
        {
            await LoadMappedStringsAsync(
                connection,
                """
                SELECT cm.manifest, c.command
                FROM commands_map cm
                INNER JOIN commands c ON c.rowid = cm.command;
                """,
                manifestToPackageId,
                builders,
                MaxCommandLength,
                (_, b, val) =>
                {
                    if (b.Commands.Count < MaxCommandsPerPackage)
                        b.Commands.Add(val);
                },
                cancellationToken);
        }

        return FinalizeBuilders(builders);
    }

    private static async Task<IReadOnlyList<UpstreamIndexRecord>> ReadV2IndexAsync(
        SqliteConnection connection,
        HashSet<string> realTables,
        CancellationToken cancellationToken)
    {
        var packageCols = await LoadTableColumnsAsync(connection, "packages", cancellationToken);
        if (!packageCols.Contains("id") || !packageCols.Contains("name"))
            throw new InvalidOperationException("Unsupported WinGet v2 index.db: 'packages' missing id/name columns.");

        var monikerExpr = packageCols.Contains("moniker") ? "p.moniker" : "NULL";
        var latestVersionExpr = packageCols.Contains("latest_version") ? "p.latest_version" : "NULL";

        var builders = new Dictionary<string, PackageRecordBuilder>(StringComparer.OrdinalIgnoreCase);
        var rowIdToPackageId = new Dictionary<long, string>();
        var packageToRowId = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var packageRows = 0;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.CommandTimeout = QueryTimeoutSeconds;
            cmd.CommandText = $"""
                               SELECT p.rowid, p.id, p.name, {monikerExpr}, {latestVersionExpr}
                               FROM packages p;
                               """;

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (++packageRows > MaxManifestRows)
                    throw new InvalidOperationException($"Upstream index exceeds maximum allowed package row count ({MaxManifestRows}).");

                if (!TryReadInt64(reader, 0, out var rowId))
                    continue;

                var packageId = Truncate(TryReadString(reader, 1), MaxPackageIdLength);
                if (string.IsNullOrEmpty(packageId))
                    continue;

                var name = Truncate(TryReadString(reader, 2), MaxNameLength) ?? packageId;
                var moniker = Truncate(TryReadString(reader, 3), MaxMonikerLength);
                var latestVersion = Truncate(TryReadString(reader, 4), MaxVersionLength);

                if (!builders.ContainsKey(packageId) && builders.Count >= MaxPackages)
                    throw new InvalidOperationException($"Upstream index exceeds maximum allowed package count ({MaxPackages}).");

                // Clean up stale rowid mapping if a malformed DB contains duplicate package identifiers.
                if (packageToRowId.TryGetValue(packageId, out var prevRowId))
                    rowIdToPackageId.Remove(prevRowId);

                var builder = new PackageRecordBuilder(
                    packageId,
                    string.IsNullOrEmpty(name) ? packageId : name,
                    Truncate(InferPublisherFromIdentifier(packageId), MaxPublisherLength) ?? packageId,
                    string.IsNullOrWhiteSpace(moniker) ? null : moniker,
                    latestVersion);

                if (!string.IsNullOrWhiteSpace(latestVersion))
                    builder.Versions.Add(latestVersion);

                builders[packageId] = builder;
                rowIdToPackageId[rowId] = packageId;
                packageToRowId[packageId] = rowId;
            }
        }

        if (realTables.Contains("norm_publishers_map") && realTables.Contains("norm_publishers"))
        {
            var mapCols = await LoadTableColumnsAsync(connection, "norm_publishers_map", cancellationToken);
            var pubCols = await LoadTableColumnsAsync(connection, "norm_publishers", cancellationToken);
            if (mapCols.Contains("package") && mapCols.Contains("norm_publisher") && pubCols.Contains("norm_publisher"))
            {
                await LoadMappedStringsAsync(
                    connection,
                    """
                    SELECT pm.package, p.norm_publisher
                    FROM norm_publishers_map pm
                    INNER JOIN norm_publishers p ON p.rowid = pm.norm_publisher;
                    """,
                    rowIdToPackageId,
                    builders,
                    MaxPublisherLength,
                    (_, b, val) => b.Publisher = val,
                    cancellationToken);
            }
        }

        if (realTables.Contains("tags_map") && realTables.Contains("tags"))
        {
            var mapCols = await LoadTableColumnsAsync(connection, "tags_map", cancellationToken);
            var tagCols = await LoadTableColumnsAsync(connection, "tags", cancellationToken);
            if (mapCols.Contains("package") && mapCols.Contains("tag") && tagCols.Contains("tag"))
            {
                await LoadMappedStringsAsync(
                    connection,
                    """
                    SELECT tm.package, t.tag
                    FROM tags_map tm
                    INNER JOIN tags t ON t.rowid = tm.tag;
                    """,
                    rowIdToPackageId,
                    builders,
                    MaxTagLength,
                    (_, b, val) =>
                    {
                        if (b.Tags.Count < MaxTagsPerPackage)
                            b.Tags.Add(val);
                    },
                    cancellationToken);
            }
        }

        if (realTables.Contains("commands_map") && realTables.Contains("commands"))
        {
            var mapCols = await LoadTableColumnsAsync(connection, "commands_map", cancellationToken);
            var cmdCols = await LoadTableColumnsAsync(connection, "commands", cancellationToken);
            if (mapCols.Contains("package") && mapCols.Contains("command") && cmdCols.Contains("command"))
            {
                await LoadMappedStringsAsync(
                    connection,
                    """
                    SELECT cm.package, c.command
                    FROM commands_map cm
                    INNER JOIN commands c ON c.rowid = cm.command;
                    """,
                    rowIdToPackageId,
                    builders,
                    MaxCommandLength,
                    (_, b, val) =>
                    {
                        if (b.Commands.Count < MaxCommandsPerPackage)
                            b.Commands.Add(val);
                    },
                    cancellationToken);
            }
        }

        return FinalizeBuilders(builders);
    }

    private static async Task LoadMappedStringsAsync(
        SqliteConnection connection,
        string sql,
        Dictionary<long, string> ownerMap,
        Dictionary<string, PackageRecordBuilder> builders,
        int maxLength,
        Action<long, PackageRecordBuilder, string> apply,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.CommandTimeout = QueryTimeoutSeconds;
        cmd.CommandText = sql;

        var mappedRows = 0;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (++mappedRows > MaxMappedRows)
                throw new InvalidOperationException($"Upstream index exceeds maximum allowed mapped row count ({MaxMappedRows}).");

            if (!TryReadInt64(reader, 0, out var ownerId))
                continue;

            if (!ownerMap.TryGetValue(ownerId, out var packageId))
                continue;

            var value = Truncate(TryReadString(reader, 1), maxLength);
            if (string.IsNullOrEmpty(value))
                continue;

            apply(ownerId, builders[packageId], value);
        }
    }

    private static List<UpstreamIndexRecord> FinalizeBuilders(Dictionary<string, PackageRecordBuilder> builders)
    {
        var results = new List<UpstreamIndexRecord>(builders.Count);
        foreach (var builder in builders.Values.OrderBy(b => b.PackageIdentifier, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrWhiteSpace(builder.LatestVersionSeen))
                builder.Versions.Add(builder.LatestVersionSeen);

            var sortedVersions = builder.Versions
                .OrderByDescending(v => v, WinGetVersionComparer.Instance)
                .Take(MaxVersionsPerPackage)
                .ToArray();

            results.Add(new UpstreamIndexRecord(
                builder.PackageIdentifier,
                builder.Name,
                builder.Publisher,
                builder.Moniker,
                sortedVersions.FirstOrDefault(),
                sortedVersions,
                builder.Tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).Take(MaxTagsPerPackage).ToArray(),
                builder.Commands.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).Take(MaxCommandsPerPackage)
                    .ToArray()));
        }

        return results;
    }

    private static string? TryReadString(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
            return null;

        return reader.GetFieldType(ordinal) == typeof(string)
            ? reader.GetString(ordinal).Trim()
            : null;
    }

    private static bool TryReadInt64(SqliteDataReader reader, int ordinal, out long value)
    {
        if (reader.IsDBNull(ordinal) || reader.GetFieldType(ordinal) != typeof(long))
        {
            value = 0;
            return false;
        }

        value = reader.GetInt64(ordinal);
        return true;
    }

    private static string? Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value))
            return value;

        return value.Length <= maxLength ? value : value[..maxLength];
    }

    private static string InferPublisherFromIdentifier(string packageIdentifier)
    {
        var dot = packageIdentifier.IndexOf('.');
        return dot > 0 ? packageIdentifier[..dot] : packageIdentifier;
    }

    private sealed class PackageRecordBuilder(
        string packageIdentifier,
        string name,
        string publisher,
        string? moniker,
        string? latestVersionSeen)
    {
        public string PackageIdentifier { get; } = packageIdentifier;
        public string Name { get; set; } = name;
        public string Publisher { get; set; } = publisher;
        public string? Moniker { get; set; } = moniker;
        public string? LatestVersionSeen { get; set; } = latestVersionSeen;
        public bool HasAnyPublisher { get; set; }
        public bool HasPublisherFromLatest { get; set; }
        public HashSet<string> Versions { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Commands { get; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
