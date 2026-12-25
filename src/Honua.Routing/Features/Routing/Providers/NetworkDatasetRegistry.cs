// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace Honua.Routing.Features.Routing.Providers;

internal sealed partial class NetworkDatasetRegistry : INetworkDatasetResolver
{
    private static readonly string[] PgRoutingNumericDataTypes =
    [
        "smallint",
        "integer",
        "bigint",
        "numeric",
        "real",
        "double precision",
    ];

    private readonly IDatabaseSessionFactory _sessionFactory;
    private readonly ILogger<NetworkDatasetRegistry> _logger;

    public NetworkDatasetRegistry(IDatabaseSessionFactory sessionFactory, ILogger<NetworkDatasetRegistry> logger)
    {
        _sessionFactory = sessionFactory ?? throw new ArgumentNullException(nameof(sessionFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<NetworkDataset?> ResolveAsync(
        string datasetId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(datasetId);

        // Without a registry table (a plain-PostGIS image that skips the routing migration) or
        // without a row, the "default" id keeps answering from the built-in topology. A row that
        // is not active takes its network out of service, the default one included.
        var isDefault = string.Equals(datasetId, NetworkDataset.DefaultId, StringComparison.OrdinalIgnoreCase);
        var registration = await FindRegistrationAsync(
            isDefault ? NetworkDataset.DefaultId : datasetId, cancellationToken).ConfigureAwait(false);
        return registration is null && isDefault
            ? NetworkDataset.Default
            : registration?.ActiveDataset;
    }

    private sealed record Registration(NetworkDataset? ActiveDataset);

    private async Task<Registration?> FindRegistrationAsync(
        string datasetId,
        CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT id, name, edge_table, vertex_table, srid, travel_profiles::text, status = 'active'
            FROM honua.network_datasets
            WHERE id = @id
            LIMIT 1;
            """;

        var registryExists = false;
        try
        {
            await using var session = await _sessionFactory.OpenAsync(cancellationToken).ConfigureAwait(false);

            // Cheap existence probe avoids a hard failure when the registry table has
            // not been provisioned (e.g. plain-PostGIS image without pgRouting).
            registryExists = await session.QuerySingleOrDefaultAsync(
                    "SELECT to_regclass('honua.network_datasets') IS NOT NULL;",
                    static row => !row.IsNull(0) && row.GetFieldValue<bool>(0),
                    parameters: null,
                    cancellationToken)
                .ConfigureAwait(false);
            if (!registryExists)
            {
                return null;
            }

            var registration = await session.QuerySingleOrDefaultAsync(
                    sql,
                    static row => new Registration(row.GetFieldValue<bool>(6) ? ReadDataset(row) : null),
                    new Dictionary<string, object?> { ["id"] = datasetId },
                    cancellationToken)
                .ConfigureAwait(false);

            if (registration?.ActiveDataset is not { } dataset)
            {
                return registration;
            }

            // Reject a registry row whose table names are not safe identifiers
            // rather than interpolating them into the edges-SQL string.
            ValidateIdentifier(dataset.EdgeTable, nameof(NetworkDataset.EdgeTable));
            ValidateIdentifier(dataset.VertexTable, nameof(NetworkDataset.VertexTable));
            var numericCostColumns = await ReadNumericCostColumnsAsync(
                    session, new CostColumnLookup(dataset.EdgeTable, dataset.TravelProfiles), cancellationToken)
                .ConfigureAwait(false);
            return new Registration(
                dataset with { TravelProfiles = FilterProfilesByColumns(dataset.TravelProfiles, numericCostColumns) });
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not InvalidOperationException)
        {
            // A registry that cannot be read must not appear as 'dataset not found', and a registered
            // default network may be out of service. Only a default network with no known registry falls back.
            if (registryExists || !string.Equals(datasetId, NetworkDataset.DefaultId, StringComparison.Ordinal))
            {
                Log.TransientRegistryFailure(_logger, datasetId, ex);
                throw;
            }

            return null;
        }
    }

    private static NetworkDataset ReadDataset(IDatabaseRow row)
        => new(
            row.GetFieldValue<string>(0),
            row.GetFieldValue<string>(1),
            row.GetFieldValue<string>(2),
            row.GetFieldValue<string>(3),
            row.GetFieldValue<int>(4))
        {
            TravelProfiles = ParseTravelProfiles(row.GetFieldValue<string>(5)),
        };

    internal static List<RoutingTravelProfile> ParseTravelProfiles(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new InvalidOperationException("Travel profile metadata must be a JSON array.");
            }

            var profiles = new List<RoutingTravelProfile>();
            foreach (var element in document.RootElement.EnumerateArray())
            {
                var profile = new RoutingTravelProfile(
                    element.GetProperty("name").GetString() ?? string.Empty,
                    element.GetProperty("forwardCostColumn").GetString() ?? string.Empty,
                    element.GetProperty("reverseCostColumn").GetString() ?? string.Empty);
                if (!NetworkDatasetValidation.IsValidTravelProfileName(profile.Name) ||
                    !NetworkDatasetValidation.IsValidColumnIdentifier(profile.ForwardCostColumn) ||
                    !NetworkDatasetValidation.IsValidColumnIdentifier(profile.ReverseCostColumn))
                {
                    throw new InvalidOperationException(
                        $"Network dataset travel profile '{profile.Name}' contains an unsafe identifier.");
                }

                if (profiles.Any(existing => string.Equals(
                        existing.Name, profile.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    throw new InvalidOperationException(
                        $"Network dataset travel profile '{profile.Name}' is duplicated.");
                }

                profiles.Add(profile);
            }

            EnsureDrivingProfile(profiles, "declared");
            return profiles;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Normalize every malformed JSON/shape/property/configuration failure to
            // InvalidOperationException. The registry's default-dataset fallback
            // deliberately excludes this type, so corruption can never silently
            // select the built-in topology. Do not include the raw JSON in the error.
            throw new InvalidOperationException(
                "Network dataset travel profile metadata is invalid.", ex);
        }
    }

    internal static async Task<IReadOnlySet<string>> ReadNumericCostColumnsAsync(
        IDatabaseSession session,
        CostColumnLookup lookup,
        CancellationToken cancellationToken)
    {
        var tableParts = lookup.EdgeTable.Split('.', 2);
        var schema = tableParts.Length == 2 ? tableParts[0] : "public";
        var table = tableParts.Length == 2 ? tableParts[1] : tableParts[0];
        var requestedColumns = lookup.TravelProfiles
            .SelectMany(profile => new[] { profile.ForwardCostColumn, profile.ReverseCostColumn })
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var numericColumns = new HashSet<string>(StringComparer.Ordinal);
        await foreach (var column in session.QueryAsync(
                           "SELECT column_name FROM information_schema.columns " +
                           "WHERE table_schema = @schema AND table_name = @table " +
                           "AND column_name = ANY(@columns) AND data_type = ANY(@numeric_types) " +
                           "AND domain_name IS NULL;",
                           static row => row.GetFieldValue<string>(0),
                           new Dictionary<string, object?>
                           {
                               ["schema"] = schema,
                               ["table"] = table,
                               ["columns"] = requestedColumns,
                               ["numeric_types"] = PgRoutingNumericDataTypes,
                           },
                           cancellationToken).ConfigureAwait(false))
        {
            numericColumns.Add(column);
        }

        return numericColumns;
    }

    internal static IReadOnlyList<RoutingTravelProfile> FilterProfilesByColumns(
        IReadOnlyList<RoutingTravelProfile> profiles,
        IReadOnlySet<string> existingColumns)
    {
        var backedProfiles = profiles
            .Where(profile => existingColumns.Contains(profile.ForwardCostColumn) &&
                              existingColumns.Contains(profile.ReverseCostColumn))
            .ToArray();
        EnsureDrivingProfile(backedProfiles, "fully backed");
        return backedProfiles;
    }

    internal static bool IsPgRoutingNumericDataType(string dataType, string? domainName)
        => domainName is null && PgRoutingNumericDataTypes.Contains(dataType, StringComparer.Ordinal);

    private static void EnsureDrivingProfile(
        IReadOnlyList<RoutingTravelProfile> profiles,
        string state)
    {
        if (!profiles.Any(profile => string.Equals(
                profile.Name, PgRoutingProvider.DrivingTravelMode, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Network dataset requires a {state} '{PgRoutingProvider.DrivingTravelMode}' travel profile.");
        }
    }

    private static void ValidateIdentifier(string identifier, string role)
    {
        if (!NetworkDatasetValidation.IsValidTableIdentifier(identifier))
        {
            throw new InvalidOperationException(
                $"Network dataset {role} '{identifier}' is not a valid schema-qualified identifier.");
        }
    }

    private static partial class Log
    {
        [LoggerMessage(
            EventId = 9300,
            Level = LogLevel.Warning,
            Message = "Network dataset registry lookup for dataset '{DatasetId}' failed with a DB error; " +
                      "routing request will receive a retriable error")]
        public static partial void TransientRegistryFailure(ILogger logger, string datasetId, Exception exception);
    }
}

internal sealed record CostColumnLookup(string EdgeTable, IReadOnlyList<RoutingTravelProfile> TravelProfiles);
