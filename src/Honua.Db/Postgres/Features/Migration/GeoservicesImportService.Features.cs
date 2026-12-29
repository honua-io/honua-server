// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Npgsql;
using NpgsqlTypes;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Migration;
using Honua.Db.Postgres.Features.FileImport;
using Honua.Db.Postgres.Features.Geometry;

namespace Honua.Db.Postgres.Features.Migration;

internal sealed partial class GeoservicesImportService
{
    private const int MaxReportedFailedObjectIds = 5;

    private async Task<InsertFeaturesResult> InsertFeaturesAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        string schemaName,
        string tableName,
        GeoservicesLayerInfo layerInfo,
        GeoServicesSourceFeature[] features,
        FeatureInsert insert,
        CancellationToken cancellationToken)
    {
        var deferred = new List<GeoServicesSourceFeature>();
        cancellationToken.ThrowIfCancellationRequested();
        var inserted = 0;
        var failed = 0;
        string? firstError = null;
        string? firstFailureReason = null;
        var higherDimensionCount = 0;
        var failedObjectIds = new List<long>();

        // Build insert statement. Column names follow the same mapping as CREATE TABLE so a
        // source OBJECTID/GEOM attribute, or two names that sanitize identically, cannot collide
        // with the surrogate key or with each other. Attribute values are still read by source name.
        var columnMap = GeoservicesImportColumns.Map(layerInfo);
        var fields = columnMap.Columns.Select(column => column.Field).ToArray();
        var hasGeometry = !string.IsNullOrEmpty(layerInfo.GeometryType);
        var sourceObjectIdField = layerInfo.Fields.FirstOrDefault(f => f.IsObjectId)?.Name;
        var objectIdMap = new Dictionary<long, long>(features.Length);
        var absentGeometryTargetIds = new HashSet<long>();
        var unconvertedGeometryTargetIds = new HashSet<long>();
        var invalidSourceGeometryTargetIds = new HashSet<long>();

        var columnList = new List<string>(fields.Length + 2);
        columnList.AddRange(columnMap.Columns.Select(column => $"\"{column.ColumnName}\""));
        if (hasGeometry)
        {
            columnList.Add("geom");
        }

        // The source OBJECTID becomes the target object id, so ids held by apps and work orders keep resolving to
        // the same features. A row without one is deferred to InsertDeferredFeaturesAsync, so it never takes a source id.
        var objectIdSequence = sourceObjectIdField is null
            ? null
            : await ReadObjectIdSequenceAsync(transaction, (schemaName, tableName), cancellationToken);
        if (objectIdSequence is not null)
        {
            columnList.Add(FieldNames.ObjectId);
        }

        var columnNames = string.Join(", ", columnList);

        var parameterPlaceholders = string.Join(", ", fields.Select((_, i) => $"@p{i}"));
        if (hasGeometry)
        {
            // A geometry-only layer has no attribute placeholders. Appending with a comma
            // would emit VALUES (, geom-expr), which PostgreSQL rejects.
            var geometryExpression = BuildGeometryInsertExpression(layerInfo.GeometryType, insert.TargetSrid);
            parameterPlaceholders = parameterPlaceholders.Length == 0
                ? geometryExpression
                : $"{parameterPlaceholders}, {geometryExpression}";
        }

        if (objectIdSequence is not null)
        {
            const string objectIdExpression = "COALESCE(@source_objectid, nextval(@objectid_sequence::regclass))";
            parameterPlaceholders = parameterPlaceholders.Length == 0
                ? objectIdExpression
                : $"{parameterPlaceholders}, {objectIdExpression}";
        }

        // Classify the source geometry, not the geometry stored after ST_MakeValid. A repaired
        // polygon remains an inherited source defect or an unrepaired rewrite.
        var sourceValidity = hasGeometry
            ? ", CASE WHEN @geom IS NULL THEN NULL ELSE ST_IsValid(ST_GeomFromEWKB(@geom)) END"
            : string.Empty;
        var insertSql =
            $"INSERT INTO {SqlIdentifier.QuoteIdentifier(schemaName)}.{SqlIdentifier.QuoteIdentifier(tableName)} ({columnNames}) VALUES ({parameterPlaceholders}) RETURNING {FieldNames.ObjectId}{sourceValidity}";

        // Create the command once, add parameters with placeholder values, and prepare
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = insertSql;
        cmd.Transaction = transaction;

        for (var i = 0; i < fields.Length; i++)
        {
            cmd.Parameters.AddWithValue($"p{i}", DBNull.Value);
        }

        if (hasGeometry)
        {
            cmd.Parameters.Add("geom", NpgsqlDbType.Bytea).Value = DBNull.Value;
        }

        if (objectIdSequence is not null)
        {
            cmd.Parameters.Add("source_objectid", NpgsqlDbType.Bigint).Value = DBNull.Value;
            cmd.Parameters.Add("objectid_sequence", NpgsqlDbType.Text).Value = objectIdSequence;
        }

        await cmd.PrepareAsync(cancellationToken);
        var generatedObjectIds = 0;

        // Each feature insert is wrapped in a savepoint so a single malformed row does not
        // abort the outer transaction (PostgreSQL error code 25P02 "current transaction is
        // aborted" poisons every subsequent command in the same transaction once any
        // statement fails). The savepoint rolls back the aborted sub-transaction, leaving
        // the outer transaction intact for the next feature and the final commit.
        var savepointName = $"sp_feat_{tableName.GetHashCode():x8}";

        foreach (var feature in features)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (objectIdSequence is not null && !insert.AssignMissingObjectIds
                && !TryReadSourceObjectId(feature, sourceObjectIdField!, out _))
            {
                deferred.Add(feature);
                continue;
            }

            // A failed SAVEPOINT has no row scope to roll back to.
            await transaction.SaveAsync(savepointName, cancellationToken).ConfigureAwait(false);
            try
            {
                var (sourceGeometryAbsent, sourceGeometryUnconverted, higherDimension) =
                    SetFeatureParameters(cmd, feature, new FeatureRowShape(fields, layerInfo, tableName) { TargetSrid = insert.TargetSrid });
                higherDimensionCount += higherDimension ? 1 : 0;

                if (objectIdSequence is not null)
                {
                    var sourceObjectIdRead = TryReadSourceObjectId(feature, sourceObjectIdField!, out var sourceObjectId);
                    cmd.Parameters["source_objectid"].Value = sourceObjectIdRead ? sourceObjectId : DBNull.Value;
                    generatedObjectIds += sourceObjectIdRead ? 0 : 1;
                }

                long? insertedId = null;
                bool? sourceGeometryValid = null;
                await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false) && !reader.IsDBNull(0))
                    {
                        insertedId = Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture);
                        if (hasGeometry && !reader.IsDBNull(1))
                        {
                            sourceGeometryValid = reader.GetBoolean(1);
                        }
                    }
                }

                inserted++;

                if (insertedId is { } targetFeatureId)
                {
                    if (sourceGeometryAbsent)
                    {
                        absentGeometryTargetIds.Add(targetFeatureId);
                    }
                    else if (sourceGeometryUnconverted)
                    {
                        unconvertedGeometryTargetIds.Add(targetFeatureId);
                    }
                    else if (sourceGeometryValid == false)
                    {
                        invalidSourceGeometryTargetIds.Add(targetFeatureId);
                    }

                    if (sourceObjectIdField is not null
                        && TryReadSourceObjectId(feature, sourceObjectIdField, out var sourceOid))
                    {
                        objectIdMap[sourceOid] = targetFeatureId;
                    }
                }
            }
            // Intentionally broad: per-feature insert failure; roll back to the savepoint so the
            // outer transaction is not poisoned by the 25P02 aborted-transaction state. Use
            // CancellationToken.None: if the caller's token has been cancelled we still need to
            // clean up the transaction state.
            catch (Exception ex) when (ex is not OutOfMemoryException
                && !(ex is OperationCanceledException && cancellationToken.IsCancellationRequested))
            {
                await transaction.RollbackAsync(savepointName, CancellationToken.None).ConfigureAwait(false);
                firstError ??= ex is InvalidDataException ? ex.Message : "Feature import failed.";
                firstFailureReason ??= DescribeFeatureInsertFailure(ex);
                var failedSourceObjectId = RecordFailedSourceObjectId(
                    feature, sourceObjectIdField, failedObjectIds);
                Log.FeatureInsertFailed(_logger, tableName, failedSourceObjectId, ex);
                failed++;
            }

            // Reusing a name only shadows an older savepoint. RELEASE is required
            // after both success and ROLLBACK TO so subtransaction locks stay bounded.
            // Finish this cleanup even if cancellation arrived after the row insert;
            // the caller still owns rollback of the outer import transaction.
            await transaction.ReleaseAsync(savepointName, CancellationToken.None).ConfigureAwait(false);
        }

        if (firstError is not null)
        {
            Log.FeatureInsertFailures(_logger, failed, firstError);
        }

        if (higherDimensionCount > 0)
        {
            Log.HigherDimensionGeometryDetected(_logger, higherDimensionCount, tableName);
        }

        return new InsertFeaturesResult(
            inserted,
            failed,
            objectIdMap,
            firstFailureReason,
            absentGeometryTargetIds,
            unconvertedGeometryTargetIds,
            invalidSourceGeometryTargetIds)
        {
            GeneratedObjectIds = generatedObjectIds,
            Deferred = deferred,
            FailedObjectIds = failedObjectIds
        };
    }

    private static string RecordFailedSourceObjectId(
        GeoServicesSourceFeature feature,
        string? sourceObjectIdField,
        List<long> failedObjectIds)
    {
        if (sourceObjectIdField is null
            || !TryReadSourceObjectId(feature, sourceObjectIdField, out var sourceOid))
        {
            return "<none>";
        }

        if (failedObjectIds.Count < MaxReportedFailedObjectIds)
        {
            failedObjectIds.Add(sourceOid);
        }

        return sourceOid.ToString(CultureInfo.InvariantCulture);
    }

    private sealed record DeferredFeatures(
        NpgsqlTransaction Transaction, (string Schema, string Table) Target, GeoservicesLayerInfo Layer)
    {
        public required GeoServicesSourceFeature[] Features { get; init; }
        public required int TargetSrid { get; init; }
    }

    // Rows without a readable source OBJECTID are inserted once every source id is stored, after the sequence
    // has moved past the highest of them.
    private async Task<InsertFeaturesResult> InsertDeferredFeaturesAsync(DeferredFeatures deferred, CancellationToken cancellationToken)
    {
        await AdvanceObjectIdSequenceAsync(deferred.Transaction, deferred.Target, cancellationToken);
        return await InsertFeaturesAsync(
            deferred.Transaction.Connection!,
            deferred.Transaction,
            deferred.Target.Schema,
            deferred.Target.Table,
            deferred.Layer,
            deferred.Features,
            new FeatureInsert(deferred.TargetSrid) { AssignMissingObjectIds = true },
            cancellationToken);
    }

    private sealed record FeatureRowShape(GeoservicesFieldInfo[] Fields, GeoservicesLayerInfo Layer, string TableName)
    {
        public int TargetSrid { get; init; }

        public bool HasGeometry => !string.IsNullOrEmpty(Layer.GeometryType);
    }

    // Sets the attribute and geometry parameters for one feature. A present source geometry that cannot be
    // converted is still inserted as NULL so one bad shape does not drop the row, and the target id is recorded
    // as transfer loss rather than an inherited null.
    private (bool GeometryAbsent, bool GeometryUnconverted, bool HigherDimension) SetFeatureParameters(
        NpgsqlCommand cmd, GeoServicesSourceFeature feature, FeatureRowShape shape)
    {
        for (var i = 0; i < shape.Fields.Length; i++)
        {
            var field = shape.Fields[i];
            object? value = null;

            if (feature.Attributes?.TryGetValue(field.Name, out var jsonValue) == true)
            {
                value = ConvertJsonValue(jsonValue, field.Type);
            }

            cmd.Parameters[$"p{i}"].Value = value ?? DBNull.Value;
        }

        if (!shape.HasGeometry)
        {
            return (false, false, false);
        }

        if (!feature.Geometry.HasValue || IsEmptyPointGeometry(feature.Geometry.Value))
        {
            cmd.Parameters["geom"].Value = DBNull.Value;
            return (true, false, false);
        }

        var higherDimension = !shape.Layer.HasZ && HasHigherDimensionCoordinates(feature.Geometry.Value);
        var ewkb = ConvertGsrGeometryToEwkb(
            feature.Geometry.Value,
            new GeometryDimensions { HasZ = shape.Layer.HasZ, HasM = shape.Layer.HasM },
            shape.TargetSrid);
        if (ewkb is null)
        {
            Log.GeometryConversionFailed(_logger, shape.TableName);
        }

        cmd.Parameters["geom"].Value = ewkb ?? (object)DBNull.Value;
        return (false, ewkb is null, higherDimension);
    }

    private static async Task<string?> ReadObjectIdSequenceAsync(
        NpgsqlTransaction transaction, (string Schema, string Table) target, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT pg_get_serial_sequence(@relation, @column)", transaction.Connection, transaction);
        command.Parameters.AddWithValue(
            "relation", $"{SqlIdentifier.QuoteIdentifier(target.Schema)}.{SqlIdentifier.QuoteIdentifier(target.Table)}");
        command.Parameters.AddWithValue("column", FieldNames.ObjectId);
        return await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
    }

    // Source object ids are written explicitly, so the sequence is moved past the highest one for later edits.
    private static async Task AdvanceObjectIdSequenceAsync(
        NpgsqlTransaction transaction, (string Schema, string Table) target, CancellationToken cancellationToken)
    {
        var relation = $"{SqlIdentifier.QuoteIdentifier(target.Schema)}.{SqlIdentifier.QuoteIdentifier(target.Table)}";
        await using var command = new NpgsqlCommand(
            $"""
            SELECT setval(sequence_name, GREATEST(highest, 1), highest IS NOT NULL)
            FROM (SELECT pg_get_serial_sequence(@relation, @column) AS sequence_name,
                         (SELECT max({FieldNames.ObjectId}) FROM {relation}) AS highest) AS target
            WHERE sequence_name IS NOT NULL
            """,
            transaction.Connection,
            transaction);
        command.Parameters.AddWithValue("relation", relation);
        command.Parameters.AddWithValue("column", FieldNames.ObjectId);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool TryReadSourceObjectId(
        GeoServicesSourceFeature feature,
        string sourceObjectIdField,
        out long sourceObjectId)
    {
        sourceObjectId = 0;
        if (feature.Attributes is null)
        {
            return false;
        }

        if (!feature.Attributes.TryGetValue(sourceObjectIdField, out var element))
        {
            return false;
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Number:
                if (element.TryGetInt64(out var int64))
                {
                    sourceObjectId = int64;
                    return true;
                }

                if (element.TryGetDouble(out var dbl) && !double.IsNaN(dbl) && !double.IsInfinity(dbl))
                {
                    sourceObjectId = (long)dbl;
                    return true;
                }

                return false;

            case JsonValueKind.String:
                return long.TryParse(
                    element.GetString(),
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out sourceObjectId);

            default:
                return false;
        }
    }

    internal readonly record struct InsertFeaturesResult(
        int Inserted,
        int Failed,
        Dictionary<long, long> ObjectIdMap,
        string? FirstFailureReason = null,
        HashSet<long>? AbsentGeometryTargetIds = null,
        HashSet<long>? UnconvertedGeometryTargetIds = null,
        HashSet<long>? InvalidSourceGeometryTargetIds = null)
    {
        public int GeneratedObjectIds { get; init; }

        public IReadOnlyList<GeoServicesSourceFeature> Deferred { get; init; } = [];

        public IReadOnlyList<long> FailedObjectIds { get; init; } = [];
    }

    private sealed record FeatureInsert(int TargetSrid)
    {
        public bool AssignMissingObjectIds { get; init; }
    }

    private static string BuildGeometryInsertExpression(string? geometryType, int targetSrid)
    {
        const string geometry = "ST_GeomFromEWKB(@geom)";
        return geometryType?.ToUpperInvariant() switch
        {
            "ESRIGEOMETRYPOLYGON" => $"ST_Multi(ST_CollectionExtract({GeometryRepairSql.RepairedWhenInvalid(geometry)}, 3))",
            "ESRIGEOMETRYPOLYLINE" => $"ST_Multi(ST_CollectionExtract({GeometryRepairSql.RepairedWhenInvalid(geometry)}, 2))",
            _ => geometry
        };
    }

    private static object? ConvertJsonValue(JsonElement element, string esriType)
    {
        if (element.ValueKind == JsonValueKind.Null)
            return null;

        return esriType.ToUpperInvariant() switch
        {
            "ESRIFIELDTYPEOID" or "ESRIFIELDTYPEBIGINTEGER" =>
                element.ValueKind == JsonValueKind.Number ? element.GetInt64() : null,

            "ESRIFIELDTYPEINTEGER" or "ESRIFIELDTYPESMALLINTEGER" =>
                element.ValueKind == JsonValueKind.Number ? element.GetInt32() : null,

            "ESRIFIELDTYPEDOUBLE" or "ESRIFIELDTYPESINGLE" =>
                element.ValueKind == JsonValueKind.Number ? element.GetDouble() : null,

            "ESRIFIELDTYPESTRING" =>
                element.ValueKind == JsonValueKind.String ? element.GetString() : element.ToString(),

            "ESRIFIELDTYPEDATE" =>
                element.ValueKind == JsonValueKind.Number
                    && element.TryGetInt64(out var milliseconds)
                    && milliseconds is >= ExactAttributeValues.MinEpochMilliseconds and <= ExactAttributeValues.MaxUtcEpochMilliseconds
                    ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds)
                    : null,

            "ESRIFIELDTYPEDATEONLY" =>
                element.ValueKind == JsonValueKind.String
                    && DateOnly.TryParseExact(element.GetString(), "yyyy-MM-dd", CultureInfo.InvariantCulture,
                        DateTimeStyles.None, out var dateOnly)
                    ? dateOnly
                    : throw new FormatException("Date-only fields require an ISO calendar date (yyyy-MM-dd)."),

            "ESRIFIELDTYPEGUID" or "ESRIFIELDTYPEGLOBALID" =>
                element.ValueKind == JsonValueKind.String && Guid.TryParse(element.GetString(), out var guid)
                    ? guid
                    : null,

            "ESRIFIELDTYPEBLOB" or "ESRIFIELDTYPERASTER" =>
                element.ValueKind == JsonValueKind.String
                    ? DecodeBinaryValue(element.GetString())
                    : null,

            _ => element.ValueKind == JsonValueKind.String ? element.GetString() : element.ToString()
        };
    }

    private static byte[]? DecodeBinaryValue(string? value)
    {
        if (value is null)
            return null;

        return Convert.FromBase64String(value);
    }
}
