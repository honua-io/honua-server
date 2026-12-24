// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FeatureStore.Services;

public sealed class PublishedLayerNotNamedException(string resourceId)
    : InvalidOperationException(
        $"Dataset '{resourceId}' is published as layers with different filters, and this request does not say which layer it is for.");
