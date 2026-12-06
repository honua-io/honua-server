// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.Domain;

public sealed record RasterSampleCoordinates(int Srid, double[] X, double[] Y);

// A null entry denotes no intersecting footprint. A covered NoData pixel has an entry with null band values.
public sealed record RasterPointSamples(long RasterId, double? Resolution, Dictionary<int, object?>?[] BandValues);
