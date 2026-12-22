// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Queries.Filters;

namespace Honua.Db.Postgres.Features.Geoprocessing;

// A matched row is updated in place: it keeps its id and every column its feature does not carry.
internal sealed class LayerSinkUpsert(LayerSinkWrite write)
{
    private readonly LayerSinkTable _table = write.Table;
    private readonly IReadOnlyList<string> _keyFields = write.Load.Request.KeyFields;

    public async Task<long> ExecuteAsync(CancellationToken cancellationToken)
    {
        await RejectRepeatedKeysAsync(cancellationToken).ConfigureAwait(false);
        var sql = BuildUpsertSql();
        long written = 0;
        foreach (var chunk in write.Chunks())
        {
            await using var command = write.CreateCommand(sql, chunk);
            written += (long)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
        }

        return written;
    }

    private async Task RejectRepeatedKeysAsync(CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT EXISTS (
                SELECT 1 FROM {LayerSinkRowSql.IncomingRows(_table)}
                GROUP BY {string.Join(", ", _keyFields.Select(IncomingKey))}
                HAVING count(*) > 1)
            """;
        await using var command = write.CreateCommand(sql, Range.All);
        if ((bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!)
        {
            throw new HonuaLayerSinkRejectedException(
                $"several features have the same value in the key fields '{string.Join(", ", _keyFields)}'; "
                + "an upsert needs one feature for each key.");
        }
    }

    // A feature is inserted exactly when the update touched no row for it, so a row another writer adds,
    // moves or deletes during the load cannot make the feature disappear.
    private string BuildUpsertSql() => $"""
        WITH updated AS (
            UPDATE {_table.QualifiedName} AS existing
            SET {string.Join(", ", Assignments())}
            FROM {LayerSinkRowSql.IncomingRows(_table)}
            WHERE {KeyMatch}
            RETURNING incoming.ordinal),
        inserted AS (
            {LayerSinkRowSql.Insert(write)}
            WHERE NOT EXISTS (SELECT 1 FROM updated WHERE updated.ordinal = incoming.ordinal)
            RETURNING 1)
        SELECT (SELECT count(DISTINCT ordinal) FROM updated) + (SELECT count(*) FROM inserted)
        """;

    private IEnumerable<string> Assignments()
    {
        yield return $"{SqlIdentifier.QuoteIdentifier(_table.GeometryColumn)} = {LayerSinkRowSql.Geometry(_table)}";
        foreach (var column in write.Payload.MappedColumns.Where(column => !_keyFields.Contains(column.Name, StringComparer.Ordinal)))
        {
            var name = SqlIdentifier.QuoteIdentifier(column.Name);
            yield return $"{name} = CASE WHEN incoming.field_values ? {LayerSinkSql.Literal(column.Name)} THEN fields.{name} ELSE existing.{name} END";
        }

        if (_table.AttributesContainer is { } container)
        {
            yield return MergedDocument(container, "incoming.attributes");
        }

        if (_table.PropertiesMirror is { } mirror)
        {
            yield return MergedDocument(mirror, LayerSinkRowSql.MirroredAttributes);
        }
    }

    private static string MergedDocument(LayerSinkColumn column, string incomingDocument)
    {
        var name = SqlIdentifier.QuoteIdentifier(column.Name);
        return $"{name} = CASE WHEN jsonb_typeof(existing.{name}) = 'object' THEN existing.{name} || {incomingDocument} ELSE {incomingDocument} END";
    }

    // Key values compare in their column type rather than as text. Wrapping both sides in an array makes
    // a null key equal a null key while keeping the comparison an equality the planner can hash. An array
    // built from a null array equals one built from an empty array, so nullness is compared as well.
    private string KeyMatch => string.Join(" AND ", _keyFields.Select(key =>
        $"ARRAY[{ExistingKey(key)}] = ARRAY[{IncomingKey(key)}] AND ({ExistingKey(key)} IS NULL) = ({IncomingKey(key)} IS NULL)"));

    private string ExistingKey(string field) => KeyValue(field, new KeySource("existing", "existing"));

    private string IncomingKey(string field) => KeyValue(field, new KeySource("fields", "incoming"));

    private sealed record KeySource(string Fields, string Attributes);

    private string KeyValue(string field, KeySource source)
    {
        if (_table.FindField(field) is not null)
        {
            return $"{source.Fields}.{SqlIdentifier.QuoteIdentifier(field)}";
        }

        return _table.AttributesContainer is { } container
            ? $"({source.Attributes}.{SqlIdentifier.QuoteIdentifier(container.Name)}->>{LayerSinkSql.Literal(field)})"
            : throw new HonuaLayerSinkRejectedException($"key field '{field}' has no matching column in the destination.");
    }
}
