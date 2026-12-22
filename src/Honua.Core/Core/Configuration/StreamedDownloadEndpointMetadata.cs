// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Configuration;

// Endpoint metadata for a route that sends a stored or generated file. The transfer time depends on the
// file size and the client's connection, so limits enforcement does not apply the request timeout to it.
public sealed class StreamedDownloadEndpointMetadata
{
    private StreamedDownloadEndpointMetadata()
    {
    }

    public static StreamedDownloadEndpointMetadata Instance { get; } = new();
}
