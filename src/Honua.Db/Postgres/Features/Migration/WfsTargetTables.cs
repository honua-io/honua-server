// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Npgsql;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed record WfsTargetTable(string Table, ImportSourceScope Source)
{
    // The source the table is recorded as holding now; the import replaces that record when it publishes its rows.
    public string? RecordedSignature { get; init; }

    public string? Warning { get; init; }
}

// Chooses the table for a feature type. A type keeps the table recorded for it, whatever other types its service
// publishes, and never takes a table recorded for another service.
internal sealed class WfsTargetTables(Uri serviceUri, IReadOnlyDictionary<string, string> namesByFeatureType)
{
    private const string FeatureTypeScope = "wfs";

    private static readonly HashSet<string> NonIdentifyingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "service", "version", "request", "typename", "typenames", "outputformat", "count", "maxfeatures", "startindex",
        "token", "access_token", "apikey", "api_key", "key", "authkey", "sig", "signature",
    };

    private readonly string _identifyingQuery = IdentifyingQuery(serviceUri);

    public required bool AcceptMovedSource { get; init; }

    public string DefaultName(string featureType) => namesByFeatureType[featureType];

    public WfsTargetTable Resolve(string featureType, IReadOnlyList<ImportSourceScope> recorded)
    {
        var sourceKey = OgcApiFeaturesSourceScope.ComputeSourceKey(serviceUri, featureType, _identifyingQuery);
        var signature = OgcApiFeaturesSourceScope.Encode(sourceKey, FeatureTypeScope);
        if (recorded.FirstOrDefault(scope => scope.Signature == signature) is { } own)
        {
            return Target(own.Table);
        }

        if (AcceptMovedSource && FindMovedTable(featureType, recorded) is { } moved)
        {
            return Target(moved.Table) with
            {
                Warning = $"Table '{moved.Table}' holds this feature type from another service address; acceptMovedSource lets this import replace it.",
            };
        }

        var name = DefaultName(featureType);
        if (recorded.All(scope => scope.Table != name))
        {
            return Target(name);
        }

        var separate = WfsTargetTableNames.Qualify(name, sourceKey);
        return Target(separate) with
        {
            Warning = $"Table '{name}' holds a feature type from another source, so this one is imported into '{separate}'. If the same service "
                + $"moved to a new address, delete '{separate}' and import again with acceptMovedSource=true and overwriteExisting=true.",
        };

        WfsTargetTable Target(string table) => new(table, new ImportSourceScope(table, featureType, signature))
        {
            RecordedSignature = recorded.FirstOrDefault(scope => scope.Table == table)?.Signature,
        };
    }

    public static async Task RequireUnchangedAsync(
        NpgsqlConnection connection, string schemaName, WfsTargetTable target, CancellationToken cancellationToken)
    {
        var recorded = await ImportSourceScopes.ReadAsync(connection, schemaName, cancellationToken).ConfigureAwait(false);
        var signature = recorded.FirstOrDefault(scope => scope.Table == target.Table)?.Signature;
        if (signature != target.RecordedSignature && signature != target.Source.Signature)
        {
            throw new OgcApiFeaturesTargetSourceConflictException(schemaName, target.Table);
        }
    }

    // With several candidates nothing says which one moved, so none is taken over.
    private static ImportSourceScope? FindMovedTable(string featureType, IReadOnlyList<ImportSourceScope> recorded)
    {
        var candidates = recorded
            .Where(scope => scope.Collection == featureType
                && OgcApiFeaturesSourceScope.Parse(scope.Signature) is { SourceKey: not null, FilterScope: FeatureTypeScope })
            .Take(2)
            .ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    // One address can serve several services told apart by a query parameter, such as a map file. Paging, format and
    // credential parameters change between runs of the same import, so they do not count.
    private static string IdentifyingQuery(Uri serviceUri)
        => string.Join('&', serviceUri.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(static part => part.Split('=', 2))
            .Select(static pair => (Name: Uri.UnescapeDataString(pair[0]).ToLowerInvariant(), Value: pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : string.Empty))
            .Where(static pair => !NonIdentifyingParameters.Contains(pair.Name))
            .OrderBy(static pair => pair.Name, StringComparer.Ordinal)
            .ThenBy(static pair => pair.Value, StringComparer.Ordinal)
            .Select(static pair => $"{Uri.EscapeDataString(pair.Name)}={Uri.EscapeDataString(pair.Value)}"));
}
