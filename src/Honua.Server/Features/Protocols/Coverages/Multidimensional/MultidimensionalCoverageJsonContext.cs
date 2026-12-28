// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Server.Features.Protocols.Coverages.Multidimensional.Models;

namespace Honua.Server.Features.Protocols.Coverages.Multidimensional;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(RegisterMultidimensionalCoverageRequest))]
[JsonSerializable(typeof(MultidimensionalCoverageRegistrationResponse))]
[JsonSerializable(typeof(MultidimensionalCoverageRegistrationResponse[]))]
[JsonSerializable(typeof(MultidimensionalCoverageScanJobResponse))]
[JsonSerializable(typeof(MultidimensionalScanDocument))]
[JsonSerializable(typeof(MultidimensionalScanConventions))]
[JsonSerializable(typeof(MultidimensionalScanCrsConvention))]
[JsonSerializable(typeof(MultidimensionalScanTemporalConvention))]
[JsonSerializable(typeof(MultidimensionalScanVerticalConvention))]
[JsonSerializable(typeof(MultidimensionalScanGroup))]
[JsonSerializable(typeof(MultidimensionalScanGroup[]))]
[JsonSerializable(typeof(MultidimensionalScanExtent))]
[JsonSerializable(typeof(MultidimensionalScanResolution))]
[JsonSerializable(typeof(MultidimensionalScanTemporal))]
[JsonSerializable(typeof(MultidimensionalScanVertical))]
[JsonSerializable(typeof(MultidimensionalScanVariable))]
[JsonSerializable(typeof(MultidimensionalScanVariable[]))]
[JsonSerializable(typeof(MultidimensionalScanDimension))]
[JsonSerializable(typeof(MultidimensionalScanDimension[]))]
[JsonSerializable(typeof(MultidimensionalScanChunkLayout))]
[JsonSerializable(typeof(MultidimensionalScanOmission))]
[JsonSerializable(typeof(MultidimensionalScanOmission[]))]
[JsonSerializable(typeof(MultidimensionalScanProblem))]
[JsonSerializable(typeof(MultidimensionalCoverageDerivedLinks))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
[JsonSerializable(typeof(long))]
internal sealed partial class MultidimensionalCoverageJsonContext : JsonSerializerContext
{
}
