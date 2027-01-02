// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace Honua.Infrastructure.Services;

public sealed record GeoParquetStreamEncodingOptions
{
    public string ObjectIdFieldName { get; init; } = string.Empty;
    public bool ReturnGeometry { get; init; }
    public int? OutputSrid { get; init; }
    public bool ReturnZ { get; init; }
    public bool ReturnM { get; init; }
    public GeometryLimits GeometryLimits { get; init; } = new();
    public string[]? OutFields { get; init; }
    public ILogger? Logger { get; init; }
    public GeoParquetLimits? EncodingLimits { get; init; }
    public IReadOnlyDictionary<string, string>? FileMetadata { get; init; }

    // Query responses stay on 1.1 until client SDK readers decode Parquet GEOMETRY columns; exports choose 2.0.
    public GeoParquetOutputVersion Version { get; init; } = GeoParquetOutputVersion.V1_1;

    // Writes the object id column as UTF-8 text, for artifacts whose identity is the object id rendered as text.
    public bool ObjectIdAsText { get; init; }

    internal Func<int, GeoParquetFeatureWriter.BoundedParquetStream>? SpoolFactory { get; init; }
}
