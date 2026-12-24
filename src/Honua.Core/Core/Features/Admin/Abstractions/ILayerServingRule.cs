// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Admin.Abstractions;

// Checks a catalog change that makes layers of a service available, before it is stored.
public interface ILayerServingRule
{
    // Returns why the layers cannot be served together after the change, or null when they can.
    string? DescribeRefusal(MetadataV2GraphSnapshot current, MetadataV2GraphSnapshot candidate);
}
