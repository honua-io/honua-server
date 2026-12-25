// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;

namespace Honua.Routing.Features.Routing.Providers;

public sealed class NetworkTopologyShadowTopologyBuilder
{
    private readonly IDatabaseSessionFactory _sessionFactory;

    public NetworkTopologyShadowTopologyBuilder(IDatabaseSessionFactory sessionFactory)
        => _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));

    internal static readonly TimeSpan StatementBudget = TimeSpan.FromHours(1);

    private const string UnspecifiedCost = "1.0";
    private const int PostgresMaxIdentifierLength = 63;
    private const string ShadowSchemaPrefix = "honua.";
    private const string ShadowTablePrefix = "topology_shadow_";
    private const string EdgeTableSuffix = "_edges";
    private const string VertexTableSuffix = "_vertices";

    public static (string EdgeTable, string VertexTable) ComputeShadowTableNames(string datasetId, long generation, long attempt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(datasetId);

        // Include a collision-resistant SHA-256 hash of the raw unsanitized datasetId so
        // distinct valid slugs that sanitize identically (e.g., "city-roads" vs "city_roads")
        // never collide, and enforce PostgreSQL's 63-byte NAMEDATALEN limit on the unqualified
        // table name so edge/vertex tables and distinct generations never truncate into each other.
        var datasetHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(datasetId)))[..16].ToLowerInvariant();
        var tail = FormattableString.Invariant($"_{datasetHash}_{generation}_{attempt}");
        var maxRoleSuffixLen = Math.Max(EdgeTableSuffix.Length, VertexTableSuffix.Length);
        var slugBudget = PostgresMaxIdentifierLength - ShadowTablePrefix.Length - tail.Length - maxRoleSuffixLen;

        string unqualifiedStem;
        if (slugBudget > 0)
        {
            var slug = SanitizeForIdentifier(datasetId);
            if (slug.Length > slugBudget)
            {
                slug = slug[..slugBudget];
            }

            unqualifiedStem = $"{ShadowTablePrefix}{slug}{tail}";
        }
        else
        {
            var fullHash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{datasetId}|{generation}|{attempt}"))))[..32].ToLowerInvariant();
            unqualifiedStem = $"{ShadowTablePrefix}{fullHash}";
        }

        return ($"{ShadowSchemaPrefix}{unqualifiedStem}{EdgeTableSuffix}", $"{ShadowSchemaPrefix}{unqualifiedStem}{VertexTableSuffix}");
    }

    internal static bool IsShadowTable(string qualifiedTableName)
        => qualifiedTableName.StartsWith(ShadowSchemaPrefix + ShadowTablePrefix, StringComparison.Ordinal);

    public async Task<ShadowTopologyBuildResult> BuildAsync(
        string datasetId,
        long generation,
        long attempt,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(datasetId);

        var (edgeTable, vertexTable) = ComputeShadowTableNames(datasetId, generation, attempt);

        await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);
        // The vertex and edge tables are built by separate statements, so both must read the same snapshot of the network.
        await using var transaction = await session.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            .ConfigureAwait(false);
        await ApplyStatementBudgetAsync(transaction, cancellationToken).ConfigureAwait(false);

        var draftParameters = new Dictionary<string, object?> { ["dataset_id"] = datasetId, ["generation"] = generation };
        var (profiles, hasDeclaredProfiles) = await ReadTravelProfilesAsync(transaction, draftParameters, cancellationToken)
            .ConfigureAwait(false);
        var build = new ShadowBuild(transaction, edgeTable, vertexTable)
        {
            DatasetId = datasetId,
            BaseNetwork = await ReadBaseNetworkAsync(transaction, draftParameters, cancellationToken).ConfigureAwait(false)
                ?? throw new NetworkTopologyGenerationNotFoundException(datasetId, generation),
            DraftParameters = draftParameters,
            HasGeographicCoordinates = await HasGeographicCoordinatesAsync(transaction, draftParameters, cancellationToken)
                .ConfigureAwait(false),
            TravelProfiles = profiles,
            HasDeclaredProfiles = hasDeclaredProfiles,
        };
        var (draftEdgesSql, costColumns) = await BuildDraftEdgesSqlAsync(build, cancellationToken).ConfigureAwait(false);

        await CreateVertexTableAsync(build, draftEdgesSql, cancellationToken).ConfigureAwait(false);
        await CreateEdgeTableAsync(build, draftEdgesSql, costColumns, cancellationToken).ConfigureAwait(false);
        var result = await CountAsync(build, cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
        return result;
    }

    // A rebuild reads the whole network, so it replaces the serving statement and command timeouts for its transaction.
    private static async Task ApplyStatementBudgetAsync(IDatabaseSession transaction, CancellationToken cancellationToken)
    {
        transaction.CommandTimeout = StatementBudget;
        await transaction.ExecuteAsync(
                "SELECT set_config('statement_timeout', @budget, true);",
                new Dictionary<string, object?>
                {
                    ["budget"] = FormattableString.Invariant($"{(long)StatementBudget.TotalMilliseconds}ms"),
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    // A generation names its base tables until its rebuild completes.
    private static async Task<NetworkTopologyBaseNetwork?> ReadBaseNetworkAsync(
        IDatabaseSession transaction,
        IReadOnlyDictionary<string, object?> draftParameters,
        CancellationToken cancellationToken)
        => await transaction.QuerySingleOrDefaultAsync(
                """
                SELECT edge_table, vertex_table
                FROM honua.network_topology_generations
                WHERE dataset_id = @dataset_id AND generation = @generation;
                """,
                static row => new NetworkTopologyBaseNetwork(row.GetFieldValue<string>(0), row.GetFieldValue<string>(1)),
                draftParameters,
                cancellationToken)
            .ConfigureAwait(false);

    private static Task<bool> HasGeographicCoordinatesAsync(
        IDatabaseSession transaction,
        IReadOnlyDictionary<string, object?> draftParameters,
        CancellationToken cancellationToken)
        => transaction.QuerySingleOrDefaultAsync(
            """
            SELECT EXISTS (
                SELECT 1
                FROM honua.network_topology_generations topology
                JOIN spatial_ref_sys reference_system ON reference_system.srid = topology.srid
                WHERE topology.dataset_id = @dataset_id AND topology.generation = @generation
                  AND reference_system.proj4text LIKE '%+proj=longlat%');
            """,
            static row => row.GetFieldValue<bool>(0),
            draftParameters,
            cancellationToken);

    private static async Task<(IReadOnlyList<RoutingTravelProfile> Profiles, bool HasDeclaredProfiles)> ReadTravelProfilesAsync(
        IDatabaseSession transaction,
        IReadOnlyDictionary<string, object?> draftParameters,
        CancellationToken cancellationToken)
    {
        var registryExists = await transaction.QuerySingleOrDefaultAsync(
                "SELECT to_regclass('honua.network_datasets') IS NOT NULL;",
                static row => !row.IsNull(0) && row.GetFieldValue<bool>(0),
                parameters: null,
                cancellationToken)
            .ConfigureAwait(false);
        if (!registryExists)
        {
            return ([RoutingTravelProfile.Driving], false);
        }

        var profilesJson = await transaction.QuerySingleOrDefaultAsync(
                "SELECT travel_profiles::text FROM honua.network_datasets WHERE id = @dataset_id LIMIT 1;",
                static row => row.GetFieldValue<string>(0),
                draftParameters,
                cancellationToken)
            .ConfigureAwait(false);
        return profilesJson is null
            ? ([RoutingTravelProfile.Driving], false)
            : (NetworkDatasetRegistry.ParseTravelProfiles(profilesJson), true);
    }

    private static async Task<(string Sql, IReadOnlyList<string> CostColumns)> BuildDraftEdgesSqlAsync(
        ShadowBuild build,
        CancellationToken cancellationToken)
    {
        var baseNetwork = build.BaseNetwork;
        var numericColumns = await NetworkDatasetRegistry.ReadNumericCostColumnsAsync(
                build.Transaction, new CostColumnLookup(baseNetwork.EdgeTable, build.TravelProfiles), cancellationToken)
            .ConfigureAwait(false);
        var costColumns = ResolveAndValidateCostColumns(build, numericColumns);
        var editCostSelects = string.Join(
            ",\n                   ",
            costColumns.Select(column => BuildEditCostExpression(column, build.TravelProfiles)));
        var baseCostSelects = string.Join(
            ",\n                   ",
            costColumns.Select(column => BuildBaseCostExpression(column, numericColumns, build.TravelProfiles)));

        var sql = $"""
            SELECT edge_id AS edge_ref, source_vertex_id AS source_ref, target_vertex_id AS target_ref,
                   {editCostSelects},
                   geometry AS the_geom
            FROM honua.network_topology_edge_edits
            WHERE dataset_id = @dataset_id AND generation = @generation
            UNION ALL
            SELECT {baseNetwork.EdgeId}, {baseNetwork.SourceVertexId}, {baseNetwork.TargetVertexId},
                   {baseCostSelects}, e.the_geom
            FROM {baseNetwork.EdgesWithVertices}
            WHERE NOT EXISTS (
                      SELECT 1 FROM honua.network_topology_edge_edits staged
                      WHERE staged.dataset_id = @dataset_id AND staged.generation = @generation
                        AND staged.edge_id = {baseNetwork.EdgeId})
              AND NOT EXISTS (
                      SELECT 1 FROM honua.network_topology_edge_deletions deleted
                      WHERE deleted.dataset_id = @dataset_id AND deleted.generation = @generation
                        AND deleted.edge_id = {baseNetwork.EdgeId})
            """;
        return (sql, costColumns);
    }

    private static IReadOnlyList<string> ResolveAndValidateCostColumns(
        ShadowBuild build,
        IReadOnlySet<string> numericColumns)
    {
        if (build.HasDeclaredProfiles)
        {
            foreach (var profile in build.TravelProfiles)
            {
                if (!numericColumns.Contains(profile.ForwardCostColumn))
                {
                    throw new InvalidOperationException(
                        $"Cannot rebuild network dataset '{build.DatasetId}': declared travel profile '{profile.Name}' references missing or non-numeric cost column '{profile.ForwardCostColumn}'.");
                }

                if (!numericColumns.Contains(profile.ReverseCostColumn))
                {
                    throw new InvalidOperationException(
                        $"Cannot rebuild network dataset '{build.DatasetId}': declared travel profile '{profile.Name}' references missing or non-numeric cost column '{profile.ReverseCostColumn}'.");
                }
            }
        }

        return build.TravelProfiles
            .SelectMany(static profile => new[] { profile.ForwardCostColumn, profile.ReverseCostColumn })
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static string BuildEditCostExpression(string column, IReadOnlyList<RoutingTravelProfile> profiles)
    {
        var isReverseOnly = profiles.All(profile => !string.Equals(profile.ForwardCostColumn, column, StringComparison.Ordinal));
        var value = $"(attributes ->> '{column}')::double precision";
        return isReverseOnly
            ? $"{NetworkEdgeCost.ClosedWhenNull(value)} AS \"{column}\""
            : $"COALESCE({value}, {UnspecifiedCost}) AS \"{column}\"";
    }

    private static string BuildBaseCostExpression(
        string column,
        IReadOnlySet<string> numericColumns,
        IReadOnlyList<RoutingTravelProfile> profiles)
    {
        if (numericColumns.Contains(column))
        {
            return $"({NetworkEdgeCost.ClosedWhenNull($"e.\"{column}\"")})::double precision AS \"{column}\"";
        }

        var fallbackForward = profiles.FirstOrDefault(profile =>
            string.Equals(profile.ReverseCostColumn, column, StringComparison.Ordinal)
            && numericColumns.Contains(profile.ForwardCostColumn))?.ForwardCostColumn;
        return fallbackForward is not null
            ? $"({NetworkEdgeCost.ClosedWhenNull($"e.\"{fallbackForward}\"")})::double precision AS \"{column}\""
            : $"({UnspecifiedCost})::double precision AS \"{column}\"";
    }

    // A vertex that the base network already has keeps its position. Only vertices introduced by edits take theirs
    // from an edge endpoint.
    private static async Task CreateVertexTableAsync(ShadowBuild build, string draftEdgesSql, CancellationToken cancellationToken)
    {
        var (transaction, vertexTable) = (build.Transaction, build.VertexTable);
        await transaction.ExecuteAsync($"DROP TABLE IF EXISTS {vertexTable};", parameters: null, cancellationToken).ConfigureAwait(false);
        await transaction.ExecuteAsync(
                $"""
                CREATE TABLE {vertexTable} AS
                WITH draft_edges AS ({draftEdgesSql}),
                endpoints AS (
                    SELECT edge_ref, 'source' AS role, source_ref AS vertex_ref,
                           ST_StartPoint(ST_GeometryN(the_geom, 1)) AS the_geom
                    FROM draft_edges
                    UNION ALL
                    SELECT edge_ref, 'target', target_ref,
                           ST_EndPoint(ST_GeometryN(the_geom, ST_NumGeometries(the_geom)))
                    FROM draft_edges
                ),
                vertices AS (
                    SELECT DISTINCT ON (vertex_ref) vertex_ref, the_geom
                    FROM endpoints
                    WHERE vertex_ref IS NOT NULL
                    ORDER BY vertex_ref, edge_ref, role
                )
                SELECT row_number() OVER (ORDER BY vertices.vertex_ref) AS id, vertices.vertex_ref,
                       COALESCE(v.the_geom, vertices.the_geom) AS the_geom
                FROM vertices
                LEFT JOIN {build.BaseNetwork.VertexTable} v ON {build.BaseNetwork.VertexId} = vertices.vertex_ref;
                """,
                build.DraftParameters,
                cancellationToken)
            .ConfigureAwait(false);
        await transaction.ExecuteAsync($"ALTER TABLE {vertexTable} ADD PRIMARY KEY (id);", parameters: null, cancellationToken)
            .ConfigureAwait(false);
        await transaction.ExecuteAsync(
                $"CREATE INDEX ON {vertexTable} USING GIST (the_geom);", parameters: null, cancellationToken)
            .ConfigureAwait(false);
        await CreateGeographyIndexAsync(build, vertexTable, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CreateEdgeTableAsync(
        ShadowBuild build,
        string draftEdgesSql,
        IReadOnlyList<string> costColumns,
        CancellationToken cancellationToken)
    {
        var (transaction, edgeTable) = (build.Transaction, build.EdgeTable);
        var costColumnProjection = string.Join(
            ",\n                       ",
            costColumns.Select(static column => $"draft_edges.\"{column}\""));
        await transaction.ExecuteAsync($"DROP TABLE IF EXISTS {edgeTable};", parameters: null, cancellationToken).ConfigureAwait(false);
        await transaction.ExecuteAsync(
                $"""
                CREATE TABLE {edgeTable} AS
                WITH draft_edges AS ({draftEdgesSql})
                SELECT row_number() OVER (ORDER BY draft_edges.edge_ref) AS gid,
                       draft_edges.edge_ref,
                       sv.id AS source,
                       tv.id AS target,
                       {costColumnProjection},
                       draft_edges.the_geom
                FROM draft_edges
                JOIN {build.VertexTable} sv ON sv.vertex_ref = draft_edges.source_ref
                JOIN {build.VertexTable} tv ON tv.vertex_ref = draft_edges.target_ref;
                """,
                build.DraftParameters,
                cancellationToken)
            .ConfigureAwait(false);
        await transaction.ExecuteAsync($"ALTER TABLE {edgeTable} ADD PRIMARY KEY (gid);", parameters: null, cancellationToken)
            .ConfigureAwait(false);
        await transaction.ExecuteAsync($"CREATE INDEX ON {edgeTable} (edge_ref);", parameters: null, cancellationToken)
            .ConfigureAwait(false);
        await transaction.ExecuteAsync($"CREATE INDEX ON {edgeTable} (source);", parameters: null, cancellationToken)
            .ConfigureAwait(false);
        await transaction.ExecuteAsync($"CREATE INDEX ON {edgeTable} (target);", parameters: null, cancellationToken)
            .ConfigureAwait(false);
        await transaction.ExecuteAsync($"CREATE INDEX ON {edgeTable} USING GIST (the_geom);", parameters: null, cancellationToken)
            .ConfigureAwait(false);
        await CreateGeographyIndexAsync(build, edgeTable, cancellationToken).ConfigureAwait(false);
    }

    // PostGIS refuses to cast projected coordinates to geography, so only longitude/latitude networks get this index.
    private static async Task CreateGeographyIndexAsync(ShadowBuild build, string table, CancellationToken cancellationToken)
    {
        if (!build.HasGeographicCoordinates)
        {
            return;
        }

        await build.Transaction.ExecuteAsync(
                $"CREATE INDEX ON {table} USING GIST ((the_geom::geography));", parameters: null, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<ShadowTopologyBuildResult> CountAsync(ShadowBuild build, CancellationToken cancellationToken)
    {
        var (edgeCount, vertexCount, selfLoopCount) = await build.Transaction.QuerySingleOrDefaultAsync(
                $"""
                SELECT
                    (SELECT COUNT(*) FROM {build.EdgeTable})::bigint,
                    (SELECT COUNT(*) FROM {build.VertexTable})::bigint,
                    (SELECT COUNT(*) FROM {build.EdgeTable} WHERE source = target)::bigint;
                """,
                static row => (row.GetFieldValue<long>(0), row.GetFieldValue<long>(1), row.GetFieldValue<long>(2)),
                parameters: null,
                cancellationToken)
            .ConfigureAwait(false);

        return new ShadowTopologyBuildResult(build.EdgeTable, build.VertexTable, edgeCount, vertexCount, selfLoopCount);
    }

    public static string ComputeEvidenceDigest(
        string datasetId,
        long generation,
        long sourceRevision,
        long edgeCount,
        long vertexCount)
    {
        var payload = $"{datasetId}|{generation}|{sourceRevision}|{edgeCount}|{vertexCount}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash);
    }

    private static string SanitizeForIdentifier(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) ? char.ToLowerInvariant(c) : '_');
        }

        return builder.ToString();
    }

    private sealed record ShadowBuild(IDatabaseSession Transaction, string EdgeTable, string VertexTable)
    {
        public required string DatasetId { get; init; }

        public required NetworkTopologyBaseNetwork BaseNetwork { get; init; }

        public required IReadOnlyDictionary<string, object?> DraftParameters { get; init; }

        public required bool HasGeographicCoordinates { get; init; }

        public required IReadOnlyList<RoutingTravelProfile> TravelProfiles { get; init; }

        public required bool HasDeclaredProfiles { get; init; }
    }
}

public sealed record ShadowTopologyBuildResult(
    string EdgeTable,
    string VertexTable,
    long EdgeCount,
    long VertexCount,
    long SelfLoopCount);
