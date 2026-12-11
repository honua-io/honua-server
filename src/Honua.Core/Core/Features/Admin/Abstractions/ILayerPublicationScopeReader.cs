// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;

namespace Honua.Core.Features.Admin.Abstractions;

public interface ILayerPublicationScopeReader
{
    // The fingerprint a pinned publish must still find when it commits; see LayerPublicationScope.
    Task<string> ReadPublicationScopeAsync(LayerPublicationTarget target, CancellationToken cancellationToken = default);
}
