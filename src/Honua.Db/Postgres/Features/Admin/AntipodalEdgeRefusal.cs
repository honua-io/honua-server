// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Domain;
using Npgsql;

namespace Honua.Db.Postgres.Features.Admin;

// The features table indexes every geometry as geography, and PostGIS cannot build a geography
// edge between antipodal points, such as a meridian from pole to pole.
internal static class AntipodalEdgeRefusal
{
    public const string Message =
        "A geometry has an edge between two points 180 degrees apart, such as a meridian from pole to pole. "
        + "Add a vertex partway along that edge, then publish again.";

    public static bool Matches(PostgresException exception)
        => exception.SqlState == PostgresErrorCodes.InternalError
            && exception.MessageText.Contains("Antipodal", StringComparison.OrdinalIgnoreCase);

    public static LayerPublishingException Create() => new(LayerPublishingErrorKind.Validation, Message);
}
