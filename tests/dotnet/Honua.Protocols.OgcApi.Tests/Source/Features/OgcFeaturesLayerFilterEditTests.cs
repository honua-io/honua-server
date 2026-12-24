// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class OgcFeaturesLayerFilterEditTests : IAsyncLifetime
{
    private const string StoredName = "layer-filter-stored";
    private const string Changed = """{"type":"Feature","geometry":{"type":"Point","coordinates":[-157.8,21.3]},"properties":{"name":"layer-filter-changed"}}""";
    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);
    private long _objectId;

    public static TheoryData<string, string> Edits => new()
    {
        { "PUT", "application/geo+json" },
        { "PATCH", "application/merge-patch+json" },
        { "DELETE", "application/json" },
    };

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _objectId = await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, StoredName);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [MemberData(nameof(Edits))]
    [Operation(Operations.Update, Operations.Delete)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task Edit_OfARowOnlyASiblingLayerHides_IsApplied(string method, string contentType)
    {
        _fixture.HideRowsThroughASiblingLayer();

        var status = await SendAsync(method, contentType);

        ((int)status).Should().BeInRange(200, 299);
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(0);
    }

    [IntegrationTheory]
    [MemberData(nameof(Edits))]
    [Operation(Operations.Update, Operations.Delete)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task Edit_OfARowTheLayerHides_IsNotFound(string method, string contentType)
    {
        _fixture.HideRowsThroughTheTestLayer();

        var status = await SendAsync(method, contentType);

        status.Should().Be(HttpStatusCode.NotFound);
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(1);
    }

    [IntegrationTheory]
    [MemberData(nameof(Edits))]
    [Operation(Operations.Update, Operations.Delete)]
    [Endpoint("PUT /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("PATCH /ogc/features/collections/{collectionId}/items/{featureId}")]
    [Endpoint("DELETE /ogc/features/collections/{collectionId}/items/{featureId}")]
    public async Task Edit_ByANumberThatLeadsToNoOneLayer_IsRefusedAsABadRequest(string method, string contentType)
    {
        _fixture.HideRowsThroughASiblingLayerWithoutAPrimary();

        var status = await SendAsync(method, contentType);

        status.Should().Be(HttpStatusCode.BadRequest);
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, StoredName)).Should().Be(1);
    }

    private async Task<HttpStatusCode> SendAsync(string method, string contentType)
    {
        using var request = new HttpRequestMessage(
            new HttpMethod(method), $"/ogc/features/collections/{WebAppFixture.TestLayerId}/items/{_objectId}");
        if (method != "DELETE")
        {
            request.Content = new StringContent(Changed, Encoding.UTF8, contentType);
        }

        using var response = await _fixture.Client.SendAsync(request);
        return response.StatusCode;
    }
}
