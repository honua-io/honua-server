// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit;

namespace Honua.Server.Tests.Infrastructure;

// For test classes that run the embedded migrations: they reshape the honua schema, so they get a
// database of their own instead of the one every other class shares.
public sealed class PrivateDatabaseFixtureAdapter : DatabaseFixtureAdapter
{
    protected override Task InitializeAsync(PostgresFixture postgres)
        => postgres.InitializePrivateDatabaseAsync(nameof(PrivateDatabaseFixtureAdapter));
}
