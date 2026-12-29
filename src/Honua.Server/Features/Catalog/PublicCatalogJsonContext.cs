// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Metadata.Domain;
using Honua.Infrastructure.Models;

namespace Honua.Server.Features.Catalog;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ApiResponse<PublicCatalogSearchResponse>))]
[JsonSerializable(typeof(ApiResponse<PublicCatalogItem>))]
[JsonSerializable(typeof(ApiResponse<object>))]
internal sealed partial class PublicCatalogJsonContext : JsonSerializerContext;
