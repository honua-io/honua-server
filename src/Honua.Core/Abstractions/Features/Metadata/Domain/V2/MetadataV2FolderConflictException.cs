// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Metadata.Domain.V2;

// The message names the folder rule that was hit and is safe to return to the caller.
public sealed class MetadataV2FolderConflictException(string message) : InvalidOperationException(message);
