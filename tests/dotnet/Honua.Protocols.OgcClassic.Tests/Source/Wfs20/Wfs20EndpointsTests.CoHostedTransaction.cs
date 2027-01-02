// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20EndpointsTests
{
    [IntegrationTheory]
    [InlineData("true")]
    [InlineData("false")]
    [Operation(Operations.Update)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Wfs_Transaction_SameRowThroughCoHostedPublications_KeepsBothUpdates(string rollbackOnFailure)
    {
        await using var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IMetadataV2GraphProvider>(BuildCoHostedMetadataProvider())
            .ShareSchemaWith(_fixture);
        await fixture.InitializeAsync();
        var featureId = await fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, "Co-hosted original");
        var requestBody = $"""
            <wfs:Transaction service="WFS" version="2.0.0" rollbackOnFailure="{rollbackOnFailure}"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0">
              {CoHostedUpdate("cohosta", featureId, ("name", "Set through A"))}
              {CoHostedUpdate("cohostb", featureId, ("description", "Set through B"))}
            </wfs:Transaction>
            """;

        using var requestContent = new StringContent(requestBody, Encoding.UTF8, "application/xml");
        var response = await fixture.Client.PostAsync("/wfs", requestContent);

        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        content.Should().Contain("<wfs:totalUpdated>2</wfs:totalUpdated>");
        var stored = await fixture.GetService<IFeatureReader>().GetAsync(WebAppFixture.TestLayerId, featureId);
        stored!.Value.Attributes["name"].Should().Be("Set through A");
        stored.Value.Attributes["description"].Should().Be("Set through B");
    }

    private static string CoHostedUpdate(string service, long featureId, (string Name, string Value) property) => $"""
        <wfs:Update typeName="{service}:shared">
          <wfs:Property><wfs:ValueReference>{property.Name}</wfs:ValueReference><wfs:Value>{property.Value}</wfs:Value></wfs:Property>
          <fes:Filter><fes:ResourceId rid="{service}.shared.{featureId}" /></fes:Filter>
        </wfs:Update>
        """;

    private static TestMetadataV2GraphProvider BuildCoHostedMetadataProvider()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-cohosted", "shared", MetadataV2ObjectType.FeatureDataset, fields:
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "description", Type = MetadataV2FieldType.String, Nullable = true }
            ])
            .AddStorageBinding("binding-cohosted", "res-cohosted", "cohosted", storageLayerId: WebAppFixture.TestLayerId)
            .AddService("svc-cohost-a", "cohosta", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddService("svc-cohost-b", "cohostb", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication("pub-cohost-a", "svc-cohost-a", "res-cohosted", layerIndex: 0,
                storageBindingId: "binding-cohosted", serviceLocalId: "shared", publicationType: MetadataV2LayerType.WfsFeatureType)
            .AddPublication("pub-cohost-b", "svc-cohost-b", "res-cohosted", layerIndex: 1,
                storageBindingId: "binding-cohosted", serviceLocalId: "shared", publicationType: MetadataV2LayerType.WfsFeatureType)
            .BuildProvider();
}
