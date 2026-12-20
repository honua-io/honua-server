// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
public sealed class FeatureServerAppendUpsertTests : IAsyncLifetime
{
    private static readonly string AppendPath =
        $"/rest/services/{WebAppFixture.TestServiceId}/FeatureServer/{WebAppFixture.TestLayerId}/append";

    private readonly WebAppFixture _fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro);

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Create", "Update", "Delete"]);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertWithANewKeyTwiceInOneBatch_IsRefusedNamingTheKeyAndAddsNothing()
    {
        const string key = "upsert-repeat-new";
        var body = await PostUpsertAsync(
            WithPoint(key),
            WithPoint(key));

        using (var errorDoc = JsonDocument.Parse(body))
        {
            errorDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        }
        body.Should().Contain(key, "the refusal names the repeated key");
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, key)).Should().Be(0);

        var okBody = await PostUpsertAsync(WithPoint(key));
        using (var okDoc = JsonDocument.Parse(okBody))
        {
            okDoc.RootElement.TryGetProperty("error", out _).Should().BeFalse(okBody);
        }
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, key))
            .Should().Be(1, "a later upsert of the key adds exactly one feature");
    }

    [IntegrationTest]
    [Operation(Operations.Append)]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/append")]
    public async Task Append_UpsertAgainstALayerHoldingTheKeyTwice_IsRefusedNamingTheKey()
    {
        const string key = "upsert-stored-duplicate";
        await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, key);
        await _fixture.InsertFeatureAsync(WebAppFixture.TestLayerId, key);

        var body = await PostUpsertAsync(WithPoint(key));

        using (var errorDoc = JsonDocument.Parse(body))
        {
            errorDoc.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(400);
        }
        body.Should().Contain("more than one feature").And.Contain(key);
        (await _fixture.CountStoredFeaturesByNameAsync(WebAppFixture.TestLayerId, key)).Should().Be(2);
    }

    private static object WithPoint(string name)
        => new { attributes = new Dictionary<string, object?> { ["name"] = name }, geometry = new { x = -157.8, y = 21.3 } };

    private async Task<string> PostUpsertAsync(params object[] features)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["edits"] = JsonSerializer.Serialize(features),
            ["upsert"] = "true",
            ["upsertMatchingField"] = "name",
            ["rollbackOnFailure"] = "false",
            ["f"] = "json",
        });
        using var response = await _fixture.Client.PostAsync(AppendPath, form);
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return body;
    }
}
