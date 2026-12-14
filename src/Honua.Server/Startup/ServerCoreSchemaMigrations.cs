// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure.Migrations;

namespace Honua.Server.Startup;

internal static class ServerCoreSchemaMigrations
{
    internal static readonly PostgresCoreSchemaMigrationManifest Manifest =
        CoreSchemaMigrationManifests.For(typeof(ServerCoreSchemaMigrations).Assembly);
}
