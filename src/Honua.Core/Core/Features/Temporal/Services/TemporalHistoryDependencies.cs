// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Temporal.Abstractions;

namespace Honua.Core.Features.Temporal.Services;

public sealed class TemporalHistoryDependencies
{
    public required IMetadataV2GraphProvider GraphProvider { get; init; }

    public required IChangeTracker ChangeTracker { get; init; }

    public required IFeatureReader FeatureReader { get; init; }

    public required ITemporalHistoryStore HistoryStore { get; init; }

    public required ITemporalCheckpointResolver CheckpointResolver { get; init; }

    public required ITemporalMaskingPolicy MaskingPolicy { get; init; }

    public required ITemporalRollbackRunner RollbackRunner { get; init; }

    public LayerReadSecurityResolver? ReadSecurity { get; init; }

    public IRlsPolicyStore? RlsPolicyStore { get; init; }

    public IFieldMaskPolicyStore? FieldMaskPolicyStore { get; init; }
}
