// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Styling.Domain;

// Shared reason when a pinned style preset proposal's target layer or before/after style moved before approval.
public static class StylePresetProposalTargetChanged
{
    public const string ProposalReason =
        "The target layer or style preset changed after this proposal was submitted. Submit a fresh proposal.";
}
