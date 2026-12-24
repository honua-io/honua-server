// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.StagedUploads;

public sealed class StagedUploadOptions
{
    public const string SectionName = "StagedUploads";
    public const int MaxPartCount = 10_000;

    public long MaxFileBytes { get; set; } = 50L * 1024 * 1024 * 1024;

    // Counted over every server that shares the database.
    public int MaxOpenSessions { get; set; } = 100;

    // The declared sizes of all uploads whose files are still stored, counted over every server that shares the database.
    public long MaxStagedBytes { get; set; } = 250L * 1024 * 1024 * 1024;

    public int PartBytes { get; set; } = 8 * 1024 * 1024;

    public TimeSpan SessionLifetime { get; set; } = TimeSpan.FromHours(24);

    public TimeSpan ArtifactRetention { get; set; } = TimeSpan.FromDays(7);

    // How long a closed session stays readable before its row and any late files are removed.
    public TimeSpan TombstoneRetention { get; set; } = TimeSpan.FromDays(7);

    public TimeSpan MaxLeaseDuration { get; set; } = TimeSpan.FromHours(1);
}
