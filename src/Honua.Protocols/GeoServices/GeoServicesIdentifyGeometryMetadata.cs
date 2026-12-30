// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.GeoServices;

internal sealed class GeoServicesIdentifyGeometryMetadata : GeoServicesQueryGeometryMetadata
{
    internal static new GeoServicesIdentifyGeometryMetadata Instance { get; } = new();

    // Identify also accepts the unquoted {x: 1, y: 2} literal, which is not JSON.
    public override string? Validate(string value, int maxVertices, CancellationToken cancellationToken = default)
        => GeoServicesPointGeometryParser.TryParsePointLiteral(value, out _, out _)
            ? null
            : base.Validate(value, maxVertices, cancellationToken);
}
