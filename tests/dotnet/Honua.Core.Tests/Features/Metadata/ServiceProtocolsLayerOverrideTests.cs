// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Tests.Features.Metadata;

[Trait("Tier", "Fast")]
public sealed class ServiceProtocolsLayerOverrideTests
{
    [Fact]
    public void IsProtocolEnabled_ServiceEnabledAndNoOverride_ReturnsTrue()
    {
        var service = Service(ServiceProtocols.Wfs20, ServiceProtocols.Wms);
        var publication = new MetadataV2Layer();

        ServiceProtocols.IsProtocolEnabled(service, publication, ServiceProtocols.Wfs20).Should().BeTrue();
        ServiceProtocols.IsProtocolEnabled(service, publication, ServiceProtocols.Wms).Should().BeTrue();
    }

    [Fact]
    public void IsProtocolEnabled_DisabledOnPublication_ReturnsFalseCaseInsensitively()
    {
        var service = Service(ServiceProtocols.Wfs20, ServiceProtocols.Wms);
        var publication = new MetadataV2Layer { DisabledProtocols = ["wfs20"] };

        ServiceProtocols.IsProtocolEnabled(service, publication, ServiceProtocols.Wfs20).Should().BeFalse();
        ServiceProtocols.IsProtocolEnabled(service, publication, ServiceProtocols.Wms).Should().BeTrue();
    }

    [Fact]
    public void IsProtocolEnabled_DisabledOnService_RemainsFalseRegardlessOfPublication()
    {
        var service = Service(ServiceProtocols.Wms);
        var publication = new MetadataV2Layer { DisabledProtocols = [] };

        ServiceProtocols.IsProtocolEnabled(service, publication, ServiceProtocols.Wfs20).Should().BeFalse();
    }

    [Fact]
    public void IsProtocolEnabled_NullPublication_FallsBackToServiceDefault()
    {
        var service = Service(ServiceProtocols.Wfs20);

        ServiceProtocols.IsProtocolEnabled(service, null, ServiceProtocols.Wfs20).Should().BeTrue();
        ServiceProtocols.IsProtocolEnabled(service, null, ServiceProtocols.Wms).Should().BeFalse();
    }

    [Fact]
    public void IsProtocolEnabled_NullService_ReturnsFalse()
    {
        var publication = new MetadataV2Layer();

        ServiceProtocols.IsProtocolEnabled(null, publication, ServiceProtocols.Wfs20).Should().BeFalse();
    }

    private static MetadataV2Service Service(params string[] protocols)
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "svc" },
            Protocols = protocols,
        };
}
