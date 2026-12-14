// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Admin;

public sealed partial class LayerPublishingIntegrationTests
{
    [IntegrationTheory]
    [Operation(Operations.Create)]
    [Protocol(TestProtocols.Admin)]
    [Endpoint("POST /api/v1/admin/connections/{id}/layers")]
    [InlineData("svc_słúżba")]
    [InlineData("svc_東京_0123456789012345678901234567890123456789012345678901")]
    [InlineData("FeatureServer")]
    [InlineData("password-é")]
    public async Task PublishLayer_ServiceNameOutsideTheRule_IsRefusedNamingTheRule(string serviceName)
    {
        var refused = await PostPublishLayerAsync(new PublishLayerRequest
        {
            Schema = _schema,
            Table = _tableName,
            LayerName = $"Layer {_tableName}",
            GeometryColumn = "geom",
            PrimaryKey = "id",
            ServiceName = serviceName,
            StorageMode = "managed",
            Capabilities = ["Query"]
        });

        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"response: {refused.Payload}");
        refused.Payload.Should().Contain("This service name is not allowed: use ASCII letters, digits, '_' and '-' (at most 64)");
        (await GetPublishedLayerRowCountAsync()).Should().Be(0);
    }
}
