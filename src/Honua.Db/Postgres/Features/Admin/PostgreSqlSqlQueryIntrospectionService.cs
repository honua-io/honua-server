// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Globalization;
using System.Text;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed record SqlQueryIntrospectionRequest(
    MetadataV2SqlQueryBinding SqlQuery,
    string? RequestedPrimaryKey = null,
    string? RequestedGeometryColumn = null)
{
    public string? SearchPath { get; init; }
    public int TimeoutMs { get; init; } = MetadataV2SqlQueryBinding.DefaultIntrospectionTimeoutMs;
    public bool SchemaOnly { get; init; }
}

internal sealed record SqlQueryIntrospectionResult
{
    public required List<ColumnInfo> Columns { get; init; }
    public required ColumnInfo PrimaryKeyColumn { get; init; }
    public ColumnInfo? GeometryColumn { get; init; }
    public bool IsGeography { get; init; }
}

internal static class PostgreSqlSqlQueryIntrospectionService
{
    private const string IntrospectionAlias = "__honua_introspect";

    internal static async Task<SqlQueryIntrospectionResult> IntrospectAsync(
        NpgsqlConnection connection,
        SqlQueryIntrospectionRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(request);

        var (compiled, resolved) = CompileAndValidateDefaults(request.SqlQuery);
        var columns = await ReadSchemaColumnsAsync(connection, (compiled, resolved, request), cancellationToken)
            .ConfigureAwait(false);
        if (columns.Count == 0)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "SQL query returned no columns.");
        }

        var primaryKey = ResolveIntegerPrimaryKey(columns, request.RequestedPrimaryKey);
        var (geometryColumn, isGeography) = ResolveGeometryColumn(columns, request.RequestedGeometryColumn);
        return new SqlQueryIntrospectionResult
        {
            Columns = columns,
            PrimaryKeyColumn = primaryKey,
            GeometryColumn = geometryColumn,
            IsGeography = isGeography
        };
    }

    internal static (CompiledSqlQuery Compiled, ResolvedSqlQueryParameters Resolved) CompileAndValidateDefaults(
        MetadataV2SqlQueryBinding sqlQuery)
    {
        var validationErrors = SqlQueryTemplateCompiler.Validate(sqlQuery);
        if (validationErrors.Count > 0)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                string.Join("; ", validationErrors));
        }

        try
        {
            var compiled = SqlQueryTemplateCompiler.Compile(sqlQuery);
            var resolved = SqlQueryParameterValidator.ResolveBoundValues(compiled, supplied: null);
            return (compiled, resolved);
        }
        catch (SqlQueryParameterException ex)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                $"SQL query default parameters are invalid: {ex.Message}");
        }
        catch (InvalidOperationException ex)
        {
            throw new LayerPublishingException(LayerPublishingErrorKind.Validation, ex.Message);
        }
    }

    private static async Task<List<ColumnInfo>> ReadSchemaColumnsAsync(
        NpgsqlConnection connection,
        (CompiledSqlQuery Compiled, ResolvedSqlQueryParameters Resolved, SqlQueryIntrospectionRequest Request) input,
        CancellationToken cancellationToken)
    {
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await PostgresStorageMappedFeatureReader.ConfigureReadOnlySqlQueryTransactionAsync(
                transaction, input.Request.TimeoutMs, cancellationToken).ConfigureAwait(false);
            await ApplyOptionalSearchPathAsync(transaction, input.Request.SearchPath, cancellationToken)
                .ConfigureAwait(false);

            await using var command = BuildIntrospectionCommand(transaction, input.Compiled, input.Resolved);
            var behavior = input.Request.SchemaOnly ? CommandBehavior.SchemaOnly : CommandBehavior.SingleRow;
            await using var reader = await command.ExecuteReaderAsync(
                behavior, cancellationToken).ConfigureAwait(false);
            var schema = await reader.GetColumnSchemaAsync(cancellationToken).ConfigureAwait(false);
            if (!input.Request.SchemaOnly)
            {
                _ = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            }

            return MapColumns(schema);
        }
        catch (PostgresException ex)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                $"SQL query introspection failed ({ex.SqlState}): {ex.MessageText}",
                ex);
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task ApplyOptionalSearchPathAsync(
        NpgsqlTransaction transaction,
        string? searchPath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(searchPath))
        {
            return;
        }

        await using var command = new NpgsqlCommand(
            "SELECT pg_catalog.set_config('search_path', @searchPath, true)",
            transaction.Connection!,
            transaction);
        command.Parameters.AddWithValue("@searchPath", searchPath.Trim());
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static NpgsqlCommand BuildIntrospectionCommand(
        NpgsqlTransaction transaction,
        CompiledSqlQuery compiled,
        ResolvedSqlQueryParameters resolved)
    {
        var placeholderByParamIndex = new string?[compiled.Parameters.Length];
        var parameterValues = new List<object>();
        var sql = new StringBuilder("SELECT * FROM (");
        foreach (var segment in compiled.Segments)
        {
            sql.Append(segment.LiteralSql);
            if (segment.ParameterIndex is not { } parameterIndex)
            {
                continue;
            }

            placeholderByParamIndex[parameterIndex] ??= AddPositionalParameter(
                parameterValues, resolved.TypedValues[parameterIndex]);
            sql.Append(placeholderByParamIndex[parameterIndex]);
        }

        sql.Append(") AS ").Append(IntrospectionAlias).Append(" LIMIT 1");
        var commandText = sql.ToString();
        PostgresSqlSafety.ValidateReadOnlySingleStatement(commandText);

        var command = new NpgsqlCommand(commandText, transaction.Connection!, transaction);
        foreach (var value in parameterValues)
        {
            command.Parameters.AddWithValue(FeatureDataAccess.NormalizeParameterValue(value));
        }

        return command;
    }

    private static string AddPositionalParameter(List<object> values, object value)
    {
        values.Add(value);
        return "$" + values.Count.ToString(CultureInfo.InvariantCulture);
    }

    private static List<ColumnInfo> MapColumns(
        System.Collections.ObjectModel.ReadOnlyCollection<System.Data.Common.DbColumn> schema)
    {
        var columns = new List<ColumnInfo>(schema.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var column in schema)
        {
            if (string.IsNullOrWhiteSpace(column.ColumnName))
            {
                throw new LayerPublishingException(
                    LayerPublishingErrorKind.Validation,
                    "Every SQL query output column must have a non-empty name.");
            }

            if (!seen.Add(column.ColumnName))
            {
                throw new LayerPublishingException(
                    LayerPublishingErrorKind.Validation,
                    $"SQL query returned duplicate output column '{column.ColumnName}'.");
            }

            columns.Add(new ColumnInfo
            {
                Name = column.ColumnName,
                DataType = NormalizeDataTypeName(column.DataTypeName),
                IsNullable = column.AllowDBNull ?? true,
                MaxLength = column.ColumnSize is > 0 and < int.MaxValue ? column.ColumnSize : null,
                NumericPrecision = column.NumericPrecision,
                NumericScale = column.NumericScale
            });
        }

        return columns;
    }

    private static string NormalizeDataTypeName(string? dataTypeName)
    {
        if (string.IsNullOrWhiteSpace(dataTypeName))
        {
            return "text";
        }

        var trimmed = dataTypeName.Trim();
        var dot = trimmed.LastIndexOf('.');
        return dot >= 0 && dot + 1 < trimmed.Length ? trimmed[(dot + 1)..] : trimmed;
    }

    private static ColumnInfo ResolveIntegerPrimaryKey(List<ColumnInfo> columns, string? requested)
    {
        var keyName = !string.IsNullOrWhiteSpace(requested)
            ? requested.Trim()
            : columns.FirstOrDefault(static col => PostgreSqlLayerPublishingService.IsDefaultPrimaryKeyName(col.Name))?.Name;
        if (string.IsNullOrWhiteSpace(keyName))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Primary key is required for a SQL query layer.");
        }

        var keyColumn = columns.FirstOrDefault(col =>
            string.Equals(col.Name, keyName, StringComparison.OrdinalIgnoreCase));
        if (keyColumn is null)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                $"Primary key field '{keyName}' was not found in the SQL query output.");
        }

        var keyType = PublishFieldTypePolicy.MapPostgresType(keyColumn.DataType);
        if (keyType is not (MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "Primary key must be an integer column.");
        }

        return keyColumn;
    }

    private static (ColumnInfo? Column, bool IsGeography) ResolveGeometryColumn(
        List<ColumnInfo> columns,
        string? requested)
    {
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var matched = columns.FirstOrDefault(col =>
                string.Equals(col.Name, requested.Trim(), StringComparison.OrdinalIgnoreCase));
            if (matched is null)
            {
                throw new LayerPublishingException(
                    LayerPublishingErrorKind.Validation,
                    $"Geometry column '{requested}' was not found in the SQL query output.");
            }

            if (!IsSpatialColumn(matched))
            {
                throw new LayerPublishingException(
                    LayerPublishingErrorKind.Validation,
                    $"Column '{matched.Name}' is not a PostGIS geometry or geography column.");
            }

            return (matched, matched.DataType.Equals("geography", StringComparison.OrdinalIgnoreCase));
        }

        var detected = columns.FirstOrDefault(IsSpatialColumn);
        return (detected, detected is not null && detected.DataType.Equals("geography", StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsSpatialColumn(ColumnInfo column)
        => column.DataType.Equals("geometry", StringComparison.OrdinalIgnoreCase) ||
           column.DataType.Equals("geography", StringComparison.OrdinalIgnoreCase);
}
