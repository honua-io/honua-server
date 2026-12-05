// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Geoprocessing.Execution;

// Reflection-free System.Text.Json GeoJSON codec preserving 3D (Z) ordinates for Native AOT.
internal static class GeoJsonArtifactCodec
{
    internal static GeoJsonArtifactWriter SharedWriter => GeoJsonArtifactWriter.Shared;

    public static GeoJsonArtifactReader CreateReader()
        => CreateReader(srid: 4326);

    public static GeoJsonArtifactReader CreateReader(int srid)
        => new(srid);

    // Honua-produced rows carry their own SRID; a row without one stays unlabelled instead of becoming WGS 84.
    public static GeoJsonArtifactReader CreateProducerRowReader()
        => CreateReader(srid: 0);

    public static GeoJsonArtifactWriter CreateWriter()
        => GeoJsonArtifactWriter.Shared;
}
