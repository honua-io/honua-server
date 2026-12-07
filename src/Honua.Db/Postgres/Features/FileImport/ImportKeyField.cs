// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

internal enum ImportKeyType
{
    Integer,
    Text,
}

// The attribute that identifies each feature of a Dataset across replace, upsert and append imports.
// Its type is fixed when it is set; IsStored means the Dataset already records it.
internal sealed record ImportKeyField(string Name)
{
    public ImportKeyType? Type { get; init; }

    public bool IsStored { get; init; }

    internal static string StoredName(ImportKeyType type) => type == ImportKeyType.Integer ? "integer" : "text";

    internal static ImportKeyType? FromColumnType(string? postgresType, string name) => postgresType switch
    {
        null => null,
        "bigint" or "integer" or "smallint" => ImportKeyType.Integer,
        "text" or "character varying" => ImportKeyType.Text,
        _ => throw new InvalidDataException(
            $"Field '{name}' holds {postgresType} values; a key field holds whole numbers or text."),
    };
}

internal sealed record ImportKeyTarget(string MetadataSchema, string Schema, string Table);

// The transaction an import runs and the Dataset whose key field it reads or records.
internal sealed record ImportKeyScope(NpgsqlTransaction Transaction, ImportKeyTarget Target);

// The live table of a keyed Dataset and the staging table a replace or append loaded beside it.
internal sealed record KeyedTables(NpgsqlTransaction Transaction, string Schema, (string Live, string Staging) Names)
{
    internal string Live => Names.Live;
    internal string Staging => Names.Staging;
}

internal static class ImportKeyFields
{
    private const string GeometryColumn = "geometry";

    // Which key field this import uses: the stored one, or the one the request names when the Dataset has none.
    internal static async Task<ImportKeyField?> ResolveAsync(
        ImportKeyScope scope, (ImportRequest Request, bool Existed) load, CancellationToken cancellationToken)
    {
        var requested = load.Request.KeyColumns.Count == 0 ? null : load.Request.KeyColumns[0];
        var stored = load.Existed ? await ReadAsync(scope, cancellationToken) : null;
        if (stored is not null && requested is not null && !string.Equals(stored.Name, requested, StringComparison.Ordinal))
        {
            throw new InvalidDataException(
                $"This Dataset's key field is '{stored.Name}', but the import names '{requested}'. Name '{stored.Name}' or no key field.");
        }

        if (stored is not null)
        {
            return stored;
        }

        if (requested is null)
        {
            return load.Request.LoadMode == ImportLoadMode.Upsert
                ? throw new InvalidDataException("An upsert matches features by the Dataset's key field, and this Dataset has none. Name the key field.")
                : null;
        }

        ThrowIfKeyCannotBeSet(requested, load);
        return load.Existed && load.Request.LoadMode == ImportLoadMode.Upsert
            ? await CheckExistingFeaturesAsync(scope, requested, cancellationToken)
            : new ImportKeyField(requested);
    }

    private static void ThrowIfKeyCannotBeSet(string requested, (ImportRequest Request, bool Existed) load)
    {
        if (ImportTypedColumnInference.IsReservedName(requested))
        {
            throw new InvalidDataException(
                $"'{requested}' is a column name the server reserves, so it cannot be the key field. A source 'id' is stored as 'source_id'; name that instead.");
        }

        if (load.Existed && load.Request.LoadMode == ImportLoadMode.Append)
        {
            throw new InvalidDataException($"An append cannot set the key field. Set '{requested}' with a replace.");
        }
    }

    private static async Task<ImportKeyField?> ReadAsync(ImportKeyScope scope, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT key_field, key_type FROM {ImportedDatasetSpatialMetadata.RegistryTable(scope.Target.MetadataSchema)}
            WHERE schema_name = @schema AND table_name = @table AND geometry_column = @geometry AND key_field IS NOT NULL
            """, scope.Transaction.Connection, scope.Transaction);
        AddTarget(command, scope.Target);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new ImportKeyField(reader.GetString(0))
        {
            Type = reader.IsDBNull(1) ? null : reader.GetString(1) == "integer" ? ImportKeyType.Integer : ImportKeyType.Text,
            IsStored = true,
        };
    }

    // Returns false when the Dataset has no spatial metadata row to record the key on.
    internal static async Task<bool> WriteAsync(ImportKeyScope scope, ImportKeyField key, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE {ImportedDatasetSpatialMetadata.RegistryTable(scope.Target.MetadataSchema)}
            SET key_field = @key_field, key_type = @key_type, updated_at = now()
            WHERE schema_name = @schema AND table_name = @table AND geometry_column = @geometry
            """, scope.Transaction.Connection, scope.Transaction);
        AddTarget(command, scope.Target);
        command.Parameters.AddWithValue("key_field", key.Name);
        command.Parameters.AddWithValue("key_type", key.Type is { } type ? ImportKeyField.StoredName(type) : DBNull.Value);
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    // An upsert that sets the key on a Dataset with rows first proves every row has a distinct value of a key type,
    // compared as the column stores it, and rewrites stored whole-number keys in the canonical form imports write.
    private static async Task<ImportKeyField> CheckExistingFeaturesAsync(
        ImportKeyScope scope, string name, CancellationToken cancellationToken)
    {
        if (!await HasRegistryRowAsync(scope, cancellationToken))
        {
            throw new InvalidDataException(
                $"'{name}' cannot become the key field: this Dataset was not created by an import, so it has no record to keep a key field on.");
        }

        var key = new ImportKeyField(name) { Type = ImportKeyField.FromColumnType(await ReadColumnTypeAsync(scope, name, cancellationToken), name) };
        await using (var command = new NpgsqlCommand($"""
            SELECT count(*),
                   count(*) FILTER (WHERE {KeyValueSql("properties", key)} IS NULL OR {KeyValueSql("properties", key)} = ''),
                   count({KeyValueSql("properties", key)}) - count(DISTINCT {KeyValueSql("properties", key)})
            FROM {Relation(scope.Target.Schema, scope.Target.Table)}
            """, scope.Transaction.Connection, scope.Transaction) { CommandTimeout = 0 })
        {
            command.Parameters.AddWithValue("key", name);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            ThrowIfNotAKey(key, (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2)));
        }

        if (key.Type == ImportKeyType.Integer)
        {
            await StoreCanonicalWholeNumbersAsync(scope, name, cancellationToken);
        }

        return key;
    }

    private static void ThrowIfNotAKey(ImportKeyField key, (long Rows, long Empty, long Repeated) counts)
    {
        if (counts.Empty > 0 || counts.Repeated > 0)
        {
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                $"'{key.Name}' cannot become the key field: {counts.Empty} feature(s) have no value in it and {counts.Repeated} repeat another feature's value."));
        }

        if (counts.Rows > 0 && key.Type is null)
        {
            throw new InvalidDataException($"'{key.Name}' cannot become the key field: it is not a field of this Dataset.");
        }
    }

    private static async Task StoreCanonicalWholeNumbersAsync(ImportKeyScope scope, string name, CancellationToken cancellationToken)
    {
        await using var canonical = new NpgsqlCommand($"""
            UPDATE {Relation(scope.Target.Schema, scope.Target.Table)}
            SET properties = jsonb_set(properties, ARRAY[@key], to_jsonb(honua.import_typed_bigint(properties, @key)))
            WHERE properties->@key IS DISTINCT FROM to_jsonb(honua.import_typed_bigint(properties, @key))
            """, scope.Transaction.Connection, scope.Transaction) { CommandTimeout = 0 };
        canonical.Parameters.AddWithValue("key", name);
        await canonical.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<bool> HasRegistryRowAsync(ImportKeyScope scope, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT EXISTS (SELECT 1 FROM {ImportedDatasetSpatialMetadata.RegistryTable(scope.Target.MetadataSchema)}
                           WHERE schema_name = @schema AND table_name = @table AND geometry_column = @geometry)
            """, scope.Transaction.Connection, scope.Transaction);
        AddTarget(command, scope.Target);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private static async Task<string?> ReadColumnTypeAsync(ImportKeyScope scope, string name, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT data_type::text FROM information_schema.columns
            WHERE table_schema = @schema AND table_name = @table AND column_name = @key
            """, scope.Transaction.Connection, scope.Transaction);
        command.Parameters.AddWithValue("schema", scope.Target.Schema);
        command.Parameters.AddWithValue("table", scope.Target.Table);
        command.Parameters.AddWithValue("key", name);
        return await command.ExecuteScalarAsync(cancellationToken) as string;
    }

    // Whole-number keys compare by value, so stored text such as '-0' or '1.0' from an import without a key still matches.
    private static string KeyValueSql(string properties, ImportKeyField key)
        => key.Type == ImportKeyType.Integer
            ? $"honua.import_typed_bigint({properties}, @key)::text"
            : $"({properties}->>@key)";

    // A key set for the first time replaces a unique index an earlier upsert built over another field.
    internal static async Task DropKeyIndexAsync(
        NpgsqlTransaction transaction, (string Schema, string Table) target, CancellationToken cancellationToken)
    {
        await using var format = new NpgsqlCommand("""
            SELECT format('DROP INDEX IF EXISTS %I.%I', @schema,
                CASE WHEN length('uq_' || @table || '_import_key') > 63 THEN 'uq_import_key_' || md5(@table)
                     ELSE 'uq_' || @table || '_import_key' END)
            """, transaction.Connection, transaction);
        format.Parameters.AddWithValue("schema", target.Schema);
        format.Parameters.AddWithValue("table", target.Table);
        var sql = (string)(await format.ExecuteScalarAsync(cancellationToken))!;
        await using var drop = new NpgsqlCommand(sql, transaction.Connection, transaction);
        await drop.ExecuteNonQueryAsync(cancellationToken);
    }

    // A replace gives a feature whose key survives the object id it had, and every new key an id past any the
    // Dataset has issued, so ids held by clients and dropped keys never point at a different feature.
    internal static async Task KeepObjectIdsAsync(KeyedTables tables, ImportKeyField key, CancellationToken cancellationToken)
    {
        var live = Relation(tables.Schema, tables.Live);
        var staging = Relation(tables.Schema, tables.Staging);
        await using var command = new NpgsqlCommand($"""
            LOCK TABLE {live} IN SHARE ROW EXCLUSIVE MODE;
            UPDATE {staging} SET id = -id;
            UPDATE {staging} AS fresh SET id = kept.id
            FROM (SELECT {KeyValueSql("properties", key)} AS key_value, min(id) AS id FROM {live}
                  WHERE {KeyValueSql("properties", key)} IS NOT NULL GROUP BY 1 HAVING count(*) = 1) AS kept
            WHERE {KeyValueSql("fresh.properties", key)} = kept.key_value;
            WITH issued AS (
                SELECT GREATEST(
                    coalesce(pg_sequence_last_value(pg_get_serial_sequence(@live, 'id')::regclass), 0),
                    coalesce((SELECT max(id) FROM {live}), 0),
                    coalesce((SELECT max(id) FROM {staging}), 0)) AS highest),
            numbered AS (SELECT id AS old_id, row_number() OVER (ORDER BY id DESC) AS position FROM {staging} WHERE id < 0)
            UPDATE {staging} AS fresh SET id = issued.highest + numbered.position
            FROM issued, numbered WHERE fresh.id = numbered.old_id;
            SELECT setval(pg_get_serial_sequence(@staging, 'id')::regclass, GREATEST(
                coalesce(pg_sequence_last_value(pg_get_serial_sequence(@live, 'id')::regclass), 0),
                coalesce((SELECT max(id) FROM {live}), 0),
                coalesce((SELECT max(id) FROM {staging}), 0), 1));
            """, tables.Transaction.Connection, tables.Transaction);
        command.CommandTimeout = 0;
        command.Parameters.AddWithValue("key", key.Name);
        command.Parameters.AddWithValue("live", live);
        command.Parameters.AddWithValue("staging", staging);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Appended rows add features; a key value the Dataset already has belongs to an upsert or a replace.
    internal static async Task ThrowIfAppendRepeatsKeysAsync(KeyedTables tables, string keyField, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT count(*), string_agg(quote_literal(key_value), ', ') FILTER (WHERE position <= 3)
            FROM (SELECT fresh.properties->>@key AS key_value, row_number() OVER (ORDER BY fresh.id) AS position
                  FROM {Relation(tables.Schema, tables.Staging)} AS fresh
                  JOIN {Relation(tables.Schema, tables.Live)} AS live ON live.properties->>@key = fresh.properties->>@key) AS repeated
            """, tables.Transaction.Connection, tables.Transaction);
        command.CommandTimeout = 0;
        command.Parameters.AddWithValue("key", keyField);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var count = reader.GetInt64(0);
        if (count > 0)
        {
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                $"{count} appended feature(s) repeat key values the Dataset already has ({reader.GetString(1)}); the append was not applied. Use a replace to update existing features."));
        }
    }

    private static string Relation(string schema, string table)
        => $"{SqlIdentifier.QuoteIdentifier(schema)}.{SqlIdentifier.QuoteIdentifier(table)}";

    private static void AddTarget(NpgsqlCommand command, ImportKeyTarget target)
    {
        command.Parameters.AddWithValue("schema", target.Schema);
        command.Parameters.AddWithValue("table", target.Table);
        command.Parameters.AddWithValue("geometry", GeometryColumn);
    }
}
