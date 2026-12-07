// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.Postgres.Features.FeatureStore.Services;

// ST_AsGeobuf leaves out a row whose geometry is NULL and takes the coordinate dimensions of every row from the
// first geometry it encodes. A NULL geometry is encoded as an empty collection with the layer's declared
// dimensions, so the row is kept and a leading NULL neither drops Z from later rows nor adds Z to a 2D layer.
internal static class GeobufGeometrySql
{
    internal const string Encoder = "ST_AsGeobuf";

    internal static string KeepRowsWithoutGeometry(string geometryExpression, MetadataV2Object resource)
    {
        var dimensions = (resource.Display?.HasZ == true, resource.Display?.HasM == true) switch
        {
            (true, true) => " ZM",
            (true, false) => " Z",
            (false, true) => " M",
            _ => string.Empty
        };
        return $"COALESCE({geometryExpression}, 'GEOMETRYCOLLECTION{dimensions} EMPTY'::geometry)";
    }
}
