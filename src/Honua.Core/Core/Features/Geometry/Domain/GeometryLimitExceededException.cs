// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Core.Features.Geometry.Domain;

// The message names the count and the limit and carries no input text, so every protocol can
// return it to the caller as-is.
public sealed class GeometryLimitExceededException : ArgumentException
{
    public GeometryLimitExceededException(string message)
        : base(message)
    {
    }

    public static string TooManyVerticesMessage(long vertexCount, long maxVertices)
        => string.Format(CultureInfo.InvariantCulture,
            "Geometry has {0:N0} vertices, exceeds maximum allowed ({1:N0})", vertexCount, maxVertices);

    public static string TooManyRingsMessage(long ringCount, long maxRings)
        => string.Format(CultureInfo.InvariantCulture,
            "Geometry has {0:N0} rings, exceeds maximum allowed ({1:N0})", ringCount, maxRings);
}
