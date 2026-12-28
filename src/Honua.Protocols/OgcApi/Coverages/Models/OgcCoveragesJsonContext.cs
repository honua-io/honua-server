// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Coverages.Models;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(LandingPage))]
[JsonSerializable(typeof(ConformanceDeclaration))]
[JsonSerializable(typeof(Link))]
[JsonSerializable(typeof(Extent))]
[JsonSerializable(typeof(SpatialExtent))]
[JsonSerializable(typeof(TemporalExtent))]
[JsonSerializable(typeof(OgcCoverageCollections))]
[JsonSerializable(typeof(OgcCoverageCollection))]
[JsonSerializable(typeof(CoverageGrid))]
[JsonSerializable(typeof(CoverageDomain))]
[JsonSerializable(typeof(CoverageAxis))]
[JsonSerializable(typeof(CoverageSchema))]
[JsonSerializable(typeof(CoverageSchemaProperty))]
[JsonSerializable(typeof(GeoZarrCoverageDescriptor))]
[JsonSerializable(typeof(GeoZarrCoverageLevelDescriptor))]
[JsonSerializable(typeof(GeoZarrCoverageTileMatrixSet))]
[JsonSerializable(typeof(GeoZarrCoverageTileMatrix))]
[JsonSerializable(typeof(ImmutableArray<Link>))]
[JsonSerializable(typeof(ImmutableArray<string>))]
[JsonSerializable(typeof(ImmutableArray<int>))]
[JsonSerializable(typeof(ImmutableArray<double>))]
[JsonSerializable(typeof(ImmutableArray<GeoZarrCoverageLevelDescriptor>))]
[JsonSerializable(typeof(ImmutableArray<GeoZarrCoverageTileMatrix>))]
[JsonSerializable(typeof(ImmutableArray<ImmutableArray<double>>))]
[JsonSerializable(typeof(ImmutableDictionary<string, CoverageAxis>))]
[JsonSerializable(typeof(ImmutableDictionary<string, CoverageSchemaProperty>))]
internal sealed partial class OgcCoveragesJsonContext : JsonSerializerContext
{
}
