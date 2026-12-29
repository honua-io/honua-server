// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Rendering;

internal static partial class RasterMapRenderingPipelineLog
{
    [LoggerMessage(
        EventId = 3470,
        Level = LogLevel.Warning,
        Message = "PostGIS extent transform failed from SRID {FromSrid} to {ToSrid}")]
    public static partial void PostGisExtentTransformFailed(
        ILogger logger,
        int fromSrid,
        int toSrid,
        Exception exception);

    [LoggerMessage(
        EventId = 3471,
        Level = LogLevel.Warning,
        Message = "Failed to resolve style '{StyleId}' for styled vector render; falling back to the layer's bound style")]
    public static partial void StyleResolutionFailed(
        ILogger logger,
        string styleId,
        Exception exception);

    [LoggerMessage(
        EventId = 3472,
        Level = LogLevel.Error,
        Message = "Native map-rendering runtime (SkiaSharp) failed to load while rendering {LayerCount} layer(s) at {Width}x{Height}; the deployed runtime image cannot rasterize maps. Surfacing a capability error.")]
    public static partial void RenderingRuntimeUnavailable(
        ILogger logger,
        int layerCount,
        int width,
        int height,
        Exception exception);

    [LoggerMessage(
        EventId = 3477,
        Level = LogLevel.Warning,
        Message = "Circles of radius {Radius} painted directly differ from Skia. Skia draws them until the server restarts; maps stay correct but render more slowly")]
    public static partial void CircleTableMismatch(ILogger logger, int radius);

    [LoggerMessage(
        EventId = 3478,
        Level = LogLevel.Warning,
        Message = "Failed to compare circles of radius {Radius} with Skia. Skia draws them until the server restarts; maps stay correct but render more slowly")]
    public static partial void CircleTableVerificationFailed(ILogger logger, int radius, Exception exception);

    [LoggerMessage(
        EventId = 3479,
        Level = LogLevel.Warning,
        Message = "Saved drawingInfo for layer {StorageLayerId} ('{LayerName}') could not be converted; falling back to catalog or default style.")]
    public static partial void SavedDrawingInfoConversionFailed(
        ILogger logger,
        int storageLayerId,
        string layerName,
        Exception exception);

    [LoggerMessage(
        EventId = 3480,
        Level = LogLevel.Warning,
        Message = "Saved MapLibre style JSON could not be parsed; falling back to default rendering.")]
    public static partial void StyleJsonParseFailed(ILogger logger, Exception exception);
}
