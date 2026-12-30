// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;
using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Figures;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Infrastructure.Analytics;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Validation;

namespace Honua.Server.Features.Protocols.SpatialAnalytics;

internal static partial class SpatialAnalyticsRequestHandlers
{
    private static readonly string[] GeometryOutputNames =
        ["geometry", "clusterGeometry", "bufferGeometry", "cellGeometry"];

    private static readonly FrozenSet<string> ReservedSpatialJoinOutputNames =
        ReserveWithGeometryNames("objectId", "attributes", "matchCount");

    private static readonly FrozenSet<string> ReservedBufferDissolveOutputNames =
        ReserveWithGeometryNames("_inputCount", "featureCount");

    private static readonly FrozenSet<string> ReservedBufferPerFeatureOutputNames =
        ReserveWithGeometryNames("_inputCount", "objectId");

    private static readonly FrozenSet<string> ReservedClusterHullOutputNames =
        ReserveWithGeometryNames("_inputCount", "clusterId", "featureCount");

    private static FrozenSet<string> ReserveWithGeometryNames(params string[] outputNames)
        => outputNames.Concat(GeometryOutputNames).ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private sealed class SchemaFieldListValidation
    {
        public required string ParameterName { get; init; }
        public required string[] Fields { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public FrozenSet<string>? ReservedOutputNames { get; init; }
        public string? OperationName { get; init; }
    }

    private sealed class OutStatisticsValidation
    {
        public required MetadataV2Object Resource { get; init; }
        public required FrozenSet<string> ReservedOutputNames { get; init; }
        public required string OperationName { get; init; }
        public IReadOnlyCollection<string>? ConflictingOutputNames { get; init; }
    }

    private static bool IsAllowedAnalyticsField(MetadataV2Object resource, string fieldName)
    {
        if (resource.IsHiddenSchemaField(fieldName))
        {
            return false;
        }

        if (string.Equals(fieldName, FieldNames.ObjectId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return resource.SchemaFields.Count == 0 || resource.FindVisibleSchemaField(fieldName) is not null;
    }

    private static string BindToSchemaField(MetadataV2Object resource, string fieldName)
        => resource.FindVisibleSchemaField(fieldName)?.Name ?? fieldName;

    private static ImmutableArray<string> BindToSchemaFields(MetadataV2Object resource, string[] fieldNames)
        => [.. fieldNames
            .Select(fieldName => BindToSchemaField(resource, fieldName))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

    private static ImmutableArray<StatisticDefinition>? BindToSchemaFields(
        MetadataV2Object resource,
        ImmutableArray<StatisticDefinition>? outStatistics)
        => AnalyticsFeatureQueryFactory.ApplyStatisticFieldTypes(outStatistics, resource) is { IsDefaultOrEmpty: false } typed
            ? [.. typed.Select(statistic => statistic with
            {
                OnStatisticField = BindToSchemaField(resource, statistic.OnStatisticField)
            })]
            : outStatistics;

    private static IResult? ValidateSchemaFields(HttpContext context, SchemaFieldListValidation validation)
    {
        if (ValidateFieldNameList(context, validation.ParameterName, validation.Fields) is { } syntaxError)
        {
            return syntaxError;
        }

        for (var i = 0; i < validation.Fields.Length; i++)
        {
            var field = validation.Fields[i];
            if (validation.ReservedOutputNames is not null && validation.ReservedOutputNames.Contains(field))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"Invalid {validation.ParameterName}",
                    [$"{validation.ParameterName} entry '{field}' collides with a reserved {validation.OperationName} output field."]);
            }

            if (!IsAllowedAnalyticsField(validation.Resource, field))
            {
                return StandardErrorHelpers.CreateBadRequest(
                    context,
                    $"Invalid {validation.ParameterName}",
                    [$"Unknown field '{field}' in {validation.ParameterName}."]);
            }
        }

        return null;
    }

    private sealed class OutStatisticAliasScope(OutStatisticsValidation validation)
    {
        private readonly HashSet<string>? _conflicts = validation.ConflictingOutputNames is { Count: > 0 }
            ? new HashSet<string>(validation.ConflictingOutputNames, StringComparer.OrdinalIgnoreCase)
            : null;
        private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);

        public string OperationName => validation.OperationName;

        public bool IsReserved(string alias) => validation.ReservedOutputNames.Contains(alias);

        public bool ConflictsWithRequested(string alias) => _conflicts is not null && _conflicts.Contains(alias);

        public bool TryRecord(string alias) => _seen.Add(alias);
    }

    private static IResult? ValidateOutStatistics(
        HttpContext context,
        ImmutableArray<StatisticDefinition>? outStatistics,
        OutStatisticsValidation validation)
    {
        if (!outStatistics.HasValue || outStatistics.Value.IsDefaultOrEmpty)
        {
            return null;
        }

        var aliasScope = new OutStatisticAliasScope(validation);
        foreach (var statistic in outStatistics.Value)
        {
            if (ValidateStatisticSourceField(context, statistic, validation.Resource) is { } fieldError)
            {
                return fieldError;
            }

            if (ValidateStatisticAlias(context, statistic, aliasScope) is { } aliasError)
            {
                return aliasError;
            }
        }

        return null;
    }

    private static IResult? ValidateStatisticSourceField(
        HttpContext context,
        StatisticDefinition statistic,
        MetadataV2Object resource)
    {
        if (!IsAllowedAnalyticsField(resource, statistic.OnStatisticField))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid outStatistics",
                [$"Unknown field '{statistic.OnStatisticField}' in outStatistics."]);
        }

        if (RequiresNumericStatisticField(statistic.StatisticType)
            && resource.FindVisibleSchemaField(statistic.OnStatisticField) is { } field
            && !FeatureFigureRules.IsNumeric(field.Type))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid outStatistics",
                [$"Statistic '{statistic.StatisticType.ToString().ToLowerInvariant()}' requires a numeric field; '{statistic.OnStatisticField}' is not numeric."]);
        }

        return null;
    }

    private static IResult? ValidateStatisticAlias(
        HttpContext context,
        StatisticDefinition statistic,
        OutStatisticAliasScope aliasScope)
    {
        var alias = statistic.OutStatisticFieldName;
        if (aliasScope.IsReserved(alias))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid outStatistics",
                [$"outStatisticFieldName '{alias}' collides with a reserved {aliasScope.OperationName} output field."]);
        }

        if (aliasScope.ConflictsWithRequested(alias))
        {
            return StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid outStatistics",
                [$"outStatisticFieldName '{alias}' collides with a requested output field."]);
        }

        return aliasScope.TryRecord(alias)
            ? null
            : StandardErrorHelpers.CreateBadRequest(
                context,
                "Invalid outStatistics",
                [$"Duplicate outStatisticFieldName '{alias}' in outStatistics."]);
    }

    private static bool RequiresNumericStatisticField(StatisticType statisticType)
        => statisticType is StatisticType.Sum or StatisticType.Avg or StatisticType.Stddev or StatisticType.Var;
}
