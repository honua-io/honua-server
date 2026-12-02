// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Tasks;

internal sealed class WorkTaskRequestPhotoOptions
{
    public int? MaxPhotosPerRequest { get; set; }

    public long? MaxBytesPerRequest { get; set; }

    public int? MaxStagedPhotosPerPrincipal { get; set; }

    public long? MaxStagedBytesPerPrincipal { get; set; }

    public TimeSpan StagingLifetime { get; set; } = TimeSpan.FromHours(24);
}
