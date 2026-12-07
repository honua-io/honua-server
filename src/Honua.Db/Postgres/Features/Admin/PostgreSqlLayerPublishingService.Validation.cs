// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.
//
// Partial: Publish validation pipeline.
//
// Holds the validation helpers invoked by ValidateTableForPublishAsync / PublishLayerAsync —
// per-axis resolvers for selected columns, geometry column/type, primary key and SRID;
// geometry-health inspection; existing-layer conflict detection; the
// TablePublishValidationCheck factory (Pass/Warning/Error); and the assembly/throw helpers
// that translate a validation result into either a public report or a typed
// LayerPublishingException. Isolated here because validation is read-only against the source
// table and easier to reason about apart from the SQL-mutating publish path.

using System.Globalization;
using Honua.Core.Queries.Filters;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

internal sealed partial class PostgreSqlLayerPublishingService
{
    private static List<ColumnInfo> ResolveSelectedColumnsForValidation(
        List<ColumnInfo> columns,
        IReadOnlyList<string> selected,
        List<TablePublishValidationCheck> checks)
    {
        if (selected == null || selected.Count == 0)
        {
            return columns.Where(column => !column.IsInternalImportColumn).ToList();
        }

        var lookup = columns.ToDictionary(c => c.Name, StringComparer.OrdinalIgnoreCase);
        var result = new List<ColumnInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var field in selected)
        {
            if (string.IsNullOrWhiteSpace(field))
            {
                continue;
            }

            if (!lookup.TryGetValue(field.Trim(), out var column))
            {
                checks.Add(Error(
                    "selected-field",
                    $"Field '{field}' was not found on the source table.",
                    field,
                    null));
                continue;
            }

            if (seen.Add(column.Name))
            {
                result.Add(column);
            }
        }

        return result;
    }

    private static string? ResolveGeometryColumnForValidation(
        TableInfo tableInfo,
        string? requestedGeometryColumn,
        List<TablePublishValidationCheck> checks)
    {
        var discoveredGeometryColumn = tableInfo.GeometryColumn;
        var geometryColumn = string.IsNullOrWhiteSpace(requestedGeometryColumn)
            ? discoveredGeometryColumn
            : requestedGeometryColumn.Trim();

        if (string.IsNullOrWhiteSpace(discoveredGeometryColumn))
        {
            checks.Add(string.IsNullOrWhiteSpace(requestedGeometryColumn)
                ? Pass("geometry-column", "Attribute-only table has no geometry column.")
                : Error("geometry-column", "Source table does not expose the requested geometry column."));
            return geometryColumn;
        }

        if (string.IsNullOrWhiteSpace(geometryColumn))
        {
            checks.Add(Error("geometry-column", "Geometry column is required.", discoveredGeometryColumn, null));
            return geometryColumn;
        }

        if (!geometryColumn.Equals(discoveredGeometryColumn, StringComparison.OrdinalIgnoreCase))
        {
            checks.Add(Error(
                "geometry-column",
                "Requested geometry column does not match the discovered PostGIS geometry column.",
                discoveredGeometryColumn,
                geometryColumn));
            return geometryColumn;
        }

        checks.Add(Pass("geometry-column", $"Geometry column '{discoveredGeometryColumn}' exists."));
        return discoveredGeometryColumn;
    }

    private static string? ResolveGeometryTypeForValidation(
        TableInfo tableInfo,
        List<TablePublishValidationCheck> checks)
    {
        if (string.IsNullOrWhiteSpace(tableInfo.GeometryColumn))
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(tableInfo.GeometryType))
        {
            checks.Add(Error("geometry-type", "Source table does not report a geometry type."));
            return null;
        }

        try
        {
            var normalized = NormalizeGeometryType(tableInfo.GeometryType);
            checks.Add(Pass("geometry-type", $"Geometry type '{normalized}' is supported."));
            return normalized;
        }
        catch (LayerPublishingException)
        {
            checks.Add(Error(
                "geometry-type",
                $"Geometry type '{tableInfo.GeometryType}' is not supported.",
                null,
                tableInfo.GeometryType));
            return tableInfo.GeometryType;
        }
    }

    private static string? ResolvePrimaryKeyForValidation(
        List<ColumnInfo> columns,
        List<ColumnInfo> selectedColumns,
        string? requestedPrimaryKey,
        bool managedStore,
        List<TablePublishValidationCheck> checks)
    {
        var primaryKeyName = ResolvePrimaryKeyName(selectedColumns, requestedPrimaryKey);
        if (managedStore)
        {
            return ResolveManagedSourceKeyForValidation(columns, requestedPrimaryKey, primaryKeyName, checks);
        }

        if (string.IsNullOrWhiteSpace(primaryKeyName))
        {
            checks.Add(Error(
                "primary-key",
                "Primary key is required. Select an integer source column or choose an object id strategy."));
            return null;
        }

        var primaryKeyColumn = selectedColumns.FirstOrDefault(col =>
            string.Equals(col.Name, primaryKeyName, StringComparison.OrdinalIgnoreCase));
        if (primaryKeyColumn == null)
        {
            var existsInTable = columns.Any(col =>
                string.Equals(col.Name, primaryKeyName, StringComparison.OrdinalIgnoreCase));
            checks.Add(Error(
                "primary-key",
                existsInTable
                    ? $"Primary key field '{primaryKeyName}' must be included in selected fields."
                    : $"Primary key field '{primaryKeyName}' was not found on the source table.",
                primaryKeyName,
                existsInTable ? "not selected" : null));
            return primaryKeyName;
        }

        var primaryKeyType = MapPostgresType(primaryKeyColumn.DataType);
        if (primaryKeyType is not MetadataV2FieldType.Integer and not MetadataV2FieldType.BigInteger)
        {
            checks.Add(Error(
                "primary-key-type",
                "Primary key must be an integer column.",
                "Integer or BigInteger",
                primaryKeyColumn.DataType));
            return primaryKeyColumn.Name;
        }

        checks.Add(Pass("primary-key", $"Primary key column '{primaryKeyColumn.Name}' is publishable."));
        return primaryKeyColumn.Name;
    }

    private readonly record struct SourceSridEvidence(int? DeclaredSrid, int? RequestedSrid, GeometryHealth? Rows);

    // A column without a declared SRID (a view over ST_Transform, CREATE TABLE AS) takes the one
    // SRID its rows carry, else the SRID the request states.
    private static int? ResolveSourceSridForValidation(
        SourceSridEvidence evidence,
        List<TablePublishValidationCheck> checks)
    {
        if (evidence.DeclaredSrid is > 0)
        {
            checks.Add(Pass("source-srid", $"Source table SRID is {evidence.DeclaredSrid.Value}."));
            return evidence.DeclaredSrid;
        }

        if (evidence.Rows is { MinSrid: { } rowSrid } rows && rows.MaxSrid == rowSrid)
        {
            checks.Add(Pass(
                "source-srid",
                $"Source column declares no SRID; its rows carry SRID {rowSrid.ToString(CultureInfo.InvariantCulture)}."));
            return rowSrid;
        }

        if (evidence.RequestedSrid is > 0)
        {
            checks.Add(Warning(
                "source-srid",
                $"Source column declares no SRID; using the requested SRID {evidence.RequestedSrid.Value.ToString(CultureInfo.InvariantCulture)}.",
                null,
                "0"));
            return evidence.RequestedSrid;
        }

        checks.Add(Error(
            "source-srid",
            "Source column declares no SRID and its rows carry none. Send 'srid' with the publish request, " +
            "or declare the column as geometry(<type>, <srid>).",
            null,
            evidence.DeclaredSrid?.ToString(CultureInfo.InvariantCulture)));
        return null;
    }

    // The snapshot copy stamps untagged rows with the layer SRID, so coordinates whose SRID comes
    // only from the request cannot be reprojected into a service that uses a different one.
    private static void AddUntaggedReprojectionCheck(
        SourceSridEvidence evidence,
        int? targetSrid,
        List<TablePublishValidationCheck> checks)
    {
        var rowsUntagged = evidence.DeclaredSrid is not > 0 && evidence.Rows is { MinSrid: null };
        if (!rowsUntagged || evidence.RequestedSrid is not { } assumed || targetSrid is not { } target || assumed == target)
        {
            return;
        }

        checks.Add(Error(
            "source-srid",
            $"Source rows carry no SRID; they publish only in the requested SRID {assumed.ToString(CultureInfo.InvariantCulture)}, " +
            $"not into a service in SRID {target.ToString(CultureInfo.InvariantCulture)}. Use a service in that SRID or tag the geometries.",
            target.ToString(CultureInfo.InvariantCulture),
            assumed.ToString(CultureInfo.InvariantCulture)));
    }

    private static int? ResolveTargetSridForValidation(
        int? tableSrid,
        int? serviceSrid,
        int? requestedTargetSrid,
        List<TablePublishValidationCheck> checks)
    {
        var targetSrid = serviceSrid ?? requestedTargetSrid ?? tableSrid;
        if (targetSrid is null or <= 0)
        {
            checks.Add(Error(
                "target-srid",
                "Target SRID could not be resolved from the request, service, or source table."));
            return targetSrid;
        }

        checks.Add(Pass("target-srid", $"Target SRID is {targetSrid.Value}."));

        if (serviceSrid.HasValue && requestedTargetSrid.HasValue && requestedTargetSrid.Value != serviceSrid.Value)
        {
            checks.Add(Warning(
                "service-srid-authoritative",
                "Existing service projection overrides the requested target SRID.",
                serviceSrid.Value.ToString(CultureInfo.InvariantCulture),
                requestedTargetSrid.Value.ToString(CultureInfo.InvariantCulture)));
        }

        if (tableSrid is > 0 && tableSrid.Value != targetSrid.Value)
        {
            checks.Add(Warning(
                "source-srid-transform",
                "Source geometries will be transformed to the target service projection during publish.",
                targetSrid.Value.ToString(CultureInfo.InvariantCulture),
                tableSrid.Value.ToString(CultureInfo.InvariantCulture)));
        }

        return targetSrid;
    }

    private static void AddGeometryHealthChecks(
        GeometryHealth? health,
        List<TablePublishValidationCheck> checks,
        bool allowEmptyTable)
    {
        if (health is not { } value)
        {
            checks.Add(Warning(
                "geometry-scan",
                "Geometry checks did not finish in time, so validity, geometry types and SRIDs were not verified."));
            return;
        }

        if (value.FeatureCount == 0 && !allowEmptyTable)
        {
            checks.Add(Error("feature-count", "Source table is empty."));
        }
        else
        {
            checks.Add(Pass(
                "feature-count",
                $"Source table contains {value.FeatureCount.ToString(CultureInfo.InvariantCulture)} row(s)."));
        }

        if (value.NullGeometryCount > 0)
        {
            checks.Add(Warning(
                "null-geometries",
                "Some source rows have NULL geometry and will publish without geometry.",
                "0",
                value.NullGeometryCount.ToString(CultureInfo.InvariantCulture)));
        }

        if (value.DistinctGeometryTypeCount > 1)
        {
            checks.Add(Error(
                "mixed-geometry",
                "Source table contains mixed geometry types.",
                "1",
                value.DistinctGeometryTypeCount.ToString(CultureInfo.InvariantCulture)));
        }
        else if (value.DistinctGeometryTypeCount == 1)
        {
            checks.Add(Pass("mixed-geometry", "Source table uses a single geometry type."));
        }

        if (value.MinSrid.HasValue && value.MaxSrid.HasValue && value.MinSrid.Value != value.MaxSrid.Value)
        {
            checks.Add(Error(
                "mixed-srid",
                "Source table contains mixed geometry SRIDs.",
                value.MinSrid.Value.ToString(CultureInfo.InvariantCulture),
                value.MaxSrid.Value.ToString(CultureInfo.InvariantCulture)));
        }
    }

    private static TablePublishValidationResult BuildValidationResult(
        TablePublishValidationRequest request,
        string serviceName,
        TableInfo? tableInfo,
        ResolvedPublishValidation? resolved,
        GeometryHealth? geometryHealth,
        IReadOnlyCollection<TablePublishValidationCheck> checks,
        long? nonSpatialRowCount = null)
    {
        var hasErrors = checks.Any(check => check.Severity == SeverityError);
        var hasWarnings = checks.Any(check => check.Severity == SeverityWarning);

        return new TablePublishValidationResult
        {
            IsValid = !hasErrors,
            Status = hasErrors ? "invalid" : hasWarnings ? "warning" : "valid",
            Schema = request.Schema?.Trim() ?? string.Empty,
            Table = request.Table?.Trim() ?? string.Empty,
            ServiceName = serviceName,
            LayerName = request.LayerName,
            GeometryColumn = resolved?.GeometryColumn ?? request.GeometryColumn ?? tableInfo?.GeometryColumn,
            GeometryType = resolved?.GeometryType ?? tableInfo?.GeometryType,
            PrimaryKey = resolved?.PrimaryKey ?? request.PrimaryKey,
            ObjectIdStrategy = ResolveObjectIdStrategy(resolved?.PrimaryKey, checks),
            SourceSrid = resolved?.SourceSrid ?? tableInfo?.Srid,
            ServiceSrid = resolved?.ServiceSrid,
            TargetSrid = resolved?.TargetSrid,
            EstimatedRows = tableInfo?.EstimatedRows,
            FeatureCount = geometryHealth?.FeatureCount ?? nonSpatialRowCount,
            NullGeometryCount = geometryHealth?.NullGeometryCount,
            InvalidGeometryCount = geometryHealth?.InvalidGeometryCount,
            Fields = BuildValidationFields(
                tableInfo?.Columns ?? [], request.Fields, PublishFieldTypePolicy.ForValidation(request, tableInfo?.Columns ?? [])),
            Checks = checks.ToArray()
        };
    }

    private static void ThrowIfPublishValidationFailed(TablePublishValidationResult validation, bool createEditableCopy)
    {
        var errors = validation.Checks
            // A managed copy reads the existing source into a new managed layer.
            // Only that explicit operation may reuse an already published table;
            // all field, geometry, identity and target-binding checks still apply.
            .Where(check => check.Severity == SeverityError
                && (!createEditableCopy || check.Code != LayerConflictCheckCode))
            .ToArray();
        if (errors.Length == 0)
        {
            return;
        }

        var blockingError = errors.FirstOrDefault(check => check.Code != LayerConflictCheckCode);
        if (blockingError != null)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                BuildPublishValidationFailureMessage(blockingError));
        }

        var conflictLayerId = errors
            .Where(static check => check.Code == LayerConflictCheckCode)
            .Select(static check =>
                int.TryParse(check.Actual, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : (int?)null)
            .FirstOrDefault(static layerId => layerId.HasValue);

        throw LayerPublishingException.ForPublishedSourceTable($"{validation.Schema}.{validation.Table}", conflictLayerId);
    }

    private static string BuildPublishValidationFailureMessage(TablePublishValidationCheck check)
        => $"Table validation failed ({check.Code}): {check.Message}";

    private static string ResolveObjectIdStrategy(
        string? primaryKey,
        IReadOnlyCollection<TablePublishValidationCheck> checks)
    {
        var hasPrimaryKeyError = checks.Any(check =>
            check.Severity == SeverityError &&
            check.Code is "primary-key" or "primary-key-type" or PrimaryKeyUniqueCheckCode);
        if (hasPrimaryKeyError)
        {
            return UnsupportedSourcePrimaryKeyObjectIdStrategy;
        }

        var hasPrimaryKeyPass = checks.Any(check =>
            check.Severity == SeverityPass && check.Code == "primary-key");
        if (!string.IsNullOrWhiteSpace(primaryKey) && hasPrimaryKeyPass)
        {
            return SourceIntegerPrimaryKeyObjectIdStrategy;
        }

        return UnresolvedObjectIdStrategy;
    }

    private static TablePublishValidationField[] BuildValidationFields(
        List<ColumnInfo> columns,
        IReadOnlyList<string> selected,
        PublishFieldTypePolicy typePolicy)
    {
        var selectedSet = selected == null || selected.Count == 0
            ? null
            : new HashSet<string>(
                selected.Where(field => !string.IsNullOrWhiteSpace(field)).Select(field => field.Trim()),
                StringComparer.OrdinalIgnoreCase);

        return columns
            .Select(column => new TablePublishValidationField
            {
                Name = column.Name,
                DataType = column.DataType,
                FieldType = typePolicy.Map(column.Name, column.DataType).ToString(),
                IsNullable = column.IsNullable,
                IsPrimaryKey = column.IsPrimaryKey,
                IsSelected = selectedSet == null ? !column.IsInternalImportColumn : selectedSet.Contains(column.Name),
                MaxLength = column.MaxLength
            })
            .ToArray();
    }

    private async Task AddExistingLayerCheckAsync(
        NpgsqlConnection connection,
        string schema,
        string table,
        List<TablePublishValidationCheck> checks,
        CancellationToken cancellationToken,
        NpgsqlTransaction? transaction = null)
    {
        if (!await HonuaTableExistsAsync(connection, "layers", cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var sql = $"""
            SELECT layer_id
            FROM {LayersTable}
            WHERE table_schema = @schema
              AND table_name = @table
            LIMIT 1;
            """;

        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("@schema", schema);
        command.Parameters.AddWithValue("@table", table);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (result == null || result == DBNull.Value)
        {
            checks.Add(Pass("layer-conflict", "No existing layer is mapped to this source table."));
            return;
        }

        checks.Add(Error(
            "layer-conflict",
            "A layer already exists for this source table.",
            null,
            Convert.ToString(result, CultureInfo.InvariantCulture)));
    }

    private static TablePublishValidationCheck Pass(
        string code,
        string message,
        string? expected = null,
        string? actual = null)
        => new()
        {
            Code = code,
            Severity = SeverityPass,
            Message = message,
            Expected = expected,
            Actual = actual
        };

    private static TablePublishValidationCheck Warning(
        string code,
        string message,
        string? expected = null,
        string? actual = null)
        => new()
        {
            Code = code,
            Severity = SeverityWarning,
            Message = message,
            Expected = expected,
            Actual = actual
        };

    private static TablePublishValidationCheck Error(
        string code,
        string message,
        string? expected = null,
        string? actual = null)
        => new()
        {
            Code = code,
            Severity = SeverityError,
            Message = message,
            Expected = expected,
            Actual = actual
        };

    private static bool IsGenericGeometryColumn(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var normalized = raw.Replace("_", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" ", string.Empty, StringComparison.OrdinalIgnoreCase)
            .ToUpperInvariant();
        if (normalized.EndsWith("ZM", StringComparison.Ordinal))
        {
            normalized = normalized[..^2];
        }
        else if (normalized.EndsWith('Z') || normalized.EndsWith('M'))
        {
            normalized = normalized[..^1];
        }

        return normalized == "GEOMETRY";
    }

    // A generic geometry column (geometry(Geometry, SRID)) publishes as its single sampled family
    // through the family view when no geometryType was given; mixed or empty samples require geometryType.
    private static string? ResolveGenericGeometryTypeForValidation(
        SourceRowInspection inspection,
        GeometryHealth? health,
        string? resolvedType)
    {
        if (!IsGenericGeometryColumn(inspection.TableInfo.GeometryType) ||
            !string.IsNullOrWhiteSpace(inspection.Request.GeometryType))
        {
            return resolvedType;
        }

        var inferredFamily = health?.SingleSampledFamily();
        if (inferredFamily is not null)
        {
            ApplyInferredGenericFamilyChecks(inspection, inferredFamily);
            return inferredFamily;
        }

        ApplyUnresolvedGenericFamilyError(inspection);
        return resolvedType;
    }

    private static void ApplyInferredGenericFamilyChecks(SourceRowInspection inspection, string inferredFamily)
    {
        var checks = inspection.Checks;
        ReplaceCheck(
            checks,
            "geometry-type",
            Pass("geometry-type", $"Inferred geometry type '{inferredFamily}' from generic geometry column."));
        if (!inspection.Request.ManagedStore &&
            !checks.Any(check => check.Code == "mixed-geometry" && check.Severity == SeverityWarning))
        {
            ReplaceCheck(
                checks,
                "mixed-geometry",
                Warning("mixed-geometry", $"Publishing only the {inferredFamily} rows from this generic geometry column."));
        }
    }

    private static void ApplyUnresolvedGenericFamilyError(SourceRowInspection inspection)
    {
        var checks = inspection.Checks;
        var mixedErrorIndex = checks.FindIndex(check => check.Code == "mixed-geometry" && check.Severity == SeverityError);
        if (mixedErrorIndex >= 0)
        {
            var existing = checks[mixedErrorIndex];
            checks[mixedErrorIndex] = Error(
                "mixed-geometry",
                "Source table contains mixed geometry types. Specify 'geometryType' (Point, LineString, or Polygon) to publish one family.",
                existing.Expected,
                existing.Actual);
            return;
        }

        ReplaceCheck(
            checks,
            "geometry-type",
            Error(
                "geometry-type",
                "Generic geometry column does not contain a single geometry family. Specify 'geometryType' (Point, LineString, or Polygon) with the publish request.",
                null,
                inspection.TableInfo.GeometryType));
    }

    private static void ReplaceCheck(List<TablePublishValidationCheck> checks, string code, TablePublishValidationCheck replacement)
    {
        var index = checks.FindIndex(check => check.Code == code);
        if (index >= 0)
        {
            checks[index] = replacement;
        }
        else
        {
            checks.Add(replacement);
        }
    }

    private static string? MixedGeometryFamily(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string normalized;
        try
        {
            normalized = NormalizeGeometryType(raw);
        }
        catch (LayerPublishingException)
        {
            return null;
        }

        return normalized switch
        {
            "Point" or "MultiPoint" => "Point",
            "LineString" or "MultiLineString" => "LineString",
            "Polygon" or "MultiPolygon" => "Polygon",
            _ => null
        };
    }

    // A requested family on a mixed table turns the mixed-geometry error into a warning
    // that names the rows that will publish, or a clearer error when there are none.
    private static void SelectGeometryFamily(
        GeometryHealth? health,
        List<TablePublishValidationCheck> checks,
        string? family)
    {
        var mixedIndex = checks.FindIndex(check => check.Code == "mixed-geometry" && check.Severity == SeverityError);
        if (family is null || health is not { } value || mixedIndex < 0)
        {
            return;
        }

        var rows = value.RowsOfFamily(family);
        checks[mixedIndex] = rows > 0
            ? Warning(
                "mixed-geometry",
                $"Publishing only the {family} rows ({rows.ToString(CultureInfo.InvariantCulture)}). Other geometry types remain in the source table.",
                "1",
                value.DistinctGeometryTypeCount.ToString(CultureInfo.InvariantCulture))
            : Error("mixed-geometry", $"Source table has no {family} geometries to publish.", family, "0");
    }

    private static GeometryFamilyView? GeometryFamilyViewFor(
        TablePublishValidationResult validation,
        string? requestedType)
    {
        var selected = validation.Checks.Any(check => check.Code == "mixed-geometry" && check.Severity == SeverityWarning);
        if (!selected)
        {
            return null;
        }

        var family = MixedGeometryFamily(requestedType);
        if (family is null || string.IsNullOrWhiteSpace(validation.GeometryColumn))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                "A geometry column and type are required when the source table mixes geometry types.");
        }

        return new GeometryFamilyView
        {
            Schema = validation.Schema,
            SourceTable = validation.Table,
            GeometryColumn = validation.GeometryColumn,
            Family = family
        };
    }

    // Returns the view to publish as the layer's table and the geometry type it declares.
    // Concurrent first publishes of one family would race on CREATE VIEW, so the view's
    // publish lock is taken first; the publish path takes it again, which is a no-op.
    private async Task<(string Table, string GeometryType)> PrepareGeometryFamilyViewAsync(
        NpgsqlTransaction transaction,
        GeometryFamilyView view,
        CancellationToken cancellationToken)
    {
        await AcquireLayerPublishLockAsync(transaction.Connection!, transaction, view.Schema, view.ViewName, cancellationToken)
            .ConfigureAwait(false);
        var table = await CreateGeometryFamilyViewAsync(transaction, view, cancellationToken).ConfigureAwait(false);
        return (table, await DeclaredFamilyTypeAsync(transaction, view, cancellationToken).ConfigureAwait(false));
    }

    private static async Task<string> CreateGeometryFamilyViewAsync(
        NpgsqlTransaction transaction,
        GeometryFamilyView view,
        CancellationToken cancellationToken)
    {
        var connection = transaction.Connection!;
        if (!IsSafeIdentifier(view.ViewName) ||
            await GeometryFamilyViews.NameTakenByOtherAsync(
                new GeometryFamilyViews.TableScope
                {
                    Connection = connection,
                    Transaction = transaction,
                    Schema = view.Schema,
                    Table = view.SourceTable
                },
                view.ViewName,
                cancellationToken).ConfigureAwait(false))
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                $"Table '{view.SourceTable}' cannot carry the per-type view name '{view.ViewName}'; rename the table.");
        }

        var sql = GeometryFamilyViews.CreateSql(
            view.Schema, view.SourceTable, new GeometryFamilyViews.FamilyFilter(view.Family, view.GeometryColumn));
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        try
        {
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                $"Publishing one geometry type needs permission to create a view in schema '{view.Schema}'.");
        }

        return view.ViewName;
    }

    // A family view that serves any multi-part row declares the Multi type.
    private static async Task<string> DeclaredFamilyTypeAsync(
        NpgsqlTransaction transaction,
        GeometryFamilyView view,
        CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT EXISTS (
                SELECT 1
                FROM {SqlIdentifier.QuoteIdentifier(view.Schema)}.{SqlIdentifier.QuoteIdentifier(view.ViewName)}
                WHERE GeometryType({SqlIdentifier.QuoteIdentifier(view.GeometryColumn)}) LIKE 'MULTI%')
            """;
        await using var command = new NpgsqlCommand(sql, transaction.Connection, transaction);
        var hasMulti = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is true;
        return hasMulti ? "Multi" + view.Family : view.Family;
    }

    private static string NormalizeGeometryType(string raw)
    {
        if (Enum.TryParse<GeometryType>(raw, true, out var parsed))
        {
            return parsed.ToString();
        }

        var normalized = raw.Replace("_", string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace(" ", string.Empty, StringComparison.OrdinalIgnoreCase)
            .ToUpperInvariant();

        // PostGIS discovery may include an ordinate suffix (notably POINTM).
        // The canonical geometry type describes topology; HasZ/HasM are carried
        // separately in the publication metadata.
        if (normalized.EndsWith("ZM", StringComparison.Ordinal))
            normalized = normalized[..^2];
        else if (normalized.EndsWith('Z') || normalized.EndsWith('M'))
            normalized = normalized[..^1];

        var mapped = normalized switch
        {
            "POINT" => GeometryType.Point,
            "MULTIPOINT" => GeometryType.MultiPoint,
            "LINESTRING" => GeometryType.LineString,
            "MULTILINESTRING" => GeometryType.MultiLineString,
            "POLYGON" => GeometryType.Polygon,
            "MULTIPOLYGON" => GeometryType.MultiPolygon,
            "GEOMETRY" => GeometryType.GeometryCollection,
            "GEOMETRYCOLLECTION" => GeometryType.GeometryCollection,
            _ => GeometryType.None
        };

        if (mapped == GeometryType.None)
        {
            throw new LayerPublishingException(
                LayerPublishingErrorKind.Validation,
                $"Unsupported geometry type '{raw}'.");
        }

        return mapped.ToString();
    }
}
