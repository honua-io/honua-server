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
        "service", "version", "acceptversions", "acceptformats", "sections", "updatesequence", "request", "typename", "typenames",
        "outputformat", "resulttype", "count", "maxfeatures", "startindex",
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
                + "moved to a new address or renamed the prefix of the type, import again with movedFromServiceUrl set to its earlier address, "
                + "which is the current one when only the prefix changed, and overwriteExisting=true.",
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

        return recorded.FirstOrDefault(scope => WasFilledFrom(scope, FormerServiceUri, featureType))
            ?? FindRenamedType(FormerServiceUri, featureType, recorded);
    }

    // The prefix of a type name is an alias that a service can change. A recorded type counts as renamed only when it is
    // the one recorded type, and the requested type the one published type, with that local name.
    private ImportSourceScope? FindRenamedType(Uri address, string featureType, IReadOnlyList<ImportSourceScope> recorded)
    {
        var localName = LocalNameOf(featureType);
        if (namesByFeatureType.Keys.Count(published => LocalNameOf(published) == localName) != 1)
        {
            return null;
        }

        var candidates = recorded
            .Where(scope => LocalNameOf(scope.Collection) == localName
                && WasFilledFrom(scope, address, scope.Collection))
            .Take(2)
            .ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static string LocalNameOf(string featureType) => featureType[(featureType.LastIndexOf(':') + 1)..];

    private static bool WasFilledFrom(ImportSourceScope scope, Uri address, string featureType)
        => scope.Signature == OgcApiFeaturesSourceScope.Encode(SourceKeyAt(address, featureType), FeatureTypeScope);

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
            .Where(static pair => !NonIdentifyingParameters.Contains(pair.Name) && !SourceCredentialParameters.IsCredential(pair.Name))
            .OrderBy(static pair => pair.Name, StringComparer.Ordinal)
            .ThenBy(static pair => pair.Value, StringComparer.Ordinal)
            .Select(static pair => $"{Uri.EscapeDataString(pair.Name)}={Uri.EscapeDataString(pair.Value)}"));
}
