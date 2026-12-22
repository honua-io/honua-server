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
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Community);

    public static TheoryData<string, string> Edits => new()
    {
        { "Update", "<wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>layer-filter-changed</wfs:Value></wfs:Property>" },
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
        _fixture.HideRowsThroughASiblingLayer();
        const string siblingDelete = """
            <wfs:Delete typeName="sibling-layer"><fes:Filter><fes:PropertyIsEqualTo>
              <fes:ValueReference>objectid</fes:ValueReference><fes:Literal>1</fes:Literal>
            </fes:PropertyIsEqualTo></fes:Filter></wfs:Delete>
            """;

        var body = await PostTransactionAsync(siblingDelete + StoredRowAction("Delete", string.Empty));

        body.Should().Contain("<wfs:totalDeleted>2</wfs:totalDeleted>");
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(0, body);
    }

    private Task<string> TransactAsync(string action, string properties) => PostTransactionAsync(StoredRowAction(action, properties));

    private static string StoredRowAction(string action, string properties) => $$"""
        <wfs:{{action}} typeName="{{WebAppFixture.TestOgcLayerLocalName}}">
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
