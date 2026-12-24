// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Rendering;
using SkiaSharp;
using static Honua.Protocols.Ogc.Classic.OgcClassicRequestHelpers;

namespace Honua.Protocols.Ogc.Classic.Wms;

// The GetMap parameters that can be checked from the query string alone, before any layer is resolved.
internal static partial class WmsRequestHandlers
{
    private sealed record WmsMapRequest
    {
        public required string ServiceId { get; init; }
        public required MetadataV2Service Service { get; init; }
        public required WmsLayer[] AccessibleLayers { get; init; }
        public required WmsMapParametersResult Parameters { get; init; }
    }

    private readonly record struct WmsMapParametersResult(WmsMapParameters? Parameters, WmsParameterFault? Fault);

    private sealed record WmsParameterFault(string Code, string Message);

    private sealed record WmsMapParameters
    {
        public required string Layers { get; init; }
        public required string Styles { get; init; }
        public required WmsMapViewport Viewport { get; init; }
        public required WmsMapEncoding Encoding { get; init; }
        public required (bool Transparent, SKColor Color) Background { get; init; }
    }

    private sealed record WmsMapViewport(SkiaMapRenderer.RenderExtent Extent, int Srid, string NormalizedCrs)
    {
        public required (int Width, int Height) Size { get; init; }
    }

    private sealed record WmsMapEncoding(string ImageFormat, string ContentType, double? Dpi);

    private static WmsMapParametersResult ReadWmsMapParameters(IQueryCollection query)
    {
        if (!TryGetRequiredQueryValue(query, "LAYERS", out var layers))
        {
            return new(null, new("MissingParameterValue", "LAYERS parameter is required."));
        }

        if (!TryGetRequiredQueryValue(query, "STYLES", out var styles, allowEmpty: true))
        {
            return new(null, new("MissingParameterValue", "STYLES parameter is required."));
        }

        var (viewport, viewportFault) = ReadWmsMapViewport(query);
        if (viewport is null)
        {
            return new(null, viewportFault);
        }

        var (encoding, encodingFault) = ReadWmsMapEncoding(query);
        if (encoding is null)
        {
            return new(null, encodingFault);
        }

        var (transparent, color, backgroundFault) = ReadWmsBackground(query);
        return backgroundFault is not null
            ? new(null, backgroundFault)
            : new(new WmsMapParameters
            {
                Layers = layers,
                Styles = styles,
                Viewport = viewport,
                Encoding = encoding,
                Background = (transparent, color)
            }, null);
    }

    private static (WmsMapViewport? Viewport, WmsParameterFault? Fault) ReadWmsMapViewport(IQueryCollection query)
    {
        var invalidBbox = new WmsParameterFault(
            "InvalidParameterValue", "Invalid BBOX parameter. Expected format: xmin,ymin,xmax,ymax.");
        if (!TryGetRequiredQueryValue(query, "BBOX", out var bbox))
        {
            return (null, invalidBbox);
        }

        if (!TryGetRequiredWmsVersion(query, out var version))
        {
            return (null, new("MissingParameterValue", "VERSION parameter is required."));
        }

        if (!IsSupportedWmsVersion(version))
        {
            return (null, new("InvalidParameterValue", "Unsupported VERSION value. Supported values are 1.3.0 and 1.1.1."));
        }

        var crs = GetQueryValue(query, "CRS");
        var crsValue = string.IsNullOrWhiteSpace(crs) ? GetQueryValue(query, "SRS") : crs;
        if (!TryParseWmsCrs(crsValue, out var srid, out var normalizedCrs))
        {
            return (null, new("InvalidCRS", "Invalid or missing CRS/SRS parameter."));
        }

        if (!TryParseWmsBbox(bbox, normalizedCrs, version, out var extent))
        {
            return (null, invalidBbox);
        }

        var (width, height, sizeFault) = ReadWmsImageSize(query);
        return sizeFault is null
            ? (new WmsMapViewport(extent, srid, normalizedCrs) { Size = (width, height) }, null)
            : (null, sizeFault);
    }

    private static (int Width, int Height, WmsParameterFault? Fault) ReadWmsImageSize(IQueryCollection query)
    {
        var (width, widthFault) = ReadDimension("WIDTH");
        if (widthFault is not null)
        {
            return (0, 0, widthFault);
        }

        var (height, heightFault) = ReadDimension("HEIGHT");
        return (width, height, heightFault);

        (int Dimension, WmsParameterFault? Fault) ReadDimension(string name)
        {
            if (!TryGetRequiredQueryValue(query, name, out var value))
            {
                return (0, new("MissingParameterValue", $"{name} parameter is required."));
            }

            return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dimension) &&
                dimension is > 0 and <= WmsMaxImageDimension
                ? (dimension, null)
                : (0, new("InvalidParameterValue", $"{name} must be an integer between 1 and {WmsMaxImageDimension.ToString(CultureInfo.InvariantCulture)}."));
        }
    }

    private static (WmsMapEncoding? Encoding, WmsParameterFault? Fault) ReadWmsMapEncoding(IQueryCollection query)
    {
        if (!TryGetRequiredQueryValue(query, "FORMAT", out var format))
        {
            return (null, new("MissingParameterValue", "FORMAT parameter is required."));
        }

        if (!TryNormalizeWmsMapFormat(format, out var imageFormat, out var contentType))
        {
            return (null, new("InvalidFormat", "FORMAT must be image/png, image/png8, image/jpeg, or image/webp."));
        }

        var (dpi, dpiError) = ParseWmsFormatOptionsDpi(GetQueryValue(query, "FORMAT_OPTIONS"));
        if (dpiError is not null)
        {
            return (null, new("InvalidParameterValue", dpiError));
        }

        return IsSupportedWmsExceptionFormat(GetQueryValue(query, "EXCEPTIONS"))
            ? (new WmsMapEncoding(imageFormat, contentType, dpi), null)
            : (null, new("InvalidFormat", "Unsupported EXCEPTIONS format. Only XML exceptions are supported."));
    }

    private static (bool Transparent, SKColor Color, WmsParameterFault? Fault) ReadWmsBackground(IQueryCollection query)
    {
        if (!TryParseWmsTransparent(GetQueryValue(query, "TRANSPARENT"), out var transparent))
        {
            return (false, default, new("InvalidParameterValue", "TRANSPARENT must be TRUE or FALSE."));
        }

        var color = SKColors.White;
        var requestedColor = GetQueryValue(query, "BGCOLOR");
        if (!string.IsNullOrWhiteSpace(requestedColor) && !TryParseWmsBackgroundColor(requestedColor, out color))
        {
            return (false, default, new("InvalidParameterValue", "BGCOLOR must be formatted as 0xRRGGBB or #RRGGBB."));
        }

        return (transparent, color, null);
    }
}
