// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Infrastructure.Middleware;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTest]
    [Protocol(TestProtocols.FeatureServer)]
    [Operation(Operations.Create)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_PassForOneMetadataEnvironment_LeavesTheEditForAnother()
    {
        await PublishEditableCopyAsync();
        await AddFeatureAsync("""{"attributes":{"name":"Far","population":1},"geometry":{"x":10,"y":20}}""");
        await RunEditedExtentPassAsync();

        _ = new SchemaContext { CurrentSchema = _fixture.CurrentSchema };
        using var scope = _fixture.Services.CreateScope();
        var refreshed = await scope.ServiceProvider.GetRequiredService<ILayerPublishingService>().RefreshEditedLayerExtentsAsync(
            scope.ServiceProvider.GetRequiredService<IDatabaseConnectionProvider>().GetConnectionString(),
            $"second-{_serviceName}",
            CancellationToken.None);

        refreshed.Should().Contain(result => string.Equals(result.ServiceName, _serviceName, StringComparison.OrdinalIgnoreCase),
            "each metadata environment writes its own graph, so it keeps its own progress through the edits");
    }
}
