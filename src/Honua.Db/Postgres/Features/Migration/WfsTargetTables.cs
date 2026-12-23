// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed record WfsTargetTable(string Schema, string Table, ImportSourceScope Source)
{
    // The source the table is recorded as holding now; the import replaces that record when it publishes its rows.
    public string? RecordedSignature { get; init; }

    public string? Warning { get; init; }
}

// Chooses the table for a feature type. A type keeps the table recorded for it, whatever other types its service
// publishes, and never takes a table recorded for another service.
internal sealed class WfsTargetTables(Uri serviceUri, string schema, IReadOnlyDictionary<string, string> namesByFeatureType)
{
    private const string FeatureTypeScope = "wfs";

    private static readonly HashSet<string> NonIdentifyingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "service", "version", "request", "typename", "typenames", "outputformat", "count", "maxfeatures", "startindex",
        "token", "access_token", "apikey", "api_key", "key", "authkey", "sig", "signature",
    };

    public string Schema { get; } = schema;

    public Uri? FormerServiceUri { get; init; }

    public string DefaultName(string featureType) => namesByFeatureType[featureType];

    public WfsTargetTable Resolve(string featureType, IReadOnlyList<ImportSourceScope> recorded)
    {
        var sourceKey = SourceKeyAt(serviceUri, featureType);
        var signature = OgcApiFeaturesSourceScope.Encode(sourceKey, FeatureTypeScope);
        var own = recorded.FirstOrDefault(scope => scope.Signature == signature);
        var moved = FindMovedTable(featureType, recorded);
        if (moved is not null && moved != own)
        {
            return Target(moved.Table) with { Warning = DescribeMove(moved, own) };
        }

        var unmatchedMove = FormerServiceUri is not null && moved is null
            ? "No table is recorded for this feature type at the earlier service address."
            : null;
        if (own is not null)
        {
            return Target(own.Table) with { Warning = unmatchedMove };
        }

        var name = DefaultName(featureType);
        if (recorded.All(scope => scope.Table != name))
        {
            return Target(name) with { Warning = unmatchedMove };
        }

        var separate = WfsTargetTableNames.Qualify(name, sourceKey);
        return Target(separate) with
        {
            Warning = (unmatchedMove is null ? string.Empty : $"{unmatchedMove} ")
                + $"Table '{name}' holds a feature type from another source, so this one is imported into '{separate}'. If the same service "
                + "moved to a new address, import again with movedFromServiceUrl set to its earlier address and overwriteExisting=true.",
        };

        WfsTargetTable Target(string table) => new(Schema, table, new ImportSourceScope(table, featureType, signature))
        {
            RecordedSignature = recorded.FirstOrDefault(scope => scope.Table == table)?.Signature,
        };
    }

    public static async Task RequireNotTakenAsync(
        NpgsqlConnection connection, WfsTargetTable target, CancellationToken cancellationToken)
    {
        var recorded = await ImportSourceScopes.ReadAsync(connection, target.Schema, cancellationToken).ConfigureAwait(false);
        if (recorded.FirstOrDefault(scope => scope.Table == target.Table)?.Signature is { } signature
            && signature != target.RecordedSignature
            && signature != target.Source.Signature)
        {
            throw new WfsTargetTableTakenException(target.Schema, target.Table);
        }
    }

    private ImportSourceScope? FindMovedTable(string featureType, IReadOnlyList<ImportSourceScope> recorded)
    {
        if (FormerServiceUri is null)
        {
            return null;
        }

        var signature = OgcApiFeaturesSourceScope.Encode(SourceKeyAt(FormerServiceUri, featureType), FeatureTypeScope);
        return recorded.FirstOrDefault(scope => scope.Signature == signature);
    }

    private static string DescribeMove(ImportSourceScope moved, ImportSourceScope? own)
    {
        var warning = $"Table '{moved.Table}' holds this feature type from the earlier service address; this import continues it.";
        return own is null
            ? warning
            : $"{warning} Table '{own.Table}', filled from the new address before, is kept but no longer refreshed.";
    }

    private static string SourceKeyAt(Uri address, string featureType)
        => OgcApiFeaturesSourceScope.ComputeSourceKey(address, featureType, IdentifyingQuery(address));

    // One address can serve several services told apart by a query parameter, such as a map file. Paging, format and
    // credential parameters change between runs of the same import, so they do not count.
    private static string IdentifyingQuery(Uri address)
        => string.Join('&', address.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(static part => part.Split('=', 2))
            .Select(static pair => (Name: Uri.UnescapeDataString(pair[0]).ToLowerInvariant(), Value: pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : string.Empty))
            .Where(static pair => !NonIdentifyingParameters.Contains(pair.Name))
            .OrderBy(static pair => pair.Name, StringComparer.Ordinal)
            .ThenBy(static pair => pair.Value, StringComparer.Ordinal)
            .Select(static pair => $"{Uri.EscapeDataString(pair.Name)}={Uri.EscapeDataString(pair.Value)}"));
}
