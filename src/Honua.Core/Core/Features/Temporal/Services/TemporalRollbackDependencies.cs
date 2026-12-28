// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Temporal.Abstractions;

namespace Honua.Core.Features.Temporal.Services;

public sealed class TemporalRollbackDependencies
{
    public required ITemporalHistoryStore HistoryStore { get; init; }

    public required IFeatureWriter FeatureWriter { get; init; }

    public required IChangeTracker ChangeTracker { get; init; }

    public required ITemporalRollbackAnnouncer Announcer { get; init; }

    public LayerReadSecurityResolver? ReadSecurity { get; init; }

    public IRlsPolicyStore? RlsPolicyStore { get; init; }

    public IFieldMaskPolicyStore? FieldMaskPolicyStore { get; init; }

    public IMetadataV2GraphProvider? GraphProvider { get; init; }
}
