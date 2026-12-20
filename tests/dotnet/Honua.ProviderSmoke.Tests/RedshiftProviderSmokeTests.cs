// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ProviderSmoke.Tests;

[Trait("Provider", "Redshift")]
[Trait("Evidence", "RealWarehouse")]
public sealed class RedshiftProviderSmokeTests
{
    internal const string ConnectionEnvVar = "HONUA_REDSHIFT_TEST_CONNECTION";
    private const string SkipReason = "missing-credential:" + ConnectionEnvVar;

    [RequiredEnvironmentFact(ConnectionEnvVar, skipReason: SkipReason)]
    [Trait("Tier", "Slow")]
    public Task Redshift_LiveHttpSmokeFixture_IsConfigured()
        => throw new NotSupportedException(
            "Live Redshift HTTP-stack smoke fixture is not configured; provide a seeded Redshift fixture with " + ConnectionEnvVar + ".");
}
