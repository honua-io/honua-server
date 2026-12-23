// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.StagedUploads.Domain;

// A claimed artifact. The file name is what the uploader declared; it is not part of the public reference.
public sealed record StagedArtifact(StagedArtifactReference Reference, string FileName);
