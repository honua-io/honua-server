// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Configuration;

// Endpoint metadata for a route that accepts a file upload larger than an edit request. Limits
// enforcement grants such a route its ImportPayloadSize ceiling whatever content type the request
// declares; every other route stays on the edit ceiling.
public sealed class StreamedUploadEndpointMetadata
{
    private StreamedUploadEndpointMetadata()
    {
    }

    public static StreamedUploadEndpointMetadata Instance { get; } = new();
}
