// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Studio.Abstractions;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Studio;

// Same member rules as StudioSourceReferenceMatcher, evaluated over the current and published
// versions and every draft.
internal sealed class PostgresStudioSourceReferenceIndex : IStudioSourceReferenceIndex
{
    private readonly IAdoNetDatabaseConnectionProvider _connections;
    private readonly string _items;
    private readonly string _versions;
    private readonly string _drafts;

    public PostgresStudioSourceReferenceIndex(IAdoNetDatabaseConnectionProvider connections, string? schemaName)
    {
        _connections = connections ?? throw new ArgumentNullException(nameof(connections));
        _items = SchemaSearchPath.QualifyTable("studio_content_items", schemaName);
        _versions = SchemaSearchPath.QualifyTable("studio_content_versions", schemaName);
        _drafts = SchemaSearchPath.QualifyTable("studio_package_drafts", schemaName);
    }

    public async Task<IReadOnlyList<StudioSourceReferenceRow>> FindReferencingItemsAsync(
        StudioSourceReferenceQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.IsEmpty)
        {
            return [];
        }

        try
        {
            await using var lease = await _connections.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = new NpgsqlCommand(BuildSql(), lease.Connection);
            command.Parameters.AddWithValue("@source_ids", query.SourceIds.ToArray());
            command.Parameters.AddWithValue("@locator_services", query.Locators.Select(locator => locator.ServiceId).ToArray());
            command.Parameters.AddWithValue("@locator_layers", query.Locators
                .Select(locator => locator.LayerIndex.ToString(CultureInfo.InvariantCulture)).ToArray());
            return await ReadRowsAsync(command, cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UndefinedTable)
        {
            // A host without the Studio package migrations has no Studio content.
            return [];
        }
    }

    private string BuildSql() => $"""
        WITH envelopes AS (
            SELECT i.item_id, i.family, i.package_key, v.envelope
            FROM {_items} AS i
            JOIN {_versions} AS v
              ON v.version_id = i.current_version_id OR v.version_id = i.published_version_id
            UNION ALL
            SELECT d.item_id, d.family, d.package_key, d.envelope
            FROM {_drafts} AS d
        )
        SELECT DISTINCT e.item_id::text AS item_id, e.family, e.package_key
        FROM envelopes AS e
        CROSS JOIN LATERAL jsonb_path_query(e.envelope, 'lax $.**') AS node
        WHERE jsonb_typeof(node) = 'object'
          AND (node ->> 'sourceId' = ANY(@source_ids)
               OR node ->> 'ref' = ANY(@source_ids)
               OR (node ->> 'serviceId', node ->> 'layerId') IN (
                   SELECT service_id, layer_id FROM unnest(@locator_services, @locator_layers) AS locator(service_id, layer_id)))
        ORDER BY e.package_key, item_id
        """;

    private static async Task<IReadOnlyList<StudioSourceReferenceRow>> ReadRowsAsync(
        NpgsqlCommand command,
        CancellationToken cancellationToken)
    {
        var rows = new List<StudioSourceReferenceRow>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new StudioSourceReferenceRow
            {
                ItemId = reader.GetString(0),
                Family = reader.GetString(1),
                PackageKey = reader.GetString(2)
            });
        }

        return rows;
    }
}
