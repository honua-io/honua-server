// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal static class RendererSymbols
{
    public static Dictionary<string, object?> Build(MetadataV2GeometryType geometryType, int[] rgb, int fillAlpha)
    {
        var strokeColor = new[] { rgb[0], rgb[1], rgb[2], 255 };
        var outline = new Dictionary<string, object?>
        {
            ["type"] = "esriSLS",
            ["style"] = "esriSLSSolid",
            ["color"] = strokeColor,
            ["width"] = 1
        };

        return geometryType switch
        {
            MetadataV2GeometryType.Point or MetadataV2GeometryType.MultiPoint => new Dictionary<string, object?>
            {
                ["type"] = "esriSMS",
                ["style"] = "esriSMSCircle",
                ["color"] = strokeColor,
                ["size"] = 6,
                ["outline"] = outline
            },
            MetadataV2GeometryType.LineString or MetadataV2GeometryType.MultiLineString => new Dictionary<string, object?>
            {
                ["type"] = "esriSLS",
                ["style"] = "esriSLSSolid",
                ["color"] = strokeColor,
                ["width"] = 2
            },
            // Polygons, and generic-geometry layers: the fill's outline also draws their lines.
            _ => new Dictionary<string, object?>
            {
                ["type"] = "esriSFS",
                ["style"] = "esriSFSSolid",
                ["color"] = new[] { rgb[0], rgb[1], rgb[2], fillAlpha },
                ["outline"] = outline
            }
        };
    }
}
