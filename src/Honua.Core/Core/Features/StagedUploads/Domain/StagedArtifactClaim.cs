// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.StagedUploads.Domain;

// Several jobs may read one artifact, so each holds its own lease under a HolderId such as its job id.
public sealed record StagedArtifactClaim(string Reference, string OwnerId, string HolderId);
