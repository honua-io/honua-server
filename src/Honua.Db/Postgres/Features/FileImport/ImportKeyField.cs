// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;
using NpgsqlTypes;

namespace Honua.Db.Postgres.Features.FileImport;

internal enum ImportKeyType
{
    Integer,
    Text,
}

internal sealed record ImportKeyPart(string Name, ImportKeyType? Type = null);

// The ordered attributes that identify each feature of a Dataset across replace, upsert and append imports.
// Each part's type is fixed when it is set; IsStored means the Dataset already records it.
internal sealed record ImportKeyField(IReadOnlyList<ImportKeyPart> Parts)
{
    public ImportKeyField(string name)
        : this([new ImportKeyPart(name)])
    {
    }

    public string Name => string.Join(',', Parts.Select(static part => part.Name));

    public IReadOnlyList<string> Names => [.. Parts.Select(static part => part.Name)];

    public bool IsStored { get; init; }

    internal static string StoredName(ImportKeyType type) => type == ImportKeyType.Integer ? "integer" : "text";

    internal static ImportKeyType? FromStoredName(string? name) => name switch
    {
        null => null,
        "integer" => ImportKeyType.Integer,
        _ => ImportKeyType.Text,
    };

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

internal sealed record ImportKeyScope(NpgsqlTransaction Transaction, ImportKeyTarget Target);

internal sealed record KeyedTables(NpgsqlTransaction Transaction, string Schema, (string Live, string Staging) Names)
{
    internal string Live => Names.Live;
    internal string Staging => Names.Staging;
}

internal static class ImportKeyFields
{
    private const string GeometryColumn = "geometry";

    internal static async Task<ImportKeyField?> ResolveAsync(
        ImportKeyScope scope, (ImportRequest Request, bool Existed) load, CancellationToken cancellationToken)
    {
        var requested = load.Request.KeyColumns;
        var stored = load.Existed ? await ReadAsync(scope, cancellationToken) : null;
        if (stored is not null && requested.Count > 0 && !stored.Names.SequenceEqual(requested, StringComparer.Ordinal))
        {
            var requestedLabel = string.Join(',', requested);
            throw new InvalidDataException(
                $"This Dataset's key field is '{stored.Name}', but the import names '{requestedLabel}'. Name '{stored.Name}' or no key field.");
        }

        if (stored is not null)
        {
            return stored;
        }

        if (requested.Count == 0)
        {
            return load.Request.LoadMode == ImportLoadMode.Upsert
                ? throw new InvalidDataException("An upsert matches features by the Dataset's key field, and this Dataset has none. Name the key field.")
                : null;
        }

        ThrowIfKeyCannotBeSet(requested, load);
        return load.Existed && load.Request.LoadMode == ImportLoadMode.Upsert
            ? await CheckExistingFeaturesAsync(scope, requested, cancellationToken)
            : new ImportKeyField([.. requested.Select(static name => new ImportKeyPart(name))]);
    }

    private static void ThrowIfKeyCannotBeSet(IReadOnlyList<string> requested, (ImportRequest Request, bool Existed) load)
    {
        foreach (var name in requested)
        {
            if (ImportTypedColumnInference.IsReservedName(name))
            {
                throw new InvalidDataException(
                    $"'{name}' is a column name the server reserves, so it cannot be the key field. A source 'id' is stored as 'source_id'; name that instead.");
            }
        }

        if (load.Existed && load.Request.LoadMode == ImportLoadMode.Append)
        {
            var label = string.Join(',', requested);
            throw new InvalidDataException($"An append cannot set the key field. Set '{label}' with a replace.");
        }
    }

    private static async Task<ImportKeyField?> ReadAsync(ImportKeyScope scope, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT key_field, key_type, key_fields, key_types
            FROM {ImportedDatasetSpatialMetadata.RegistryTable(scope.Target.MetadataSchema)}
            WHERE schema_name = @schema AND table_name = @table AND geometry_column = @geometry
              AND (key_field IS NOT NULL OR key_fields IS NOT NULL)
            """, scope.Transaction.Connection, scope.Transaction);
        AddTarget(command, scope.Target);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        var names = reader.IsDBNull(2) ? [reader.GetString(0)] : reader.GetFieldValue<string[]>(2);
        string?[]? storedTypes = !reader.IsDBNull(3)
            ? reader.GetFieldValue<string?[]>(3)
            : reader.IsDBNull(2) && !reader.IsDBNull(1)
                ? [reader.GetString(1)]
                : null;
        var parts = names.Select((name, index) => new ImportKeyPart(
            name,
            storedTypes is not null && index < storedTypes.Length ? ImportKeyField.FromStoredName(storedTypes[index]) : null)).ToArray();
        return new ImportKeyField(parts) { IsStored = true };
    }

    internal static async Task<bool> WriteAsync(ImportKeyScope scope, ImportKeyField key, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand($"""
            UPDATE {ImportedDatasetSpatialMetadata.RegistryTable(scope.Target.MetadataSchema)}
            SET key_field = @key_field, key_type = @key_type,
                key_fields = @key_fields, key_types = @key_types, updated_at = now()
            WHERE schema_name = @schema AND table_name = @table AND geometry_column = @geometry
            """, scope.Transaction.Connection, scope.Transaction);
        AddTarget(command, scope.Target);
        var names = key.Parts.Select(static part => part.Name).ToArray();
        var types = key.Parts.All(static part => part.Type.HasValue)
            ? key.Parts.Select(static part => ImportKeyField.StoredName(part.Type!.Value)).ToArray()
            : null;
        command.Parameters.AddWithValue("key_field", names.Length == 1 ? names[0] : DBNull.Value);
        command.Parameters.AddWithValue("key_type", names.Length == 1 && types is not null ? types[0] : DBNull.Value);
        command.Parameters.Add("key_fields", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = names;
        command.Parameters.Add("key_types", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = (object?)types ?? DBNull.Value;
        return await command.ExecuteNonQueryAsync(cancellationToken) > 0;
    }

    private static async Task<ImportKeyField> CheckExistingFeaturesAsync(
        ImportKeyScope scope, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        if (!await HasRegistryRowAsync(scope, cancellationToken))
        {
            var label = string.Join(',', names);
            throw new InvalidDataException(
                $"'{label}' cannot become the key field: this Dataset was not created by an import, so it has no record to keep a key field on.");
        }

        var columnTypes = await ReadColumnTypesAsync(scope, names, cancellationToken);
        var parts = names.Select(name => new ImportKeyPart(
            name,
            ImportKeyField.FromColumnType(columnTypes.GetValueOrDefault(name), name))).ToArray();
        var key = new ImportKeyField(parts);
        var counts = await CountExistingKeyIssuesAsync(scope, key, cancellationToken);
        ThrowIfNotAKey(key, counts);

        foreach (var part in key.Parts.Where(static part => part.Type == ImportKeyType.Integer))
        {
            await StoreCanonicalWholeNumbersAsync(scope, part.Name, cancellationToken);
        }

        return key;
    }

    private static async Task<(long Rows, long Empty, long Repeated)> CountExistingKeyIssuesAsync(
        ImportKeyScope scope, ImportKeyField key, CancellationToken cancellationToken)
    {
        var anyEmpty = string.Join(" OR ", key.Parts.Select((part, index) =>
        {
            var valueSql = PartValueSql("properties", part, $"key_{index}");
            return $"{valueSql} IS NULL OR {valueSql} = ''";
        }));
        var allPresent = string.Join(" AND ", key.Parts.Select((part, index) =>
        {
            var valueSql = PartValueSql("properties", part, $"key_{index}");
            return $"{valueSql} IS NOT NULL AND {valueSql} <> ''";
        }));
        var tupleSql = TupleSql("properties", key.Parts);
        await using var command = new NpgsqlCommand($"""
            SELECT count(*),
                   count(*) FILTER (WHERE {anyEmpty}),
                   count(*) FILTER (WHERE {allPresent}) - count(DISTINCT {tupleSql}) FILTER (WHERE {allPresent})
            FROM {Relation(scope.Target.Schema, scope.Target.Table)}
            """, scope.Transaction.Connection, scope.Transaction) { CommandTimeout = 0 };
        AddKeyParameters(command, key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2));
    }

    private static void ThrowIfNotAKey(ImportKeyField key, (long Rows, long Empty, long Repeated) counts)
    {
        if (counts.Empty > 0 || counts.Repeated > 0)
        {
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                $"'{key.Name}' cannot become the key field: {counts.Empty} feature(s) have no value in it and {counts.Repeated} repeat another feature's value."));
        }

        if (counts.Rows > 0 && key.Parts.FirstOrDefault(static part => part.Type is null) is { } missing)
        {
            throw new InvalidDataException($"'{missing.Name}' cannot become the key field: it is not a field of this Dataset.");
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

    private static async Task<Dictionary<string, string>> ReadColumnTypesAsync(
        ImportKeyScope scope, IReadOnlyList<string> names, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT column_name::text, data_type::text FROM information_schema.columns
            WHERE table_schema = @schema AND table_name = @table AND column_name = ANY(@keys)
            """, scope.Transaction.Connection, scope.Transaction);
        command.Parameters.AddWithValue("schema", scope.Target.Schema);
        command.Parameters.AddWithValue("table", scope.Target.Table);
        command.Parameters.Add("keys", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = names.ToArray();
        var types = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            types[reader.GetString(0)] = reader.GetString(1);
        }

        return types;
    }

    // The name that honua.ensure_import_upsert_key gives the key index of @table.
    private const string KeyIndexNameSql = """
        CASE WHEN length('uq_' || @table || '_import_key') > 63 THEN 'uq_import_key_' || md5(@table)
             ELSE 'uq_' || @table || '_import_key' END
        """;

    internal static Task DropKeyIndexAsync(
        NpgsqlTransaction transaction, (string Schema, string Table) target, CancellationToken cancellationToken)
        => RunFormattedAsync(
            transaction,
            ($"SELECT format('DROP INDEX IF EXISTS %I.%I', @schema, {KeyIndexNameSql})",
            [new("schema", target.Schema), new("table", target.Table)]),
            cancellationToken);

    // Gives the key index of a table that has just been renamed to its final name the name that goes with it.
    internal static Task RenameKeyIndexAsync(
        NpgsqlTransaction transaction, (string Schema, string Index, string Table) renamed, CancellationToken cancellationToken)
        => RunFormattedAsync(
            transaction,
            ($"SELECT format('ALTER INDEX %I.%I RENAME TO %I', @schema, @index, {KeyIndexNameSql})",
            [new("schema", renamed.Schema), new("index", renamed.Index), new("table", renamed.Table)]),
            cancellationToken);

    private static async Task RunFormattedAsync(
        NpgsqlTransaction transaction, (string Sql, NpgsqlParameter[] Parameters) statement, CancellationToken cancellationToken)
    {
        await using var format = new NpgsqlCommand(statement.Sql, transaction.Connection, transaction);
        format.Parameters.AddRange(statement.Parameters);
        var sql = (string)(await format.ExecuteScalarAsync(cancellationToken))!;
        await using var run = new NpgsqlCommand(sql, transaction.Connection, transaction);
        await run.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task KeepObjectIdsAsync(KeyedTables tables, ImportKeyField key, CancellationToken cancellationToken)
    {
        var live = Relation(tables.Schema, tables.Live);
        var staging = Relation(tables.Schema, tables.Staging);
        var liveColumns = string.Join(", ", key.Parts.Select((part, index) => $"{PartValueSql("properties", part, $"key_{index}")} AS k{index}"));
        var groupBy = string.Join(", ", key.Parts.Select((_, index) => (index + 1).ToString(CultureInfo.InvariantCulture)));
        var allNotNull = string.Join(" AND ", key.Parts.Select((part, index) => $"{PartValueSql("properties", part, $"key_{index}")} IS NOT NULL"));
        var joinMatch = string.Join(" AND ", key.Parts.Select((part, index) => $"{PartValueSql("fresh.properties", part, $"key_{index}")} = kept.k{index}"));
        await using var command = new NpgsqlCommand($"""
            LOCK TABLE {live} IN SHARE ROW EXCLUSIVE MODE;
            UPDATE {staging} SET id = -id;
            UPDATE {staging} AS fresh SET id = kept.id
            FROM (SELECT {liveColumns}, min(id) AS id FROM {live}
                  WHERE {allNotNull} GROUP BY {groupBy} HAVING count(*) = 1) AS kept
            WHERE {joinMatch};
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
        AddKeyParameters(command, key);
        command.Parameters.AddWithValue("live", live);
        command.Parameters.AddWithValue("staging", staging);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    internal static async Task ThrowIfAppendRepeatsKeysAsync(KeyedTables tables, ImportKeyField key, CancellationToken cancellationToken)
    {
        var joinMatch = string.Join(" AND ", key.Parts.Select((part, index) =>
            $"{PartValueSql("live.properties", part, $"key_{index}")} = {PartValueSql("fresh.properties", part, $"key_{index}")}"));
        var labelSql = key.Parts.Count == 1
            ? PartValueSql("fresh.properties", key.Parts[0], "key_0")
            : $"concat_ws(',', {string.Join(", ", key.Parts.Select((part, index) => PartValueSql("fresh.properties", part, $"key_{index}")))})";
        await using var command = new NpgsqlCommand($"""
            SELECT count(*), string_agg(quote_literal(key_value), ', ') FILTER (WHERE position <= 3)
            FROM (SELECT {labelSql} AS key_value, row_number() OVER (ORDER BY fresh.id) AS position
                  FROM {Relation(tables.Schema, tables.Staging)} AS fresh
                  JOIN {Relation(tables.Schema, tables.Live)} AS live ON {joinMatch}) AS repeated
            """, tables.Transaction.Connection, tables.Transaction);
        command.CommandTimeout = 0;
        AddKeyParameters(command, key);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        await reader.ReadAsync(cancellationToken);
        var count = reader.GetInt64(0);
        if (count > 0)
        {
            throw new InvalidDataException(string.Create(CultureInfo.InvariantCulture,
                $"{count} appended feature(s) repeat key values the Dataset already has ({reader.GetString(1)}); the append was not applied. Use a replace to update existing features."));
        }
    }

    // Whole-number key parts compare by value, so stored text such as '-0' or '1.0' from an import without a key still matches.
    private static string PartValueSql(string properties, ImportKeyPart part, string parameterName)
        => part.Type == ImportKeyType.Integer
            ? $"honua.import_typed_bigint({properties}, @{parameterName})::text"
            : $"({properties}->>@{parameterName})";

    private static string TupleSql(string properties, IReadOnlyList<ImportKeyPart> parts)
        => parts.Count == 1
            ? $"({PartValueSql(properties, parts[0], "key_0")})"
            : $"ROW({string.Join(", ", parts.Select((part, index) => PartValueSql(properties, part, $"key_{index}")))})";

    private static void AddKeyParameters(NpgsqlCommand command, ImportKeyField key)
    {
        for (var i = 0; i < key.Parts.Count; i++)
        {
            command.Parameters.AddWithValue($"key_{i}", key.Parts[i].Name);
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
