// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Tiles.Services;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Protocols.GeoServices.FeatureServer.Models;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Models;
using Honua.ServiceDefaults;
using Microsoft.Extensions.Primitives;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static partial class FeatureServerEndpoints
{
    private const int MaxFixedBoundaryCount = 1000;
    private static async Task<IResult> HandleQueryBinsGet(
        string serviceId,
        int layerId,
        HttpContext context)
    {
        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(context.Request.Query, queryValidator, AllowedQueryParameters.QueryBins, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        var values = ToCaseInsensitiveDictionary(context.Request.Query);
        return await HandleQueryBinsCore(serviceId, layerId, values, context);
    }

    private static async Task<IResult> HandleQueryBinsPost(
        string serviceId,
        int layerId,
        HttpContext context)
    {
        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var (values, readError) = await TryReadRequestValuesAsync(context.Request, cancellationToken);
        if (values == null)
        {
            if (TryGetUnsupportedMediaType(readError, out var receivedContentType))
            {
                return CreateUnsupportedRequestContentTypeResult(context, receivedContentType);
            }

            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid request body",
                [readError ?? "Invalid request body."]);
        }

        var queryValidator = context.RequestServices.GetRequiredService<ICommonQueryValidator>();
        if (!TryValidateAllowedParameters(values, queryValidator, AllowedQueryParameters.QueryBins, out var error))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [error ?? "Invalid query parameter."]);
        }

        return await HandleQueryBinsCore(serviceId, layerId, values, context);
    }

    private static async Task<IResult> HandleQueryBinsCore(
        string serviceId,
        int layerId,
        IReadOnlyDictionary<string, StringValues> values,
        HttpContext context)
    {
        using var activity = HonuaTelemetry.ActivitySource.StartActivity("featureserver.queryBins");
        activity?.SetTag(HonuaTelemetry.Tags.Protocol, HonuaTelemetry.Protocols.FeatureServer);
        activity?.SetTag(HonuaTelemetry.Tags.Operation, "queryBins");
        activity?.SetTag(HonuaTelemetry.Tags.ServiceId, serviceId);
        activity?.SetTag(HonuaTelemetry.Tags.LayerId, layerId);

        var cancellationToken = GetTimeoutAwareCancellationToken(context);
        var (layer, layerError) = await ResolveAuthorizedQueryLayerAsync(
            context, new FeatureServerLayerTarget(serviceId, layerId), cancellationToken).ConfigureAwait(false);
        if (layerError != null)
        {
            return layerError;
        }

        var (service, publication, resource) = layer!.Value;
        using var definitionFilterScope = LayerDefinitionFilterScope.Push(publication);

        var snapshotProvider = context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await snapshotProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var storageLayerId = ResolveFeatureServerStorageLayerIdV2(snapshot, publication, resource);
        if (storageLayerId is null)
        {
            return StandardErrorHelpers.CreateNotFound(context,
                $"Layer '{resource.Metadata.Name ?? layerId.ToString(CultureInfo.InvariantCulture)}' is not bound to a storage layer.");
        }

        var requestedFormat = GetValueString(values, "f");
        if (!TryValidateOutputFormat(requestedFormat, JsonOnlyFormats, out _, out var formatError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid query parameters",
                [formatError ?? "Output format is not supported."]);
        }

        // Parse bin JSON parameter
        var binJson = GetValueString(values, "bin");
        if (string.IsNullOrWhiteSpace(binJson))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "bin parameter is required");
        }

        if (!TryParseBinDefinition(binJson, out var binDefinition, out var binParseError))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid bin parameter",
                [binParseError ?? "bin must be valid JSON."]);
        }

        if (!IsSchemaField(resource, binDefinition.Field))
        {
            return StandardErrorHelpers.CreateBadRequest(context,
                "Invalid bin parameter",
                [$"Field '{binDefinition.Field}' does not exist on the layer."]);
        }

        var canonicalBinField = ResolveSchemaFieldName(resource, binDefinition.Field);
        binDefinition = binDefinition with
        {
            Field = canonicalBinField,
            DateBin = binDefinition.DateBin is { } parsedDateBin
                ? parsedDateBin with { BinField = canonicalBinField }
                : null
        };

        // Parse optional outStatistics
        var outStatsJson = GetValueString(values, "outStatistics");
        if (!string.IsNullOrWhiteSpace(outStatsJson))
        {
            if (!TryParseOutStatistics(outStatsJson, out var outStats, out var statsError))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid outStatistics parameter",
                    [statsError ?? "outStatistics must be valid JSON."]);
            }

            if (!TryValidateStatisticsFields(resource, outStats, out var statsFieldError))
            {
                return StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid outStatistics parameter",
                    [statsFieldError ?? "outStatistics references an unknown field."]);
            }

            binDefinition = binDefinition with { OutStatistics = BindToSchemaFields(resource, outStats) };
        }

        // Translate the where clause through the shared filter pipeline (matching
        // /query and queryH3) so valid GSR SQL is supported and invalid input
        // surfaces as a protocol-shaped 400 instead of a provider exception.
        if (!TryBuildAnalyticsFeatureQuery(context, resource, GetValueString(values, "where"), out var query, out var whereError))
        {
            return whereError!;
        }

        var (filteredQuery, filterError) = await ApplyAnalyticsFiltersAsync(
            context, resource, values, query, cancellationToken).ConfigureAwait(false);
        if (filterError != null)
        {
            return filterError;
        }

        query = filteredQuery;

        var featureReader = await ResolveAnalyticsFeatureReaderAsync(
            context, snapshot, service, resource, publication, storageLayerId.Value, cancellationToken).ConfigureAwait(false);
        ImmutableArray<IReadOnlyDictionary<string, object?>> rows;
        try
        {
            rows = await featureReader.QueryBinsAsync(storageLayerId.Value, query, binDefinition, cancellationToken);
        }
        catch (NotSupportedException)
        {
            return StandardErrorHelpers.CreateNotImplemented(
                context,
                "queryBins is not supported by the configured feature provider for this layer.");
        }

        var responseFeatures = rows.Select(row => new GeoServicesFeature
        {
            Attributes = new Dictionary<string, object?>(row)
        }).ToArray();

        var response = new QueryResponse
        {
            Fields = BuildBinFields(resource, binDefinition),
            Features = responseFeatures
        };

        return Results.Json(response, FeatureServerJsonContext.Default.QueryResponse, contentType: "application/json");
    }

    internal static GeoServicesFieldInfo[] BuildBinFields(MetadataV2Object resource, BinDefinition binDefinition)
    {
        var fields = new List<GeoServicesFieldInfo>();
        switch (binDefinition.Type)
        {
            case BinType.FixedInterval:
            case BinType.AutoInterval:
            case BinType.FixedBoundaries:
                fields.Add(new GeoServicesFieldInfo
                {
                    Name = "lowerBoundary",
                    Type = "esriFieldTypeDouble",
                    Alias = "lowerBoundary",
                    Editable = false,
                    Nullable = true
                });
                fields.Add(new GeoServicesFieldInfo
                {
                    Name = "upperBoundary",
                    Type = "esriFieldTypeDouble",
                    Alias = "upperBoundary",
                    Editable = false,
                    Nullable = true
                });
                break;

            case BinType.Date:
                fields.Add(new GeoServicesFieldInfo
                {
                    Name = "boundary",
                    Type = "esriFieldTypeDate",
                    Alias = "boundary",
                    Editable = false,
                    Nullable = true
                });
                break;

            case BinType.Classification:
                var sourceField = !string.IsNullOrWhiteSpace(binDefinition.Field)
                    ? resource.FindVisibleSchemaField(binDefinition.Field)
                    : null;
                if (sourceField is not null)
                {
                    var mapped = MapFieldInfoV2(sourceField, string.Empty);
                    fields.Add(new GeoServicesFieldInfo
                    {
                        Name = mapped.Name,
                        Type = mapped.Type,
                        SqlType = mapped.SqlType,
                        Alias = mapped.Alias,
                        Length = mapped.Length,
                        Nullable = mapped.Nullable,
                        Editable = false,
                        DefaultValue = mapped.DefaultValue,
                        Domain = mapped.Domain,
                        Visible = mapped.Visible
                    });
                }
                else if (!string.IsNullOrWhiteSpace(binDefinition.Field))
                {
                    fields.Add(new GeoServicesFieldInfo
                    {
                        Name = binDefinition.Field,
                        Type = "esriFieldTypeString",
                        Alias = binDefinition.Field,
                        Editable = false,
                        Nullable = true
                    });
                }
                break;
        }

        AppendBinStatisticsFields(fields, resource, binDefinition.OutStatistics ?? ImmutableArray<StatisticDefinition>.Empty);
        return [.. fields];
    }

    internal static void AppendBinStatisticsFields(
        List<GeoServicesFieldInfo> fields,
        MetadataV2Object resource,
        ImmutableArray<StatisticDefinition> outStatistics)
    {
        if (outStatistics.IsDefaultOrEmpty)
        {
            fields.Add(new GeoServicesFieldInfo
            {
                Name = "count",
                Type = "esriFieldTypeInteger",
                Alias = "count",
                Editable = false,
                Nullable = false
            });
            return;
        }

        foreach (var stat in outStatistics)
        {
            var fieldName = !string.IsNullOrWhiteSpace(stat.OutStatisticFieldName)
                ? stat.OutStatisticFieldName
                : $"{stat.StatisticType.ToString().ToLowerInvariant()}_{stat.OnStatisticField}";
            var fieldType = stat.StatisticType switch
            {
                StatisticType.Count => "esriFieldTypeInteger",
                StatisticType.Min or StatisticType.Max => ResolveStatisticFieldType(resource, stat.OnStatisticField),
                _ => "esriFieldTypeDouble"
            };
            fields.Add(new GeoServicesFieldInfo
            {
                Name = fieldName,
                Type = fieldType,
                Alias = fieldName,
                Editable = false,
                Nullable = stat.StatisticType != StatisticType.Count
            });
        }
    }

    private static string ResolveStatisticFieldType(MetadataV2Object resource, string? fieldName)
    {
        if (!string.IsNullOrWhiteSpace(fieldName))
        {
            var schemaField = resource.FindVisibleSchemaField(fieldName);
            if (schemaField is not null)
            {
                return GeoServicesFieldConventions.MapFieldType(schemaField.Type);
            }
        }

        return "esriFieldTypeDouble";
    }

    // Publisher-hidden fields are treated as absent so bins cannot aggregate a hidden column.
    private static bool IsSchemaField(MetadataV2Object resource, string fieldName)
    {
        if (resource.IsHiddenSchemaField(fieldName))
        {
            return false;
        }

        return resource.FindVisibleSchemaField(fieldName) is not null
            || string.Equals(
                GeoServicesObjectIdFieldResolver.ResolveObjectIdFieldName(resource),
                fieldName,
                StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveSchemaFieldName(MetadataV2Object resource, string fieldName)
        => resource.FindVisibleSchemaField(fieldName)?.Name ?? fieldName;

    private static bool TryValidateStatisticsFields(
        MetadataV2Object resource,
        ImmutableArray<StatisticDefinition> statistics,
        out string? error)
    {
        foreach (var statistic in statistics.Where(s => !IsSchemaField(resource, s.OnStatisticField)))
        {
            error = $"onStatisticField '{statistic.OnStatisticField}' does not exist on the layer.";
            return false;
        }

        error = null;
        return true;
    }

    // Validation admits only visible schema fields and the object ID, which a schema need not list.
    private static ImmutableArray<StatisticDefinition> BindToSchemaFields(
        MetadataV2Object resource,
        ImmutableArray<StatisticDefinition> validatedStatistics)
        => [.. validatedStatistics.Select(statistic => resource.FindVisibleSchemaField(statistic.OnStatisticField) is { } field
            ? statistic with { OnStatisticField = field.Name, FieldType = field.Type }
            : statistic with { FieldType = MetadataV2FieldType.BigInteger })];

    private static bool TryBuildAnalyticsFeatureQuery(
        HttpContext context,
        MetadataV2Object resource,
        string? whereClause,
        out FeatureQuery query,
        out IResult? errorResult)
    {
        query = new FeatureQuery
        {
            SpatialReferenceSrid = resource.ReadSrid()
        };
        errorResult = null;

        if (string.IsNullOrWhiteSpace(whereClause) || whereClause.Trim() == "1=1")
        {
            return true;
        }

        var filterService = context.RequestServices.GetRequiredService<IFilterExpressionService>();
        var parseResult = filterService.Parse(FilterLanguage.GeoServicesSql, whereClause);
        if (!parseResult.IsSuccess)
        {
            errorResult = StandardErrorHelpers.CreateBadRequest(context,
                "Invalid where clause",
                [parseResult.ErrorMessage ?? "Invalid filter syntax."]);
            return false;
        }

        if (parseResult.Expression != null)
        {
            // The caller's where may not name a hidden field; it is refused like an undeclared one.
            var translationResult = filterService.Translate(parseResult.Expression, resource.WithoutHiddenSchemaFields());
            if (!translationResult.IsSuccess)
            {
                errorResult = StandardErrorHelpers.CreateBadRequest(context,
                    "Invalid where clause",
                    [translationResult.ErrorMessage ?? "Invalid filter syntax."]);
                return false;
            }

            query = query with { SqlFilter = translationResult.SqlFilter };
        }

        return true;
    }

    private static async Task<IFeatureReader> ResolveAnalyticsFeatureReaderAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service,
        MetadataV2Object resource,
        MetadataV2Layer publication,
        int storageLayerId,
        CancellationToken cancellationToken)
    {
        var fallbackReader = context.RequestServices.GetRequiredService<IFeatureReader>();
        return await new TileFeatureProviderResolver(
            context.RequestServices.GetService<FeatureProviderQueryRouter>()).ResolveFeatureReaderAsync(
                snapshot,
                service,
                resource,
                publication,
                storageLayerId,
                fallbackReader,
                cancellationToken).ConfigureAwait(false);
    }

    private static bool TryParseBinDefinition(string json, out BinDefinition binDefinition, out string? error)
    {
        binDefinition = default;
        error = null;

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "bin must be a JSON object.";
                return false;
            }

            // fixedIntervalBin
            if (root.TryGetProperty("fixedIntervalBin", out var fixedInterval) &&
                fixedInterval.ValueKind == JsonValueKind.Object)
            {
                return TryParseFixedIntervalBin(fixedInterval, out binDefinition, out error);
            }

            // autoIntervalBin
            if (root.TryGetProperty("autoIntervalBin", out var autoInterval) &&
                autoInterval.ValueKind == JsonValueKind.Object)
            {
                return TryParseAutoIntervalBin(autoInterval, out binDefinition, out error);
            }

            // fixedBoundariesBin
            if (root.TryGetProperty("fixedBoundariesBin", out var fixedBoundaries) &&
                fixedBoundaries.ValueKind == JsonValueKind.Object)
            {
                return TryParseFixedBoundariesBin(fixedBoundaries, out binDefinition, out error);
            }

            // dateBin
            if (root.TryGetProperty("dateBin", out var dateBin) &&
                dateBin.ValueKind == JsonValueKind.Object)
            {
                return TryParseDateBinForQueryBins(dateBin, out binDefinition, out error);
            }

            // classificationBin
            if (root.TryGetProperty("classificationBin", out var classBin) &&
                classBin.ValueKind == JsonValueKind.Object)
            {
                return TryParseClassificationBin(classBin, out binDefinition, out error);
            }

            error = "bin must contain one of: fixedIntervalBin, autoIntervalBin, fixedBoundariesBin, dateBin, classificationBin.";
            return false;
        }
        catch (JsonException)
        {
            error = "bin is not valid JSON.";
            return false;
        }
    }

    private static bool TryParseFixedIntervalBin(JsonElement element, out BinDefinition binDef, out string? error)
    {
        binDef = default;
        error = null;

        var field = FeatureServerJsonMembers.ReadString(element, "field");
        if (string.IsNullOrWhiteSpace(field))
        {
            error = "fixedIntervalBin.field is required.";
            return false;
        }

        if (FeatureServerJsonMembers.ReadNumber(element, "intervalSize") is not { } intervalSize)
        {
            error = "fixedIntervalBin.intervalSize is required.";
            return false;
        }

        if (FeatureServerJsonMembers.HasMemberOfOtherKind(element, "start", JsonValueKind.Number) ||
            FeatureServerJsonMembers.HasMemberOfOtherKind(element, "end", JsonValueKind.Number))
        {
            error = "fixedIntervalBin.start and fixedIntervalBin.end must be numbers when present.";
            return false;
        }

        binDef = new BinDefinition
        {
            Type = BinType.FixedInterval,
            Field = field,
            IntervalSize = intervalSize,
            IntervalStart = FeatureServerJsonMembers.ReadNumber(element, "start"),
            IntervalEnd = FeatureServerJsonMembers.ReadNumber(element, "end")
        };
        return true;
    }

    private static bool TryParseAutoIntervalBin(JsonElement element, out BinDefinition binDef, out string? error)
    {
        binDef = default;
        error = null;

        var field = FeatureServerJsonMembers.ReadString(element, "field");
        if (string.IsNullOrWhiteSpace(field))
        {
            error = "autoIntervalBin.field is required.";
            return false;
        }

        if (FeatureServerJsonMembers.ReadInt32(element, "numBins") is not { } numBins)
        {
            error = "autoIntervalBin.numBins is required.";
            return false;
        }

        if (numBins <= 0)
        {
            error = "autoIntervalBin.numBins must be a positive integer.";
            return false;
        }

        // A requested bin count shares the fixed-boundary cap, so either bin form yields at most that many rows.
        if (numBins > MaxFixedBoundaryCount)
        {
            error = $"autoIntervalBin.numBins cannot be more than {MaxFixedBoundaryCount}.";
            return false;
        }

        binDef = new BinDefinition
        {
            Type = BinType.AutoInterval,
            Field = field,
            NumBins = numBins
        };
        return true;
    }

    private static bool TryParseFixedBoundariesBin(JsonElement element, out BinDefinition binDef, out string? error)
    {
        binDef = default;
        error = null;

        var field = FeatureServerJsonMembers.ReadString(element, "field");
        if (string.IsNullOrWhiteSpace(field))
        {
            error = "fixedBoundariesBin.field is required.";
            return false;
        }

        if (!element.TryGetProperty("boundaries", out var boundariesEl) || boundariesEl.ValueKind != JsonValueKind.Array)
        {
            error = "fixedBoundariesBin.boundaries is required and must be an array.";
            return false;
        }

        var boundaries = ImmutableArray.CreateBuilder<double>();
        foreach (var item in boundariesEl.EnumerateArray())
        {
            if (FeatureServerJsonMembers.ReadNumber(item) is not { } val || !double.IsFinite(val))
            {
                error = "fixedBoundariesBin.boundaries must contain finite numeric values.";
                return false;
            }

            if (boundaries.Count == MaxFixedBoundaryCount)
            {
                error = $"fixedBoundariesBin.boundaries cannot contain more than {MaxFixedBoundaryCount} values.";
                return false;
            }

            if (boundaries.Count > 0 && val <= boundaries[^1])
            {
                error = "fixedBoundariesBin.boundaries must be strictly increasing.";
                return false;
            }

            boundaries.Add(val);
        }

        if (boundaries.Count < 2)
        {
            error = "fixedBoundariesBin.boundaries must contain at least 2 values.";
            return false;
        }

        binDef = new BinDefinition
        {
            Type = BinType.FixedBoundaries,
            Field = field,
            Boundaries = boundaries.ToImmutable()
        };
        return true;
    }

    private static bool TryParseDateBinForQueryBins(JsonElement element, out BinDefinition binDef, out string? error)
    {
        binDef = default;
        error = null;

        var field = FeatureServerJsonMembers.ReadString(element, "field");
        if (string.IsNullOrWhiteSpace(field))
        {
            error = "dateBin.field is required.";
            return false;
        }

        // Parse inner bin definition (calendarBin or fixedBin)
        string? calendarUnit = null;
        TimeSpan? fixedInterval = null;
        DateTimeOffset? fixedIntervalOrigin = null;

        if (element.TryGetProperty("calendarBin", out var calEl) && calEl.ValueKind == JsonValueKind.Object)
        {
            if (ValidateCalendarBinMembers(calEl, "dateBin.calendarBin") is { } calendarMemberError)
            {
                error = calendarMemberError;
                return false;
            }

            var requestedUnit = FeatureServerJsonMembers.ReadString(calEl, "unit");
            if (string.IsNullOrWhiteSpace(requestedUnit))
            {
                error = "dateBin.calendarBin.unit is required.";
                return false;
            }

            (calendarUnit, var unitError) = NormalizeCalendarUnit(requestedUnit, "dateBin.calendarBin");
            if (unitError is not null)
            {
                error = unitError;
                return false;
            }
        }
        else if (element.TryGetProperty("fixedBin", out var fixEl) && fixEl.ValueKind == JsonValueKind.Object)
        {
            // An omitted intervalUnit defaults to days; a present one must be valid.
            var (interval, intervalError) = ParseFixedBinInterval(fixEl, "dateBin.fixedBin", defaultUnit: "days");
            if (intervalError is not null)
            {
                error = intervalError;
                return false;
            }

            var (origin, originError) = ParseFixedBinOrigin(fixEl, "dateBin.fixedBin");
            if (originError is not null)
            {
                error = originError;
                return false;
            }

            fixedIntervalOrigin = origin;
            fixedInterval = interval;
        }
        else
        {
            error = "dateBin must contain calendarBin or fixedBin.";
            return false;
        }

        binDef = new BinDefinition
        {
            Type = BinType.Date,
            Field = field,
            DateBin = new DateBinDefinition
            {
                BinField = field,
                CalendarUnit = calendarUnit,
                FixedInterval = fixedInterval,
                FixedIntervalOrigin = fixedIntervalOrigin
            }
        };
        return true;
    }

    private static bool TryParseClassificationBin(JsonElement element, out BinDefinition binDef, out string? error)
    {
        binDef = default;
        error = null;

        var field = FeatureServerJsonMembers.ReadString(element, "field");
        if (string.IsNullOrWhiteSpace(field))
        {
            error = "classificationBin.field is required.";
            return false;
        }

        binDef = new BinDefinition
        {
            Type = BinType.Classification,
            Field = field
        };
        return true;
    }
}
