// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite;
using NetTopologySuite.IO;
using Newtonsoft.Json;

namespace Honua.Infrastructure.Geometries;

// GeoJSON positions carry an optional third ordinate, the height (RFC 7946 §3.1.1). The library reader
// defaults to two dimensions and drops it; every edit input keeps the height a client sends.
internal static class GeoJsonReaders
{
    public static GeoJsonReader Create()
        => new(NtsGeometryServices.Instance.CreateGeometryFactory(), new JsonSerializerSettings(), dimension: 3);
}
