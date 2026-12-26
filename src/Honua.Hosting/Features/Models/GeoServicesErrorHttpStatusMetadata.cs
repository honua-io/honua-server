// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Infrastructure.Models;

// Marks a GeoServices endpoint (such as binary attachment downloads) whose error envelope must
// carry the matching HTTP status code so clients do not treat an error body as file content.
internal sealed class GeoServicesErrorHttpStatusMetadata
{
    internal static GeoServicesErrorHttpStatusMetadata Instance { get; } = new();
}
