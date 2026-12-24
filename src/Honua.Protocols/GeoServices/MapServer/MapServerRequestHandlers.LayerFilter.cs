// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Rendering;
using static Honua.Infrastructure.Rendering.RasterMapRenderingPipeline;

namespace Honua.Protocols.GeoServices.MapServer;

internal static partial class MapServerEndpoints
{
    private sealed class CallerLayerFilterRequest
    {
        public required HttpContext Context { get; init; }
        public required IFilterExpressionService FilterExpressionService { get; init; }
        public required MetadataV2Object Resource { get; init; }
        public required Dictionary<int, string?> LayerDefs { get; init; }
        public required int LayerId { get; init; }
        public required int PublicLayerId { get; init; }
        public string? DefinitionExpression { get; init; }
        public string? TimeValue { get; init; }
        public string? TimeRelationValue { get; init; }
        public (RasterStyleSources Sources, MetadataV2ServiceLayerTriple Layer)? DefaultStyle { get; init; }
        public required Dictionary<int, LayerTimeOptions> LayerTimeOptions { get; init; }
    }

    private readonly record struct CallerLayerFilterResult(
        MetadataV2Object? CallerResource,
        SqlFragment? SqlFilter,
        string? Error)
    {
        public PreparedRasterStyle? PreparedStyle { get; init; }
    }

    private static async Task<CallerLayerFilterResult> ResolveCallerLayerFilterAsync(
        CallerLayerFilterRequest request,
        CancellationToken cancellationToken)
    {
        request.LayerDefs.TryGetValue(request.PublicLayerId, out var layerDef);
        var combinedDefinition = CombineDefinitionExpressions(request.DefinitionExpression, layerDef);
        var callerStyle = await TryPrepareDefaultStyleAsync(request, cancellationToken).ConfigureAwait(false);
        var callerResource = callerStyle is null
            ? await GeoServicesWithheldFields.HideMaskedFieldsAsync(
                request.Context, request.Resource, cancellationToken).ConfigureAwait(false)
            : callerStyle.Resource;
        if (FindWithheldFieldError(request.FilterExpressionService, callerResource, combinedDefinition) is { } withheldError)
        {
            return new CallerLayerFilterResult(null, null, withheldError);
        }

        var timeResolution = GeoServicesLayerTimeResolver.ResolveEffectiveTimeParameters(new EffectiveTimeRequest
        {
            GlobalTime = request.TimeValue,
            GlobalTimeRelation = request.TimeRelationValue,
            Target = new LayerTimeTarget(request.LayerId, request.PublicLayerId),
            LayerTimeOptions = request.LayerTimeOptions
        });
        if (!timeResolution.IsValid)
        {
            return new CallerLayerFilterResult(null, null, timeResolution.Error ?? "Invalid time parameter.");
        }

        if (!TryBuildLayerSqlFilter(
                request.FilterExpressionService, request.Resource, combinedDefinition,
                timeResolution.EffectiveTime, timeResolution.EffectiveTimeRelation,
                out var sqlFilter, out var filterError))
        {
            return new CallerLayerFilterResult(null, null, filterError ?? "Invalid filter parameter.");
        }

        return new CallerLayerFilterResult(callerResource, sqlFilter, null) { PreparedStyle = callerStyle?.Style };
    }

    // Only plain exports can prepare the default style during schema resolution. Dynamic
    // renderers, filters, time options and KML use the independent caller schema check.
    private static ValueTask<PreparedCallerStyle?> TryPrepareDefaultStyleAsync(
        CallerLayerFilterRequest request, CancellationToken cancellationToken)
    {
        if (request.DefaultStyle is not { } style || !ReferenceEquals(style.Layer.Resource, request.Resource) ||
            request.DefinitionExpression is not null || request.LayerDefs.Count != 0 ||
            request.TimeValue is not null || request.TimeRelationValue is not null || request.LayerTimeOptions.Count != 0)
        {
            return ValueTask.FromResult<PreparedCallerStyle?>(null);
        }

        var masks = request.Context.RequestServices.GetService<IFieldMaskSource>();
        return TryPrepareCallerStyleAsync(style.Sources with { Masks = masks }, style.Layer, cancellationToken);
    }
}
