// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Metadata.Domain.V2;

public static class MetadataV2Advertising
{
    public static bool IsAdvertised(this MetadataV2Layer publication)
    {
        ArgumentNullException.ThrowIfNull(publication);
        return publication.Advertised;
    }

    public static bool IsAdvertisedAndRoutable(
        this MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(publication);
        return publication.Advertised && snapshot.IsRoutable(publication);
    }
}
