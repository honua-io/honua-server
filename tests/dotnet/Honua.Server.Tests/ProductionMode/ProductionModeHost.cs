// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit;

namespace Honua.Server.Tests.ProductionMode;

// One Production-mode server per test class: tests create their own keys and records, so they share it.
public sealed class ProductionModeHost : IAsyncLifetime
{
    public WebAppFixture Fixture { get; } = new WebAppFixture().UseProductionMode();

    public HttpClient CreateClient(string? apiKey = null)
        => Fixture.CreateClient(client =>
        {
            if (apiKey is not null)
            {
                client.DefaultRequestHeaders.Add("X-API-Key", apiKey);
            }
        });

    public Task InitializeAsync() => Fixture.InitializeAsync();

    public Task DisposeAsync() => Fixture.DisposeAsync();
}
