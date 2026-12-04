// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;

namespace Honua.Infrastructure.RateLimiting;

// General per-caller request limits, separate from the authentication and abuse throttles. Volumetric
// limiting belongs at the edge (WAF, load balancer), so this is off by default. The opt-in defaults leave
// room for a desktop GIS paging a layer and a web map with many layers panning and zooming.
internal sealed class RateLimitingOptions
{
    public const string ParentSectionName = "RateLimiting";
    public const string SectionName = "RateLimiting:General";

    public bool Enabled { get; set; }

    [Range(1, 100000, ErrorMessage = "GlobalRequestsPerMinute must be between 1 and 100000")]
    public int GlobalRequestsPerMinute { get; set; } = 6000;

    [Range(1, 100000, ErrorMessage = "QueryRequestsPerMinute must be between 1 and 100000")]
    public int QueryRequestsPerMinute { get; set; } = 3000;

    [Range(1, 10000, ErrorMessage = "UploadRequestsPerMinute must be between 1 and 10000")]
    public int UploadRequestsPerMinute { get; set; } = 60;

    [Range(1, 100000, ErrorMessage = "MetadataRequestsPerMinute must be between 1 and 100000")]
    public int MetadataRequestsPerMinute { get; set; } = 1200;
}
