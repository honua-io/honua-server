// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Configuration;

// Endpoint metadata for a route that accepts a file upload larger than an edit request. Limits
// enforcement grants such a route its declared ceiling, or its ImportPayloadSize ceiling when none is
// declared, whatever content type the request declares; every other route stays on the edit ceiling.
public sealed class StreamedUploadEndpointMetadata
{
    private StreamedUploadEndpointMetadata(long? maxRequestBytes)
    {
        MaxRequestBytes = maxRequestBytes;
    }

    public static StreamedUploadEndpointMetadata Instance { get; } = new(maxRequestBytes: null);

    public long? MaxRequestBytes { get; }

    public static StreamedUploadEndpointMetadata WithCeiling(long maxRequestBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRequestBytes, 1);
        return new StreamedUploadEndpointMetadata(maxRequestBytes);
    }
}
