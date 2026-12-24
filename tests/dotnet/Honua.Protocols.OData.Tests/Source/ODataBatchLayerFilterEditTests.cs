// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
public sealed class ODataBatchLayerFilterEditTests : IAsyncLifetime
{
    private const string StoredName = "layer-filter-stored";
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
    private long _objectId;

    public static TheoryData<string, string> Edits => new()
    {
        { "PATCH", """, "atomicityGroup":"g" """ },
        { "DELETE", """, "atomicityGroup":"g" """ },
        { "PATCH", string.Empty },
        { "DELETE", string.Empty },
    };

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _objectId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, StoredName);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [MemberData(nameof(Edits))]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_EditOfARowOnlyASiblingLayerHides_IsApplied(string method, string group)
    {
        _fixture.HideRowsThroughASiblingLayer();

        var (status, body) = await SendAsync(method, group);

        status.Should().BeInRange(200, 299, body);
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(0, body);
    }

    [IntegrationTheory]
    [MemberData(nameof(Edits))]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_EditOfARowTheLayerHides_IsNotFound(string method, string group)
    {
        _fixture.HideRowsThroughTheTestLayer();

        var (status, body) = await SendAsync(method, group);

        status.Should().Be(404, body);
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(1, body);
    }

    [IntegrationTheory]
    [MemberData(nameof(Edits))]
    [Operation(Operations.ODataBatch)]
    [Endpoint("POST /odata/$batch")]
    public async Task Batch_EditByANumberThatLeadsToNoOneLayer_SaysThatTheLayerIsNotNamed(string method, string group)
    {
        _fixture.HideRowsThroughASiblingLayerWithoutAPrimary();

        var (status, body) = await SendAsync(method, group);

        status.Should().Be(400, body);
        body.Should().Contain("\"InvalidRequest\"").And.Contain("does not say which layer it is for");
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(1, body);
    }

    private async Task<(int Status, string Body)> SendAsync(string method, string group)
    {
        var edit = method == "PATCH" ? """, "body":{"name":"layer-filter-changed"} """ : string.Empty;
        var payload = $$"""
            {"requests":[{"id":"1","method":"{{method}}","url":"Features(LayerId=0,ObjectId={{_objectId}})","headers":{"Content-Type":"application/json"}{{group}}{{edit}}}]}
            """;
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.PostAsync("/odata/$batch", content);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        using var document = JsonDocument.Parse(body);
        return (document.RootElement.GetProperty("responses")[0].GetProperty("status").GetInt32(), body);
    }
}
