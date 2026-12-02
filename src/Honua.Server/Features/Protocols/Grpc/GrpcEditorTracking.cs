// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Server.Features.Protocols.Grpc;

// Applies the shared editor-tracking rule to a gRPC edit batch: client values are dropped before
// validation, and stamps use the stored form of the matching gRPC wire value. An update leaves the
// creator and created-at fields to the partial-update writer, which keeps the stored values.
internal static class GrpcEditorTracking
{
    public static FeatureEditBatch OmitClientValues(MetadataV2Object resource, FeatureEditBatch batch)
        => EditorTrackingBatch.OmitClientValues(resource, batch);

    // The caller and instant for one ApplyEdits call, in the gRPC stored timestamp forms.
    public static EditorTrackingStamp CallerStamp(string? principalName, DateTimeOffset utcNow)
        => EditorTrackingBatch.StoredCallerStamp(principalName, utcNow);

    public static FeatureEditBatch Stamp(MetadataV2Object resource, FeatureEditBatch batch, EditorTrackingStamp stamp)
        => EditorTrackingBatch.Stamp(resource, batch, stamp);
}
