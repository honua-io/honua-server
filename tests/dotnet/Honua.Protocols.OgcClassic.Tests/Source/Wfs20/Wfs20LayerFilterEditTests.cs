// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Collection("Database")]
[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20LayerFilterEditTests : IAsyncLifetime
{
    private const string StoredName = "layer-filter-stored";
    private const string SiblingLayer = "sibling-layer";
    private const string Rename = "<wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>layer-filter-changed</wfs:Value></wfs:Property>";
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Community);

    public static TheoryData<string, string> Edits => new()
    {
        { "Update", Rename },
        { "Delete", string.Empty },
    };

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, StoredName);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [MemberData(nameof(Edits))]
    [Operation(Operations.Update, Operations.Delete)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Transaction_OnARowOnlyASiblingLayerHides_IsApplied(string action, string properties)
    {
        _fixture.HideRowsThroughASiblingLayer();

        var body = await TransactAsync(action, properties);

        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(0, body);
    }

    [IntegrationTheory]
    [MemberData(nameof(Edits))]
    [Operation(Operations.Update, Operations.Delete)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Transaction_OnARowTheLayerHides_ChangesNothing(string action, string properties)
    {
        _fixture.HideRowsThroughTheTestLayer();

        var body = await TransactAsync(action, properties);

        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(1, body);
    }

    [IntegrationTest]
    [Operation(Operations.Delete)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Transaction_OnTwoLayersOfOneResource_ChecksEachRowUnderItsOwnLayer()
    {
        await _fixture.UpdateV2ResourceAsync(WebAppFixture.TestLayerId, static resource => resource with
        {
            AttributeRules =
            [
                new MetadataV2AttributeRule
                {
                    Name = "allow deletes", Type = MetadataV2AttributeRuleType.Constraint, ScriptExpression = "true",
                    TriggeringEvents = ["delete"], IsEnabled = true,
                },
            ],
        });
        var (layer, sibling) = PublishASeparatelyNamedSibling();

        var body = await PostTransactionAsync(
            FirstRowAction("Delete", sibling, string.Empty) + StoredRowAction("Delete", string.Empty, layer));

        body.Should().Contain("<wfs:totalDeleted>2</wfs:totalDeleted>");
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(0, body);
    }

    [IntegrationTest]
    [Operation(Operations.Update, Operations.Delete)]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task Transaction_OnTwoLayersOfOneResource_AppliesActionsInDocumentOrder()
    {
        var (layer, sibling) = PublishASeparatelyNamedSibling();

        var body = await PostTransactionAsync(
            StoredRowAction("Update", Rename, layer) +
            FirstRowAction("Update", sibling, Rename) +
            FirstRowAction("Delete", layer, string.Empty));

        body.Should().Contain("<wfs:totalUpdated>2</wfs:totalUpdated>").And.Contain("<wfs:totalDeleted>1</wfs:totalDeleted>");
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(0, body);
    }

    // WFS names each layer of one resource after its identifier.
    private (string Layer, string Sibling) PublishASeparatelyNamedSibling()
    {
        const string siblingIdentifier = "41";
        var identifier = string.Empty;
        _fixture.HideRowsThroughASiblingLayer();
        _fixture.MutateV2Graph(graph =>
        {
            identifier = graph.Publications.First(static layer => layer.LayerIndex == WebAppFixture.TestLayerId).Identifier.Value;
            return graph with
            {
                Publications = [.. graph.Publications.Select(static layer => layer.Metadata.Id == SiblingLayer
                    ? layer with { Identifier = layer.Identifier with { Value = siblingIdentifier } }
                    : layer)],
            };
        });
        return ($"{WebAppFixture.TestOgcLayerLocalName}_{identifier}", $"{WebAppFixture.TestOgcLayerLocalName}_{siblingIdentifier}");
    }

    private Task<string> TransactAsync(string action, string properties) => PostTransactionAsync(StoredRowAction(action, properties));

    private static string FirstRowAction(string action, string typeName, string properties) => $$"""
        <wfs:{{action}} typeName="{{typeName}}">
          {{properties}}
          <fes:Filter><fes:PropertyIsEqualTo>
            <fes:ValueReference>objectid</fes:ValueReference><fes:Literal>1</fes:Literal>
          </fes:PropertyIsEqualTo></fes:Filter>
        </wfs:{{action}}>
        """;

    private static string StoredRowAction(string action, string properties, string typeName = WebAppFixture.TestOgcLayerLocalName) => $$"""
        <wfs:{{action}} typeName="{{typeName}}">
          {{properties}}
          <fes:Filter><fes:PropertyIsEqualTo>
            <fes:ValueReference>name</fes:ValueReference><fes:Literal>{{StoredName}}</fes:Literal>
          </fes:PropertyIsEqualTo></fes:Filter>
        </wfs:{{action}}>
        """;

    private async Task<string> PostTransactionAsync(string actions)
    {
        var transaction = $$"""
            <wfs:Transaction service="WFS" version="2.0.0"
                xmlns:wfs="http://www.opengis.net/wfs/2.0" xmlns:fes="http://www.opengis.net/fes/2.0">
              {{actions}}
            </wfs:Transaction>
            """;
        using var content = new StringContent(transaction, Encoding.UTF8, "application/xml");
        using var response = await _fixture.Client.PostAsync("/wfs", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }
}
