// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Models;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

internal sealed partial class PbfQueryFormatter
{
    // outStatistics with f=pbf: a FeatureResult with the statistics fields and one attribute-only
    // feature per group, as ArcGIS returns it.
    public static (byte[] response, string contentType) FormatStatisticsAsPbf(QueryResponse statistics)
    {
        var fields = statistics.Fields ?? [];
        var features = statistics.Features ?? [];
        var fieldSpecs = BuildFieldSpecs(fields, objectIdFieldName: string.Empty);
        var writer = new ProtobufWriter(128 + (features.Length * 64));
        try
        {
            writer.WriteString(1, PbfVersion);
            var queryPosition = writer.BeginMessage(2);
            var featurePosition = writer.BeginMessage(1);
            writer.WriteBool(9, statistics.ExceededTransferLimit);
            foreach (var field in fields)
            {
                var fieldMsg = new ProtobufWriter(64);
                fieldMsg.WriteString(1, field.Name);
                fieldMsg.WriteEnum(2, MapPbfFieldType(field.Type));
                fieldMsg.WriteString(3, field.Alias ?? field.Name);
                writer.WriteMessage(13, ref fieldMsg);
                fieldMsg.Dispose();
            }

            foreach (var row in features)
            {
                var feature = new Feature { Id = 0, Geometry = null, Attributes = row.Attributes.ToImmutableDictionary(StringComparer.OrdinalIgnoreCase) };
                var featureMsg = new ProtobufWriter(64);
                WriteFeature(ref featureMsg, feature, fieldSpecs, returnGeometry: false, returnZ: false, returnM: false,
                    new GeometryLimits(), DefaultQuantizationScale, quantizationTransform: null);
                writer.WriteMessage(15, ref featureMsg);
                featureMsg.Dispose();
            }

            writer.EndMessage(featurePosition);
            writer.EndMessage(queryPosition);
            return (writer.ToArrayAndDispose(), "application/x-protobuf");
        }
        finally
        {
            writer.Dispose();
        }
    }
}
