// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.SensorThings.Abstractions;
using Honua.Db.Postgres.Features.SensorThings;
using Npgsql;

namespace Honua.TestKit.Infrastructure;

public static class SensorThingsStoreFactory
{
    // The production store bound to one configured schema, for databases a host cannot serve.
    public static ISensorThingsEntityStore Create(NpgsqlDataSource dataSource, string schema, IDatabaseSchemaGuard schemaGuard)
        => new PostgresObservationStore(
            new TestDatabaseConnectionProvider(dataSource),
            schemaGuard,
            TemplateMigrationManifest.Manifest,
            schemaName: schema);
}
