// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit.Seeding;

namespace Honua.TestKit.Infrastructure;

public static class ServerTestData
{
    public static async Task SeedAsync(PostgresFixture fixture, string schemaName)
    {
        await fixture.ApplySeedAsync(ResolveSeedPath(), schemaName).ConfigureAwait(false);
    }

    private static string ResolveSeedPath()
        => RepositoryPaths.Resolve("tests", "seed", "server.yaml");
}
