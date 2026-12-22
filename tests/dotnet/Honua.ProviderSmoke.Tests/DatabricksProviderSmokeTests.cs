// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.ProviderSmoke.Tests;

// The Databricks layer is a secondary provider behind a DuckDB primary, so every shared
// case, CQL2 and OData filters included, crosses the secondary-provider routing path.
[Trait("Provider", "Databricks")]
[Trait("Evidence", "StubHttpHandler")]
public sealed class DatabricksProviderSmokeTests(DatabricksProviderWebAppFixture fixture)
    : PrimaryProviderSmokeTestsBase, IClassFixture<DatabricksProviderWebAppFixture>
{
    protected override HttpClient Client => fixture.Client;

    [IntegrationTest]
    [Protocol(ProtocolNames.FeatureServer)]
    [Operation(Operations.Query)]
    [Endpoint("GET /rest/services/{id}/FeatureServer/{layerId}/query")]
    public async Task FeatureServer_QueryWithWhereClause_IsAnsweredByTheWarehouse()
    {
        var before = fixture.StubHandler.RequestCount;

        await ProviderSmokeProtocolChecks.AssertFeatureServerWhereAsync(Client);

        fixture.StubHandler.RequestCount.Should().BeGreaterThan(before);
    }
}
