// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Styling;

internal static class GeoServicesStyleBuilder
{
    public static Dictionary<string, object?> BuildSymbol(
        MetadataV2GeometryType geometryType,
        StyleColor fillColor,
        StyleColor? outlineColor,
        double? lineWidth,
        double? size)
    {
        switch (geometryType)
        {
            case MetadataV2GeometryType.Point:
            case MetadataV2GeometryType.MultiPoint:
                return new Dictionary<string, object?>
                {
                    ["type"] = "esriSMS",
                    ["style"] = "esriSMSCircle",
                    ["color"] = fillColor.ToArray(),
                    ["size"] = size ?? StyleDefaults.DefaultPointSizePoints,
                    ["outline"] = outlineColor.HasValue
                        ? BuildOutlineSymbol(outlineColor.Value, lineWidth ?? StyleDefaults.DefaultOutlineWidthPoints)
                        : null
                };
            case MetadataV2GeometryType.LineString:
            case MetadataV2GeometryType.MultiLineString:
                return new Dictionary<string, object?>
                {
                    ["type"] = "esriSLS",
                    ["style"] = "esriSLSSolid",
                    ["color"] = fillColor.ToArray(),
                    ["width"] = lineWidth ?? StyleDefaults.DefaultLineWidthPoints
                };
            case MetadataV2GeometryType.Polygon:
            case MetadataV2GeometryType.MultiPolygon:
            case MetadataV2GeometryType.GeometryCollection:
            case MetadataV2GeometryType.Mixed:
                return new Dictionary<string, object?>
                {
                    ["type"] = "esriSFS",
                    ["style"] = "esriSFSSolid",
                    ["color"] = fillColor.ToArray(),
                    ["outline"] = outlineColor.HasValue
                        ? BuildOutlineSymbol(outlineColor.Value, lineWidth ?? StyleDefaults.DefaultOutlineWidthPoints)
                        : null
                };
            default:
                return new Dictionary<string, object?>
                {
                    ["type"] = "esriSLS",
                    ["style"] = "esriSLSSolid",
                    ["color"] = fillColor.ToArray(),
                    ["width"] = lineWidth ?? StyleDefaults.DefaultLineWidthPoints
                };
        }
    }

    public static Dictionary<string, object?> BuildOutlineSymbol(StyleColor color, double width)
    {
        return new Dictionary<string, object?>
        {
            ["type"] = "esriSLS",
            ["style"] = "esriSLSSolid",
            ["color"] = color.ToArray(),
            ["width"] = width
        };
    }
}
