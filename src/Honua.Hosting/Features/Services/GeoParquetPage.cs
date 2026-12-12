// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Infrastructure.Services;

// One materialized page of features and the resource that describes their fields and CRS.
public sealed record GeoParquetPage(QueryResult<Feature> Result, MetadataV2Object Resource);
