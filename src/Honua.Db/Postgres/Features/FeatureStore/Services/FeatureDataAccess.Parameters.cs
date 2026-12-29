// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

internal sealed partial class FeatureDataAccess
{
    private static void AddQueryParameters(NpgsqlCommand command, FeatureQuery query, int layerId, List<object> whereParameters)
    {
        var parameterIndex = 0;
        AddParameterValue(command, ref parameterIndex, layerId);

        if (query.SpatialFilter is { SpatialRelationship: SpatialRelationship.NearestNeighbor } filter)
        {
            AddKnnQueryParameters(command, query, new KnnQueryBinding(filter, whereParameters, parameterIndex));
            return;
        }

        // Non-KNN `returnDistance` queries project a runtime distance column in the SELECT
        // clause whose geometry parameter is appended to the WHERE-parameter list by the
        // select-clause builder itself (see FeatureQueryBuilder select clauses). It is bound
        // here as part of AddWhereParameters in positional order, so no separate add is
        // needed — and count/objectIds/optimized builders that omit the distance column also
        // omit the parameter, keeping the binding self-consistent across query shapes.
        AddWhereParameters(command, whereParameters, ref parameterIndex);
        AddRegularPaginationParameters(command, query, ref parameterIndex);
        AddOffsetParameterIfEmitted(command, query, ref parameterIndex);
    }

    private readonly record struct KnnQueryBinding(
        SpatialFilter Filter,
        List<object> WhereParameters,
        int ParameterIndex);

    private static void AddKnnQueryParameters(
        NpgsqlCommand command,
        FeatureQuery query,
        KnnQueryBinding binding)
    {
        var parameterIndex = binding.ParameterIndex;
        if (binding.Filter.ReturnDistance && EmitsKnnDistanceSelect(command.CommandText))
        {
            // Distance geometry is used in SELECT before WHERE, so add it first.
            AddParameterValue(command, ref parameterIndex, binding.Filter.Geometry);
        }

        AddWhereParameters(command, binding.WhereParameters, ref parameterIndex);

        if (EmitsKnnOrdering(command.CommandText))
        {
            AddKnnParameters(command, binding.Filter, query, ref parameterIndex, includeDistanceGeometry: false);
        }
        else
        {
            AddRegularPaginationParameters(command, query, ref parameterIndex);
        }

        AddOffsetParameterIfEmitted(command, query, ref parameterIndex);
    }

    // Bind the OFFSET value only when the emitted SQL actually contains an OFFSET placeholder.
    // All current builders (including BuildProjectedPointQuery) append " OFFSET $n" when
    // query.Offset is set, so this guard exists to protect future query shapes that may emit
    // LIMIT without OFFSET (e.g. KNN queries that do not support paging). Gating on the
    // emitted text keeps every query shape self-consistent without requiring callers to know
    // which shapes support offset paging.
    private static bool EmitsKnnDistanceSelect(string sql)
        => sql.Contains($" as {FeatureQueryEncoding.InternalDistanceColumn}", StringComparison.OrdinalIgnoreCase);

    private static bool EmitsKnnOrdering(string sql)
        => sql.Contains("ORDER BY ST_Distance(", StringComparison.Ordinal)
           || sql.Contains(" <-> ", StringComparison.Ordinal);

    private static void AddOffsetParameterIfEmitted(NpgsqlCommand command, FeatureQuery query, ref int parameterIndex)
    {
        if (query.Offset.HasValue &&
            command.CommandText.Contains(" OFFSET $", StringComparison.Ordinal))
        {
            AddParameterValue(command, ref parameterIndex, query.Offset.Value);
        }
    }

    private static void AddWhereParameters(NpgsqlCommand command, List<object> whereParameters, ref int parameterIndex)
    {
        foreach (var param in whereParameters)
        {
            AddParameterValue(command, ref parameterIndex, param);
        }
    }



    private static void AddKnnParameters(
        NpgsqlCommand command,
        SpatialFilter filter,
        FeatureQuery query,
        ref int parameterIndex,
        bool includeDistanceGeometry = true)
    {
        if (includeDistanceGeometry && filter.ReturnDistance)
        {
            AddParameterValue(command, ref parameterIndex, filter.Geometry);
        }

        AddParameterValue(command, ref parameterIndex, filter.Geometry);

        var limit = query.ResolveNearestNeighborRowLimit();
        if (limit.HasValue)
        {
            AddParameterValue(command, ref parameterIndex, limit.Value);
        }
    }




    private static void AddRegularPaginationParameters(NpgsqlCommand command, FeatureQuery query, ref int parameterIndex)
    {
        if (query.Limit.HasValue &&
            command.CommandText.Contains(" LIMIT $", StringComparison.Ordinal))
        {
            AddParameterValue(command, ref parameterIndex, query.Limit.Value);
        }
    }

    private static void AddParameterValue(NpgsqlCommand command, ref int parameterIndex, object? value)
    {
        var parameterValue = NormalizeParameterValue(value);

        if (command.Parameters.Count > parameterIndex)
        {
            command.Parameters[parameterIndex].Value = parameterValue;
        }
        else
        {
            command.Parameters.AddWithValue(parameterValue);
        }

        parameterIndex++;
    }

    internal static object NormalizeParameterValue(object? value)
    {
        return value switch
        {
            null => DBNull.Value,
            DateTimeOffset dateTimeOffset => dateTimeOffset.ToUniversalTime(),
            // DateTimeOffset.UtcDateTime (used by temporal filters) yields a Kind=Unspecified
            // DateTime, which Npgsql refuses to bind to a timestamptz column -> HTTP 500 on
            // datetime-filtered tiles/extents. Force a UTC kind.
            DateTime dateTime => DateTime.SpecifyKind(
                dateTime.Kind == DateTimeKind.Local ? dateTime.ToUniversalTime() : dateTime,
                DateTimeKind.Utc),
            _ => value
        };
    }
}
