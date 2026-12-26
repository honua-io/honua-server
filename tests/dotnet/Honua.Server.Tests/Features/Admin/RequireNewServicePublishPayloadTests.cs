// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Admin.Models;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed class RequireNewServicePublishPayloadTests
{
    [UnitTest]
    public void DurablePublishPayload_RequireNewService_RoundTripsThroughDomainAndHttp()
    {
        var payload = CreatePayload(new PublishLayerRequest
        {
            Schema = "public",
            Table = "parcels",
            LayerName = "Parcels",
            RequireNewService = true
        });

        var parameters = new Dictionary<string, string> { [LayerPublishJobPayload.ParameterName] = payload.ToJson() };
        LayerPublishJobPayload.TryParse(parameters, out var restored, out _).Should().BeTrue();
        restored!.Request.RequireNewService.Should().BeTrue();

        var domain = LayerPublishRequestMapper.CreateDomain(restored.Request, payload.ConnectionId, null);
        domain.RequireNewService.Should().BeTrue();
        LayerPublishRequestMapper.ToHttp(domain).RequireNewService.Should().BeTrue();
    }

    [UnitTest]
    public void DurablePublishPayload_OmittedRequireNewService_StaysOff()
    {
        var payload = CreatePayload(new PublishLayerRequest
        {
            Schema = "public",
            Table = "parcels",
            LayerName = "Parcels"
        });

        var parameters = new Dictionary<string, string> { [LayerPublishJobPayload.ParameterName] = payload.ToJson() };
        LayerPublishJobPayload.TryParse(parameters, out var restored, out _).Should().BeTrue();

        var domain = LayerPublishRequestMapper.CreateDomain(restored!.Request, payload.ConnectionId, null);
        domain.RequireNewService.Should().BeFalse();
        LayerPublishRequestMapper.ToHttp(domain).RequireNewService.Should().BeFalse();
    }

    private static LayerPublishJobPayload CreatePayload(PublishLayerRequest request)
        => new()
        {
            ConnectionId = Guid.NewGuid(),
            ConnectionKey = "test",
            RowCount = 1,
            Request = request
        };
}
