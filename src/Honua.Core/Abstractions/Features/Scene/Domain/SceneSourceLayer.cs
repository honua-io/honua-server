// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Scene.Domain;

public sealed record SceneSourceLayer(MetadataV2Object Resource, int StorageLayerId)
{
    public MetadataV2StorageBinding? StorageBinding { get; init; }

    public MetadataV2GraphSnapshot? Snapshot { get; init; }

    // The published layer whose rows the scene shows; null when the dataset is not published.
    public MetadataV2Layer? PublishedLayer { get; init; }
}
