// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Filtering;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Ai.Protocols.Mcp.Provenance;
using Honua.Ai.Protocols.Mcp.Tools;

namespace Honua.Ai.Protocols.Mcp.MapTools;

internal sealed class QueryFeaturesTool : IMcpTool, IChecksOwnArgumentNames
{
    public const string ToolName = "honua_query_features";

    public const int DefaultMaxPayloadBytes = McpToolHelpers.MaxToolResultBytes;

    internal const string PayloadBudgetTruncationReason = "payload_byte_budget_exceeded";

    private static readonly HashSet<string> FilterGeometryTypes = new(StringComparer.Ordinal)
    {
        "Point", "LineString", "Polygon", "MultiPoint", "MultiLineString", "MultiPolygon",
    };

    private readonly ILogger<QueryFeaturesTool> _logger;

    public QueryFeaturesTool(ILogger<QueryFeaturesTool> logger)
    {
        _logger = logger;
    }

    internal int MaxPayloadBytes { get; init; } = DefaultMaxPayloadBytes;

    public string Name => ToolName;

    public string WorkflowFamily => McpTelemetry.WorkflowFamily.Results;

    public McpToolSideEffectClass SideEffectClass => McpToolSideEffectClass.ReadOnly;

    public McpToolDescriptor Describe() => new()
    {
        Name = ToolName,
        Title = "Query features",
        Description = "Query features from a published layer (by serviceId/serviceLayerIndex) with an optional attribute WHERE clause, bbox or GeoJSON geometry filter, outFields, and result limit. "
            + "To test whether one feature (a parcel, a road) intersects this layer, pass its geometry, not its bbox. "
            + "Paging: results are capped at 'limit' (default 100, max 1000). When the response reports exceededTransferLimit=true there are more matching features; page through them mechanically by re-issuing the SAME query with cursor set to nextCursor (or resultOffset set to nextOffset), repeating until exceededTransferLimit=false. "
            + "Set returnCountOnly=true to get just the matching {count} (no features) for a cheap cardinality check, and returnGeometry=false to return attribute-only rows (geometry omitted) when scanning attributes. "
            + "Geometry coordinates are rounded to geometryPrecision decimal places (default 6, ~0.1 m) to keep responses compact; pass a higher value for finer precision or a negative value for full precision. "
            + "Features return once in structuredContent.features within a byte budget (truncated=true when capped), framed as untrusted data.",
        InputSchema = MapToolSchemas.QueryFeaturesArgumentSchema,
        OutputSchema = McpToolOutputSchemas.QueryFeaturesOutputSchema,
        Annotations = McpToolAnnotationSets.ReadOnly("Query features")
    };

    public async Task<McpToolsCallResult> InvokeAsync(
        HttpContext httpContext,
        JsonElement? arguments,
        CancellationToken cancellationToken)
    {
        McpTelemetry.EnrichActivity("QueryFeatures");
        McpLog.ToolInvoked(_logger, ToolName, WorkflowFamily);

        McpAuthorizationHelper.EnsureScopePermits(httpContext, OperatorOperation.Read);

        RejectUnknownArguments(arguments);
        var argument = McpToolHelpers.ParseArguments(arguments, MapToolJsonContext.Default.McpQueryFeaturesArgument);

        var graphProvider = httpContext.RequestServices.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var layer = await MapToolLayerResolver.ResolveForReadAsync(
            httpContext, snapshot, argument.ServiceId, argument.ServiceLayerIndex, AuthorizationOperation.Query, cancellationToken).ConfigureAwait(false);

        var limit = ResolveLimit(argument.Limit);
        var offset = ResolveOffset(argument.ResultOffset, argument.Cursor);
        var returnGeometry = argument.ReturnGeometry ?? true;
        var returnCountOnly = argument.ReturnCountOnly ?? false;
        var geometryPrecision = argument.GeometryPrecision ?? MapToolSchemas.DefaultGeometryPrecision;
        var outSrid = argument.OutSrid ?? 4326;
        if (outSrid <= 0)
        {
            throw new GeoprocessingValidationException("'outSrid' must be a positive SRID/WKID.");
        }

        var geometryService = httpContext.RequestServices.GetRequiredService<IGeometryService>();
        var filterService = httpContext.RequestServices.GetRequiredService<IFilterExpressionService>();

        // Detect a likely bbox/CRS mismatch (e.g. Web-Mercator ordinates under the geographic
        // default bboxSrid=4326, or a bbox entirely outside the layer's known extent) BEFORE
        // running the query so a 0-result response can explain the probable cause rather than
        // silently returning nothing.
        var bboxWarnings = BuildBboxCrsWarnings(argument.Bbox, argument.BboxSrid, layer);

        // Publisher-hidden and caller-masked fields are not part of the public schema: default
        // projection lists only visible attributes, an explicit outFields name is
        // refused, and where is translated against the caller's visible schema so a hidden
        // or masked column cannot be filtered or distinguished from a missing field.
        var visibleResource = await CallerVisibleSchema
            .HideMaskedFieldsAsync(httpContext, layer.Resource, cancellationToken)
            .ConfigureAwait(false);
        layer = layer with { Resource = visibleResource };
        var hiddenFields = layer.Resource.HiddenSchemaFieldNames();
        var query = new FeatureQuery
        {
            OutFields = ResolveOutFields(argument.OutFields, layer.Resource),
            Limit = limit,
            ResultOffset = offset,
            OutputSrid = outSrid,
            SqlFilter = BuildAttributeFilter(filterService, argument.Where, layer),
            SpatialFilter = BuildSpatialFilter(geometryService, argument)
        };

        var reader = await MapToolLayerResolver.ResolveReaderAsync(httpContext, snapshot, layer,
            returnCountOnly
                ? Honua.Core.Features.FeatureStore.Services.FeatureProviderReadOperation.Count
                : Honua.Core.Features.FeatureStore.Services.FeatureProviderReadOperation.Query,
            cancellationToken).ConfigureAwait(false);

        using var definitionFilterScope = LayerDefinitionFilterScope.Push(layer.Publication);

        var provenance = new QueryProvenanceContext
        {
            Snapshot = snapshot,
            Layer = layer,
            Argument = argument,
            Limit = limit,
            Offset = offset,
            OutSrid = outSrid,
            ReturnGeometry = returnGeometry,
            ReturnCountOnly = returnCountOnly,
        };

        // returnCountOnly: adapt to the canonical count seam and return {count}
        // with no features (a cheap cardinality check that never buffers geometry).
        if (returnCountOnly)
        {
            return await ExecuteCountQueryAsync(
                new CountQueryContext
                {
                    HttpContext = httpContext,
                    Reader = reader,
                    Query = query,
                    Provenance = provenance,
                    BboxWarnings = bboxWarnings,
                },
                cancellationToken).ConfigureAwait(false);
        }

        var result = await reader.QueryAsync(layer.StorageLayerId, query, cancellationToken).ConfigureAwait(false);
        var effectiveByteBudget = MaxPayloadBytes >= 8192
            ? MaxPayloadBytes - McpProvenanceEnricher.EnvelopeBudgetReserveBytes
            : MaxPayloadBytes;
        var projection = new FeatureProjectionOptions
        {
            GeometryService = geometryService,
            ReturnGeometry = returnGeometry,
            GeometryPrecision = geometryPrecision,
            HiddenFields = hiddenFields,
            MaxPayloadBytes = effectiveByteBudget,
        };
        var page = ProjectBoundedPage(result.Items, projection);
        var pageContext = new QueryPageContext
        {
            ServiceId = layer.Service.Metadata.Id,
            ServiceLayerIndex = argument.ServiceLayerIndex!.Value,
            Limit = limit,
            Offset = offset,
            HasMoreResults = result.HasMoreResults,
            TotalCount = result.TotalCount,
            BboxWarnings = bboxWarnings,
        };
        var callResult = BuildPageResult(pageContext, page);
        var resultBytes = McpToolHelpers.SerializedResultBytes(callResult);
        while (resultBytes > effectiveByteBudget && page.Features.Count > 0)
        {
            page = page.DropTrailingFeatures(resultBytes - effectiveByteBudget);
            callResult = BuildPageResult(pageContext, page);
            resultBytes = McpToolHelpers.SerializedResultBytes(callResult);
        }

        McpToolProvenanceRecorder.RecordQueryFeatures(httpContext, provenance, callResult);
        return callResult;
    }

    private sealed class CountQueryContext
    {
        public required HttpContext HttpContext { get; init; }
        public required IFeatureReader Reader { get; init; }
        public required FeatureQuery Query { get; init; }
        public required QueryProvenanceContext Provenance { get; init; }
        public required List<string> BboxWarnings { get; init; }
    }

    [RequiresPublishedLayerScope]
    private static async Task<McpToolsCallResult> ExecuteCountQueryAsync(
        CountQueryContext context,
        CancellationToken cancellationToken)
    {
        var provenance = context.Provenance;
        var count = await context.Reader
            .CountAsync(provenance.Layer.StorageLayerId, context.Query, cancellationToken)
            .ConfigureAwait(false);
        var countOutput = new McpQueryFeaturesOutput
        {
            ServiceId = provenance.Layer.Service.Metadata.Id,
            ServiceLayerIndex = provenance.Argument.ServiceLayerIndex!.Value,
            ReturnedCount = 0,
            Limit = provenance.Limit,
            ResultOffset = provenance.Offset,
            ExceededTransferLimit = false,
            Count = count,
            CountOnly = true,
            Warnings = context.BboxWarnings
        };

        var countResult = McpToolHelpers.SuccessSummaryOnlyResult(
            countOutput,
            MapToolJsonContext.Default.McpQueryFeaturesOutput,
            SummarizeQueryResult);
        McpToolProvenanceRecorder.RecordQueryFeatures(context.HttpContext, provenance, countResult);
        return countResult;
    }

    private sealed class QueryPageContext
    {
        public required string ServiceId { get; init; }
        public required int ServiceLayerIndex { get; init; }
        public required int Limit { get; init; }
        public required int Offset { get; init; }
        public required bool HasMoreResults { get; init; }
        public required long TotalCount { get; init; }
        public required List<string> BboxWarnings { get; init; }
    }

    private McpToolsCallResult BuildPageResult(QueryPageContext context, BoundedFeaturePage page)
    {
        var exceededTransferLimit = context.HasMoreResults || page.Truncated;
        var nextOffset = exceededTransferLimit
            && page.Features.Count > 0
            && page.Features.Count <= int.MaxValue - context.Offset
                ? context.Offset + page.Features.Count
                : (int?)null;
        var output = new McpQueryFeaturesOutput
        {
            ServiceId = context.ServiceId,
            ServiceLayerIndex = context.ServiceLayerIndex,
            ReturnedCount = page.Features.Count,
            Limit = context.Limit,
            ResultOffset = context.Offset,
            ExceededTransferLimit = exceededTransferLimit,
            NextOffset = nextOffset,
            NextCursor = nextOffset?.ToString(CultureInfo.InvariantCulture),
            Count = context.TotalCount,
            Truncated = page.Truncated,
            TruncationReason = page.Truncated ? PayloadBudgetTruncationReason : null,
            PayloadBytes = page.PayloadBytes,
            MaxPayloadBytes = MaxPayloadBytes,
            Features = page.Features,
            Warnings = BuildPageWarnings(context.BboxWarnings, page)
        };

        return McpToolHelpers.SuccessSummaryOnlyResult(
            output,
            MapToolJsonContext.Default.McpQueryFeaturesOutput,
            SummarizeQueryResult);
    }

    // Refuse names the schema does not list before deserialization, so the
    // caller sees the argument name and not the internal argument type.
    private static void RejectUnknownArguments(JsonElement? arguments)
    {
        if (arguments is not { } element || element.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var allowed = MapToolSchemas.QueryFeaturesArgumentSchema.GetProperty("properties");
        foreach (var property in element.EnumerateObject())
        {
            if (allowed.TryGetProperty(property.Name, out _))
            {
                continue;
            }

            var guidance = property.NameEquals("layerId")
                ? " Use serviceLayerIndex from honua_list_layers."
                : "";
            throw new GeoprocessingValidationException(
                $"'{property.Name}' is not a query argument.{guidance}");
        }
    }

    private static string SummarizeQueryResult(McpQueryFeaturesOutput output)
    {
        if (output.CountOnly == true && output.Count is { } count)
        {
            var countSummary = string.Format(
                CultureInfo.InvariantCulture,
                "Matched {0} feature(s) in {1}/{2} (count only, no geometry). Count in structuredContent.count.",
                count,
                output.ServiceId,
                output.ServiceLayerIndex);
            return AppendAdvisories(countSummary, output, zeroResults: count == 0);
        }

        var geometryNote = output.Features is { Count: > 0 }
            && output.Features[0] is JsonObject first
            && first.TryGetPropertyValue("geometry", out var geometryNode)
            && geometryNode is null
                ? "geometry omitted"
                : "geometry included";

        var pagingNote = output.ExceededTransferLimit && output.NextOffset is { } next
            ? string.Format(CultureInfo.InvariantCulture, "more available: re-query with cursor=\"{0}\" or resultOffset={0}", next)
            : output.Truncated
                ? "truncated by payload byte budget"
                : "last page";

        var summary = string.Format(
            CultureInfo.InvariantCulture,
            "Returned {0} feature(s) from {1}/{2} at offset {3} ({4}, {5}). Features are in structuredContent.features.",
            output.ReturnedCount,
            output.ServiceId,
            output.ServiceLayerIndex,
            output.ResultOffset,
            pagingNote,
            geometryNote);

        return AppendAdvisories(summary, output, zeroResults: output.ReturnedCount == 0);
    }

    private static string AppendAdvisories(string summary, McpQueryFeaturesOutput output, bool zeroResults)
    {
        if (output.Warnings.Count == 0)
        {
            return summary;
        }

        var builder = new System.Text.StringBuilder(summary);
        if (zeroResults)
        {
            builder.Append(" 0 features — bbox may be in the wrong CRS.");
        }

        foreach (var warning in output.Warnings)
        {
            builder.Append(' ').Append(warning);
        }

        return builder.ToString();
    }

    private static List<string> BuildBboxCrsWarnings(
        IReadOnlyList<double>? bbox,
        int? bboxSrid,
        in MapToolLayerContext layer)
        => McpBboxCrsWarnings.Build(bbox, bboxSrid, layer.Resource);

    private static int ResolveLimit(int? requested)
    {
        var limit = requested ?? MapToolSchemas.DefaultFeatureLimit;
        if (limit < 1)
        {
            throw new GeoprocessingValidationException("'limit' must be a positive integer.");
        }

        return Math.Min(limit, MapToolSchemas.MaxFeatureLimit);
    }

    private static int ResolveOffset(int? requested, string? cursor)
    {
        int? cursorOffset = null;
        if (!string.IsNullOrWhiteSpace(cursor))
        {
            if (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed < 0)
            {
                throw new GeoprocessingValidationException("'cursor' must be a non-negative integer string.");
            }

            cursorOffset = parsed;
        }

        if (requested.HasValue && requested.Value < 0)
        {
            throw new GeoprocessingValidationException("'resultOffset' must be zero or a positive integer.");
        }

        if (requested.HasValue && cursorOffset.HasValue && requested.Value != cursorOffset.Value)
        {
            throw new GeoprocessingValidationException("'cursor' and 'resultOffset' refer to different pages; provide only one pagination value or make them match.");
        }

        var offset = cursorOffset ?? requested ?? 0;
        if (offset < 0)
        {
            throw new GeoprocessingValidationException("'resultOffset' must be zero or a positive integer.");
        }

        return offset;
    }

    private static ImmutableArray<string> ResolveOutFields(IReadOnlyList<string>? outFields, MetadataV2Object resource)
    {
        var visibleAttributes = resource.VisibleSchemaFields()
            .Where(static field => field.Type is not (MetadataV2FieldType.Geometry or MetadataV2FieldType.Geography))
            .ToArray();
        var requested = outFields?
            .Where(static field => !string.IsNullOrWhiteSpace(field))
            .Select(static field => field.Trim())
            .ToArray();
        if (requested is not { Length: > 0 })
        {
            return visibleAttributes
                .Select(static field => field.Name)
                .ToImmutableArray();
        }

        var selected = ImmutableArray.CreateBuilder<string>(requested.Length);
        var allVisible = false;
        foreach (var field in requested)
        {
            if (field == "*")
            {
                allVisible = true;
                continue;
            }

            var visible = visibleAttributes.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, field, StringComparison.OrdinalIgnoreCase));
            if (visible is null)
            {
                throw new GeoprocessingValidationException($"Field '{field}' is not available.");
            }

            selected.Add(visible.Name);
        }

        // The storage-mapped reader matches literal field names. Passing "*" through
        // would match nothing and yield an empty attribute object. Expand it against
        // the public schema here, while the reader retains principal field masks.
        return allVisible
            ? visibleAttributes.Select(static field => field.Name).ToImmutableArray()
            : selected.ToImmutable();
    }

    private static SqlFragment? BuildAttributeFilter(
        IFilterExpressionService filterService,
        string? where,
        in MapToolLayerContext layer)
    {
        if (string.IsNullOrWhiteSpace(where))
        {
            return null;
        }

        var translation = GeoServicesWhereClause.Translate(filterService, layer.Resource, where);
        if (!translation.IsSuccess)
        {
            throw new GeoprocessingValidationException($"Invalid 'where' clause: {translation.Error}");
        }

        return translation.SqlFilter;
    }

    private static SpatialFilter? BuildBboxFilter(
        IGeometryService geometryService,
        IReadOnlyList<double>? bbox,
        int? bboxSrid)
    {
        if (bbox is null)
        {
            return null;
        }

        if (bbox.Count != 4)
        {
            throw new GeoprocessingValidationException("'bbox' must contain exactly four numbers: [minX, minY, maxX, maxY].");
        }

        var minX = bbox[0];
        var minY = bbox[1];
        var maxX = bbox[2];
        var maxY = bbox[3];
        if (maxX < minX || maxY < minY)
        {
            throw new GeoprocessingValidationException("'bbox' max ordinates must be greater than or equal to the min ordinates.");
        }

        var srid = bboxSrid ?? 4326;
        if (srid <= 0)
        {
            throw new GeoprocessingValidationException("'bboxSrid' must be a positive SRID/WKID.");
        }

        var wkt = string.Format(
            CultureInfo.InvariantCulture,
            "POLYGON(({0} {1},{2} {1},{2} {3},{0} {3},{0} {1}))",
            minX,
            minY,
            maxX,
            maxY);

        var wkb = geometryService.ConvertWktToWkb(wkt, srid)
            ?? throw new GeoprocessingValidationException("'bbox' could not be converted to a geometry envelope.");

        return SpatialFilter.Create(
            wkb,
            SpatialRelationship.Intersects,
            srid: srid,
            isSimpleEnvelope: true,
            allowEnvelopeOnly: true,
            envelopeMinX: minX,
            envelopeMinY: minY,
            envelopeMaxX: maxX,
            envelopeMaxY: maxY);
    }

    private static SpatialFilter? BuildSpatialFilter(IGeometryService geometryService, McpQueryFeaturesArgument argument)
    {
        var hasGeometry = argument.Geometry is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };
        if (hasGeometry && argument.Bbox is not null)
        {
            throw new GeoprocessingValidationException(
                "Pass either 'bbox' or 'geometry', not both. Use 'geometry' to test a specific feature's shape.");
        }

        return hasGeometry
            ? BuildGeometryFilter(geometryService, argument.Geometry!.Value, argument.GeometrySrid)
            : BuildBboxFilter(geometryService, argument.Bbox, argument.BboxSrid);
    }

    // Same conversion and limits as the REST geometry parameter: GeometryService enforces the configured
    // input size and vertex ceilings, and the filter is a true intersects test against feature geometry.
    private static SpatialFilter BuildGeometryFilter(IGeometryService geometryService, JsonElement geometry, int? geometrySrid)
    {
        ValidateFilterGeometry(geometry);

        var srid = geometrySrid ?? 4326;
        if (srid <= 0)
        {
            throw new GeoprocessingValidationException("'geometrySrid' must be a positive SRID/WKID.");
        }

        byte[]? wkb;
        try
        {
            wkb = geometryService.ConvertGeoJsonToWkb(geometry.GetRawText(), srid);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException
            or InvalidOperationException or InvalidCastException or NotSupportedException)
        {
            throw new GeoprocessingValidationException(
                "'geometry' was refused: it is not a valid GeoJSON geometry, or it exceeds the size or vertex "
                + "limits. Check the coordinates; if it is large, simplify it or split it into smaller parts "
                + "and query each part.");
        }

        return wkb is null
            ? throw new GeoprocessingValidationException("'geometry' could not be read as a GeoJSON geometry.")
            : SpatialFilter.Create(wkb, SpatialRelationship.Intersects, srid: srid);
    }

    private static void ValidateFilterGeometry(JsonElement geometry)
    {
        if (geometry.ValueKind != JsonValueKind.Object
            || !geometry.TryGetProperty("type", out var typeProperty)
            || typeProperty.ValueKind != JsonValueKind.String)
        {
            throw new GeoprocessingValidationException(
                "'geometry' must be a GeoJSON geometry object with 'type' and 'coordinates'.");
        }

        var type = typeProperty.GetString();
        if (type is null || !FilterGeometryTypes.Contains(type))
        {
            throw new GeoprocessingValidationException(
                $"'geometry' type '{type}' is not supported. Send a Point, LineString, Polygon, MultiPoint, "
                + "MultiLineString or MultiPolygon geometry object (the feature's geometry, not the Feature).");
        }
    }

    private sealed class FeatureProjectionOptions
    {
        public required IGeometryService GeometryService { get; init; }
        public required bool ReturnGeometry { get; init; }
        public required int GeometryPrecision { get; init; }
        public required IReadOnlySet<string> HiddenFields { get; init; }
        public required int MaxPayloadBytes { get; init; }
    }

    private sealed class BoundedFeaturePage
    {
        public required List<JsonNode> Features { get; init; }
        public required List<int> FeatureBytes { get; init; }
        public required bool Truncated { get; init; }

        public int PayloadBytes => FeatureBytes.Sum();

        public BoundedFeaturePage DropTrailingFeatures(int bytesToShed)
        {
            var keep = Features.Count;
            var shed = 0;
            while (keep > 0 && shed < bytesToShed)
            {
                keep--;
                shed += FeatureBytes[keep];
            }

            return new BoundedFeaturePage
            {
                Features = Features.GetRange(0, keep),
                FeatureBytes = FeatureBytes.GetRange(0, keep),
                Truncated = true,
            };
        }
    }

    private static BoundedFeaturePage ProjectBoundedPage(
        ImmutableArray<Feature> items,
        FeatureProjectionOptions options)
    {
        var features = new List<JsonNode>(items.Length);
        var featureBytes = new List<int>(items.Length);
        var payloadBytes = 0;
        var truncated = false;

        foreach (var feature in items)
        {
            var projected = ToMcpFeature(feature, options);
            var projectedBytes = Encoding.UTF8.GetByteCount(projected.ToJsonString());
            if (payloadBytes + projectedBytes > options.MaxPayloadBytes)
            {
                truncated = true;
                break;
            }

            features.Add(projected);
            featureBytes.Add(projectedBytes);
            payloadBytes += projectedBytes;
        }

        return new BoundedFeaturePage { Features = features, FeatureBytes = featureBytes, Truncated = truncated };
    }

    private static List<string> BuildPageWarnings(List<string> bboxWarnings, BoundedFeaturePage page)
    {
        if (!page.Truncated)
        {
            return bboxWarnings;
        }

        var warnings = new List<string>(bboxWarnings.Count + 1);
        warnings.AddRange(bboxWarnings);
        warnings.Add(page.Features.Count == 0
            ? "The first matching feature exceeded the response payload byte budget; re-query with returnGeometry=false or narrower outFields."
            : "Feature page was truncated to fit the response payload byte budget; page forward with cursor/resultOffset or pass returnGeometry=false.");
        return warnings;
    }

    private static JsonObject ToMcpFeature(Feature feature, FeatureProjectionOptions options)
    {
        JsonNode? geometryNode = null;
        if (options.ReturnGeometry)
        {
            var geometryJson = options.GeometryService.ConvertWkbToGeoJson(feature.Geometry);
            geometryNode = geometryJson is null ? null : JsonNode.Parse(geometryJson);
            if (geometryNode is not null)
            {
                QuantizeCoordinates(geometryNode, options.GeometryPrecision);
            }
        }

        return new JsonObject
        {
            ["id"] = feature.Id,
            ["attributes"] = ProjectAttributes(feature, options.HiddenFields),
            ["geometry"] = geometryNode
        };
    }

    private static JsonObject ProjectAttributes(Feature feature, IReadOnlySet<string> hiddenFields)
    {
        var attributes = new JsonObject();
        foreach (var pair in feature.Attributes)
        {
            if (hiddenFields.Contains(pair.Key))
            {
                continue;
            }

            attributes[pair.Key] = ToJsonValue(pair.Value);
        }

        return attributes;
    }

    private static void QuantizeCoordinates(JsonNode node, int precision)
    {
        if (precision < 0 || precision > MapToolSchemas.MaxGeometryPrecision)
        {
            return;
        }

        switch (node)
        {
            case JsonArray array:
                for (var i = 0; i < array.Count; i++)
                {
                    var element = array[i];
                    if (element is JsonValue value && value.TryGetValue<double>(out var coordinate))
                    {
                        array[i] = JsonValue.Create(Math.Round(coordinate, precision, MidpointRounding.AwayFromZero));
                    }
                    else if (element is not null)
                    {
                        QuantizeCoordinates(element, precision);
                    }
                }

                break;
            case JsonObject obj:
                foreach (var property in obj.Where(p => p.Value is not null))
                {
                    QuantizeCoordinates(property.Value!, precision);
                }

                break;
        }
    }

    private static JsonNode? ToJsonValue(object? value) => value switch
    {
        null => null,
        JsonElement { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } => null,
        JsonElement element => JsonNode.Parse(element.GetRawText()),
        string s => JsonValue.Create(s),
        bool b => JsonValue.Create(b),
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        short sh => JsonValue.Create(sh),
        byte bt => JsonValue.Create(bt),
        double d => double.IsFinite(d) ? JsonValue.Create(d) : null,
        float f => float.IsFinite(f) ? JsonValue.Create(f) : null,
        decimal m => JsonValue.Create(m),
        byte[] bytes => JsonValue.Create(Convert.ToBase64String(bytes)),
        DateOnly date => JsonValue.Create(date.ToString("O", CultureInfo.InvariantCulture)),
        TimeOnly time => JsonValue.Create(time.ToString("O", CultureInfo.InvariantCulture)),
        DateTime dt => JsonValue.Create(dt.ToString("O", CultureInfo.InvariantCulture)),
        DateTimeOffset dto => JsonValue.Create(dto.ToString("O", CultureInfo.InvariantCulture)),
        Guid g => JsonValue.Create(g.ToString()),
        _ => JsonValue.Create(value.ToString())
    };
}
