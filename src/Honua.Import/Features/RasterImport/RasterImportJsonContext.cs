// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Infrastructure.Models;

namespace Honua.Import.RasterImport;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(RasterImportResult))]
[JsonSerializable(typeof(RasterImportProgress))]
[JsonSerializable(typeof(RasterImportEndpoints.RasterFormatsResponse))]
[JsonSerializable(typeof(RasterImportEndpoints.UpdateRasterRequest))]
[JsonSerializable(typeof(RasterImportEndpoints.RasterMetadataResponse))]
[JsonSerializable(typeof(RasterImportEndpoints.SubmitStagedRasterImportRequest))]
[JsonSerializable(typeof(StagedRasterImportJobStatus))]
[JsonSerializable(typeof(SupportedRasterFormat))]
[JsonSerializable(typeof(RasterImportPhase))]
[JsonSerializable(typeof(OperationType))]
[JsonSerializable(typeof(OperationStatus))]
[JsonSerializable(typeof(ApiErrorResponse))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int[]))]
[JsonSerializable(typeof(TimeSpan))]
internal sealed partial class RasterImportJsonContext : JsonSerializerContext
{
}
