// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;

namespace Honua.Server.Features.Admin.Models;

public sealed record LayerDeletionConflict
{
    public required IReadOnlyList<LayerReference> References { get; init; }
}
