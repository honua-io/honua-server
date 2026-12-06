// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Features.Admin.Models;

public sealed class ObjectStorageSetupResponse
{
    public required string ExternalId { get; init; }

    public string? QuickCreateUrl { get; init; }

    public required string RoleNamePrefix { get; init; }

    // The principal the honua-connection-* role must trust; null when this server does not know it.
    public string? TrustedPrincipalArn { get; init; }

    // The value of the role's required honua-installation tag; null when this server does not know it.
    public string? InstallationId { get; init; }

    // One sentence per value above that this server does not know, saying where to find it.
    public IReadOnlyList<string> UnknownValueNotes { get; init; } = [];
}

public sealed class ObjectStorageConnectionCreatedResponse
{
    public required Guid Id { get; init; }

    public required string Name { get; init; }
}

public sealed class ObjectStorageBrowseResponse
{
    public required string Bucket { get; init; }

    public required string Prefix { get; init; }

    public IReadOnlyList<string> Folders { get; init; } = [];

    public IReadOnlyList<ObjectStorageObjectResponse> Objects { get; init; } = [];

    public bool Truncated { get; init; }

    // Pass back as continuationToken to read the next page of the same prefix.
    public string? NextContinuationToken { get; init; }
}

public sealed class ObjectStorageObjectResponse
{
    public required string Key { get; init; }

    public long? Bytes { get; init; }

    // "cog", "geotiff", "pmtiles", "geoparquet" or "other", detected from the file header.
    public required string Kind { get; init; }

    public DateTimeOffset? LastModified { get; init; }
}
