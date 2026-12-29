// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Globalization;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Features.Styling;

internal sealed record SecuredFeatureTable(
    IAdoNetDatabaseConnectionProvider ConnectionProvider,
    LayerReadSecurityResolver ReadSecurity,
    string? SchemaName);

internal sealed partial class PostgresFieldProfilingService : IFieldProfilingService
{
    private const int MaxSampleValues = 20;

    private const string JsonbNumberType = "'number'";

    private readonly IAdoNetDatabaseConnectionProvider _connectionProvider;
    private readonly ILogger<PostgresFieldProfilingService> _logger;
    private readonly LayerReadSecurityResolver _readSecurity;
    private readonly string _featuresTable;

    public PostgresFieldProfilingService(
        SecuredFeatureTable features,
        ILogger<PostgresFieldProfilingService> logger)
    {
        _connectionProvider = features.ConnectionProvider;
        _logger = logger;
        _readSecurity = features.ReadSecurity;
        _featuresTable = DatabaseSchema.GetFeaturesTableName(features.SchemaName);
    }

    public async Task<IReadOnlyList<FieldProfile>> ProfileFieldsAsync(
        int layerId,
        IReadOnlyList<MetadataV2Field> fields,
        int sampleLimit,
        CancellationToken cancellationToken = default)
    {
        FieldProfilingStarted(_logger, layerId, fields.Count);
        var sw = Stopwatch.StartNew();

        var profiles = new List<FieldProfile>(fields.Count);

        var maskedFields = await _readSecurity.ResolveMaskedFieldsAsync(layerId, cancellationToken).ConfigureAwait(false);
        var maskedSet = maskedFields.IsDefaultOrEmpty
            ? null
            : new HashSet<string>(maskedFields, StringComparer.OrdinalIgnoreCase);

        var rowFilter = await _readSecurity.ResolveEnforcedSqlFilterAsync(layerId, cancellationToken).ConfigureAwait(false);
        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);

        foreach (var field in fields)
        {
            if (maskedSet is not null && maskedSet.Contains(field.Name))
                continue;

            var profile = await ProfileSingleFieldAsync(
                connection, field, (layerId, sampleLimit, rowFilter), cancellationToken).ConfigureAwait(false);
            if (profile != null)
                profiles.Add(profile);
        }

        FieldProfilingCompleted(_logger, layerId, sw.Elapsed.TotalMilliseconds);
        return profiles;
    }

    public async Task<double[]> GetNumericValuesAsync(
        int layerId,
        string fieldName,
        int limit,
        CancellationToken cancellationToken = default)
    {
        if (!FeatureQueryBuilder.IsValidFieldName(fieldName))
            throw new ArgumentException($"Invalid field name: {fieldName}", nameof(fieldName));

        if (await IsFieldMaskedAsync(layerId, fieldName, cancellationToken).ConfigureAwait(false))
        {
            return [];
        }

        var rowFilter = await _readSecurity.ResolveEnforcedSqlFilterAsync(layerId, cancellationToken).ConfigureAwait(false);
        var sql = BuildNumericValuesSql(_featuresTable, fieldName, rowFilter);

        await using var connection = await _connectionProvider.OpenNpgsqlConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new NpgsqlCommand(sql, connection);
        BindSample(command, (layerId, limit, rowFilter));

        var values = new List<double>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (!reader.IsDBNull(0))
            {
                var val = reader.GetDouble(0);
                if (double.IsFinite(val))
                {
                    values.Add(val);
                }
            }
        }

        var result = values.ToArray();
        Array.Sort(result);
        return result;
    }

    private async Task<bool> IsFieldMaskedAsync(int layerId, string fieldName, CancellationToken cancellationToken)
    {
        var maskedFields = await _readSecurity.ResolveMaskedFieldsAsync(layerId, cancellationToken).ConfigureAwait(false);
        return !maskedFields.IsDefaultOrEmpty
            && maskedFields.Any(masked => string.Equals(masked, fieldName, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<FieldProfile?> ProfileSingleFieldAsync(
        NpgsqlConnection connection,
        MetadataV2Field field,
        (int LayerId, int Limit, SqlFragment? RowFilter) sample,
        CancellationToken cancellationToken)
    {
        if (!FeatureQueryBuilder.IsValidFieldName(field.Name))
            return null; // Skip fields with non-standard names

        var textPath = DatabaseSchema.BuildJsonPath(field.Name);
        var isNumeric = IsNumeric(field);

        var statsSql = BuildProfileStatsSql(_featuresTable, field, sample.RowFilter);

        await using var statsCmd = new NpgsqlCommand(statsSql, connection);
        BindSample(statsCmd, sample);

        long totalCount = 0, nonNullCount = 0, distinctCount = 0;
        double? minVal = null, maxVal = null, meanVal = null, stddevVal = null;

        await using (var reader = await statsCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                totalCount = reader.GetInt64(0);
                nonNullCount = reader.GetInt64(1);
                distinctCount = reader.GetInt64(2);

                if (isNumeric && reader.FieldCount > 3)
                {
                    if (!reader.IsDBNull(3) && reader.GetDouble(3) is var min && double.IsFinite(min)) minVal = min;
                    if (!reader.IsDBNull(4) && reader.GetDouble(4) is var max && double.IsFinite(max)) maxVal = max;
                    if (!reader.IsDBNull(5) && reader.GetDouble(5) is var mean && double.IsFinite(mean)) meanVal = mean;
                    if (!reader.IsDBNull(6) && reader.GetDouble(6) is var stddev && double.IsFinite(stddev)) stddevVal = stddev;
                }
            }
        }

        // Sample values query — bounded by sampleLimit, output capped at MaxSampleValues
        var sampleSql = $"""
            WITH sampled AS (
                SELECT {textPath} AS field_val
                FROM {_featuresTable}
                WHERE {SampledRowsSql(sample.RowFilter)}
                LIMIT $2
            )
            SELECT field_val AS val, COUNT(*) AS freq
            FROM sampled
            WHERE field_val IS NOT NULL
            GROUP BY 1
            ORDER BY 2 DESC
            LIMIT {MaxSampleValues}
            """;

        await using var sampleCmd = new NpgsqlCommand(sampleSql, connection);
        BindSample(sampleCmd, sample);

        var sampleValues = new List<SampleValue>();
        await using (var reader = await sampleCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (!reader.IsDBNull(0))
                {
                    sampleValues.Add(new SampleValue(
                        reader.GetString(0),
                        reader.GetInt64(1)));
                }
            }
        }

        return new FieldProfile
        {
            FieldName = field.Name,
            FieldType = field.Type.ToString(),
            TotalCount = totalCount,
            NullCount = totalCount - nonNullCount,
            DistinctCount = distinctCount,
            MinValue = minVal,
            MaxValue = maxVal,
            MeanValue = meanVal,
            StandardDeviation = stddevVal,
            SampleValues = sampleValues
        };
    }

    // The filter's own parameters follow the storage layer and the limit.
    private static string SampledRowsSql(SqlFragment? rowFilter)
    {
        var nextParameter = 3;
        var ofLayer = $"{DatabaseSchema.LayerIdColumn} = $1";
        return rowFilter is null
            ? ofLayer
            : $"{ofLayer} AND ({FeatureQueryBuilder.ConvertNamedParametersToPositional(rowFilter.Sql, ref nextParameter)})";
    }

    private static void BindSample(NpgsqlCommand command, (int LayerId, int Limit, SqlFragment? RowFilter) sample)
    {
        command.Parameters.Add(new NpgsqlParameter { Value = sample.LayerId });
        command.Parameters.Add(new NpgsqlParameter { Value = sample.Limit });
        foreach (var value in sample.RowFilter?.Parameters ?? [])
        {
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        }
    }

    internal static string BuildNumericValuesSql(string featuresTable, string fieldName, SqlFragment? rowFilter = null)
    {
        var textPath = DatabaseSchema.BuildJsonPath(fieldName);
        var jsonbPath = DatabaseSchema.BuildJsonbAccessor(fieldName);

        // Sample without ORDER BY to get a representative cross-section of the
        // distribution (storage order is a reasonable proxy for random sampling).
        // Sorting happens in-process after fetching so classification algorithms
        // see the full value range, not just the lowest N values.
        // Filter on jsonb_typeof = 'number' so only native JSONB numbers are
        // included, matching the tile guard's typeof == "number" check.
        return $"""
            SELECT ({textPath})::double precision AS val
            FROM {featuresTable}
            WHERE {SampledRowsSql(rowFilter)}
              AND jsonb_typeof({jsonbPath}) = {JsonbNumberType}
              AND ({textPath})::double precision NOT IN ('NaN'::double precision, 'Infinity'::double precision, '-Infinity'::double precision)
            LIMIT $2
            """;
    }

    private static bool IsNumeric(MetadataV2Field field)
        => field.Type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger
            or MetadataV2FieldType.Double or MetadataV2FieldType.Float or MetadataV2FieldType.Decimal;

    internal static string BuildProfileStatsSql(string featuresTable, MetadataV2Field field, SqlFragment? rowFilter = null)
    {
        var textPath = DatabaseSchema.BuildJsonPath(field.Name);
        var jsonbPath = DatabaseSchema.BuildJsonbAccessor(field.Name);

        // Build statistics query — CTE bounds the scan to sampleLimit rows.
        // Aggregates on the sample are approximate but sufficient for styling decisions.
        // Use jsonb_typeof to detect native JSONB numbers so that profiling only
        // treats values as numeric when they will also be native numbers on tiles
        // (ST_AsMVT preserves JSONB types). This keeps profiling aligned with
        // the MapLibre typeof == "number" guard in the generated expression.
        const string finiteNumberGuard = "NOT IN ('NaN'::double precision, 'Infinity'::double precision, '-Infinity'::double precision)";
        var numericAggregates = IsNumeric(field)
            ? $"""
               ,
                   MIN(CASE WHEN jsonb_typeof(field_jsonb) = {JsonbNumberType} AND (field_text)::double precision {finiteNumberGuard} THEN (field_text)::double precision END) AS min_val,
                   MAX(CASE WHEN jsonb_typeof(field_jsonb) = {JsonbNumberType} AND (field_text)::double precision {finiteNumberGuard} THEN (field_text)::double precision END) AS max_val,
                   AVG(CASE WHEN jsonb_typeof(field_jsonb) = {JsonbNumberType} AND (field_text)::double precision {finiteNumberGuard} THEN (field_text)::double precision END) AS mean_val,
                   STDDEV_SAMP(CASE WHEN jsonb_typeof(field_jsonb) = {JsonbNumberType} AND (field_text)::double precision {finiteNumberGuard} THEN (field_text)::double precision END) AS stddev_val
               """
            : "";

        return $"""
            WITH sampled AS (
                SELECT {textPath} AS field_text, {jsonbPath} AS field_jsonb
                FROM {featuresTable}
                WHERE {SampledRowsSql(rowFilter)}
                LIMIT $2
            )
            SELECT
                COUNT(*) AS total_count,
                COUNT(field_text) AS non_null_count,
                COUNT(DISTINCT field_text) AS distinct_count
                {numericAggregates}
            FROM sampled
            """;
    }

    [LoggerMessage(
        EventId = 4575,
        Level = LogLevel.Debug,
        Message = "Field profiling started for layer {LayerId}, {FieldCount} fields")]
    public static partial void FieldProfilingStarted(ILogger logger, int layerId, int fieldCount);

    [LoggerMessage(
        EventId = 4576,
        Level = LogLevel.Debug,
        Message = "Field profiling completed for layer {LayerId} in {ElapsedMs:F2}ms")]
    public static partial void FieldProfilingCompleted(ILogger logger, int layerId, double elapsedMs);
}
