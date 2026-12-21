// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Temporal.Domain;

namespace Honua.Core.Features.Temporal.Services;

// Reasons the change log does not hold enough to return a layer to a checkpoint.
internal static class TemporalRollbackBlockers
{
    public static ImmutableArray<TemporalRollbackFinding> Find(TemporalRollbackScope scope, MetadataV2Object resource)
    {
        var blockers = ImmutableArray.CreateBuilder<TemporalRollbackFinding>();
        if (scope.FeaturesWithoutImage > 0)
        {
            blockers.Add(new TemporalRollbackFinding(
                Code: "snapshot-unavailable",
                Severity: TemporalRollbackFindingSeverity.Error,
                Message: $"The change log did not keep the earlier state of {scope.FeaturesWithoutImage} changed or deleted features, so they cannot be restored."));
        }

        if (scope.DeletedFeatures > 0 && MetadataV2EditingConfiguration.SupportsAttachments(resource))
        {
            blockers.Add(new TemporalRollbackFinding(
                Code: "attachments-unavailable",
                Severity: TemporalRollbackFindingSeverity.Error,
                Message: $"This layer supports attachments, and the change log does not keep attachments of deleted features, so the {scope.DeletedFeatures} features deleted since the checkpoint cannot be re-created."));
        }

        return blockers.ToImmutable();
    }
}
