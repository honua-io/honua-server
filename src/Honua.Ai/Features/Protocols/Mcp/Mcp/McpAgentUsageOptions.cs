// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Ai.Protocols.Mcp;

public sealed class McpAgentUsageOptions
{
    public bool CaptureAgentIntent { get; set; }

    public int MaxTrackedBuckets { get; set; } = 512;

    public int MaxIntentLength { get; set; } = 240;

    public int MaxIntentSamplesPerBucket { get; set; } = 5;

    public int DefaultWindowMinutes { get; set; } = 60;
}
