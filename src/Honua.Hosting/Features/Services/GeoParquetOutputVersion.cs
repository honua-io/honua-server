// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Services;

// 2.0 writes a native Parquet GEOMETRY column; 1.1 writes WKB in a plain BYTE_ARRAY column for readers
// that predate the Parquet geospatial logical types.
public enum GeoParquetOutputVersion
{
    V2_0,
    V1_1
}
