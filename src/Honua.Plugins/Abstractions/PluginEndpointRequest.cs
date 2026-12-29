// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;

namespace Honua.Plugins.Abstractions;

public sealed record PluginEndpointRequest(
    string Method,
    string Path,
    ImmutableDictionary<string, string?> RouteValues,
    ImmutableDictionary<string, string?> Query,
    ImmutableDictionary<string, string?> Headers,
    ReadOnlyMemory<byte> Body,
    string? Actor)
{
    public string? TenantId { get; init; }
}
