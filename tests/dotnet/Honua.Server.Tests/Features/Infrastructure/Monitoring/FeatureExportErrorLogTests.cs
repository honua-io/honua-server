// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Features.Infrastructure.Monitoring;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Query)]
public sealed class FeatureExportErrorLogTests(UnreadableLayerHost host) : IClassFixture<UnreadableLayerHost>
{
    [IntegrationTest]
    [Endpoint("GET /ogc/features/collections/{collectionId}/items")]
    public async Task CsvExport_ThatCannotRead_LogsTheCauseOnceAndKeepsItFromTheClient()
    {
        host.Logs.Events.Clear();

        using var response = await host.App.Client.GetAsync("/ogc/features/collections/1/items?f=csv");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("unreadable", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        var logged = Assert.Single(host.Logs.Events, entry =>
            entry.Level == LogLevel.Error && entry.Category == "Honua.Infrastructure.ServerErrors");
        Assert.Contains("unreadable", logged.Exception!.ToString(), StringComparison.Ordinal);
        Assert.Equal(500, logged.Properties["StatusCode"]);
        Assert.False(string.IsNullOrWhiteSpace(logged.Properties["CorrelationId"]?.ToString()));
    }
}
