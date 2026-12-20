// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ProviderSmoke.Tests;

[Trait("Provider", "Snowflake")]
[Trait("Evidence", "RealWarehouse")]
public sealed class SnowflakeProviderSmokeTests
{
    internal const string ConnectionEnvVar = "HONUA_SNOWFLAKE_TEST_CONNECTION";
    private const string SkipReason = "missing-credential:" + ConnectionEnvVar;

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: SkipReason)]
    [Trait("Tier", "Slow")]
    public Task Snowflake_LiveHttpSmokeFixture_IsConfigured()
        => throw new NotSupportedException(
            "Live Snowflake HTTP-stack smoke fixture is not configured; provide a seeded Snowflake fixture with " + ConnectionEnvVar + ".");
}
