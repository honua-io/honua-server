// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Server.Startup;

namespace Honua.TestKit;

// This assembly embeds the server's migrations under their original journal names.
internal static class TemplateMigrationManifest
{
    internal static readonly PostgresCoreSchemaMigrationManifest Manifest =
        CoreSchemaMigrationManifests.For(typeof(TemplateMigrationManifest).Assembly);
}
