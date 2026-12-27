// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Infrastructure.Authentication;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Collection("Database")]
[Protocol(TestProtocols.ODataV4)]
[Operation(Operations.Update)]
public sealed class ODataUpdateReadbackAuthTests : IAsyncLifetime
{
    private const int TestLayerId = 0;
    private const string SecretMarker = "read-protected-marker";

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Enterprise)
        .ConfigureWebHost(builder =>
        {
            builder.UseEnvironment("Test");
            builder.UseSetting("HONUA_DEV_AUTH", "false");
            builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
        });

    private HttpClient _writeOnly = null!;
    private HttpClient _readWrite = null!;

    public async Task InitializeAsync()
    {
        _fixture.UseSeed(Path.Join("tests", "seed", "odata.yaml"));
        await _fixture.InitializeAsync();
        _writeOnly = await CreateKeyClientAsync("odata-write-only", [$"write:{WebAppFixture.TestServiceId}"]);
        _readWrite = await CreateKeyClientAsync("odata-read-write", [$"read:{WebAppFixture.TestServiceId}", $"write:{WebAppFixture.TestServiceId}"]);
    }

    public Task DisposeAsync()
    {
        _writeOnly?.Dispose();
        _readWrite?.Dispose();
        return _fixture.DisposeAsync();
    }

    [IntegrationTest]
    [Endpoint("PATCH /odata/Features({layerId},{objectId})")]
    public async Task Patch_WriteOnlyKey_ReturnsIdentityAcknowledgementOnly()
    {
        var id = await _fixture.InsertFeatureAsync(TestLayerId, SecretMarker);
        using var response = await SendAsync(_writeOnly, HttpMethod.Patch, ($"/odata/Features({TestLayerId},{id})", """{"Attributes":{"population":42}}"""));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain(SecretMarker).And.NotContain("@odata.etag");
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("ObjectId").GetInt64().Should().Be(id);
        doc.RootElement.TryGetProperty("Attributes", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("PUT /odata/Layers({layerId})/Features({objectId})")]
    public async Task Put_WriteOnlyKey_ReturnsIdentityAcknowledgementOnly()
    {
        var id = await _fixture.InsertFeatureAsync(TestLayerId, SecretMarker);
        using var response = await SendAsync(_writeOnly, HttpMethod.Put, ($"/odata/Layers({TestLayerId})/Features({id})", """{"Attributes":{"population":99}}"""));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain(SecretMarker).And.NotContain("@odata.etag");
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("ObjectId").GetInt64().Should().Be(id);
        doc.RootElement.TryGetProperty("Attributes", out _).Should().BeFalse();
    }

    [IntegrationTest]
    [Endpoint("PATCH /odata/Features({layerId},{objectId})")]
    public async Task Patch_ReadWriteKey_ReturnsUpdatedRow()
    {
        var id = await _fixture.InsertFeatureAsync(TestLayerId, SecretMarker);
        using var response = await SendAsync(_readWrite, HttpMethod.Patch, ($"/odata/Features({TestLayerId},{id})", """{"Attributes":{"population":77}}"""));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().Contain(SecretMarker);
    }

    [IntegrationTest]
    [Endpoint("POST /odata/$batch")]
    public async Task BatchAtomicUpdate_WriteOnlyKey_ReturnsNoContentWithoutRowData()
    {
        var id = await _fixture.InsertFeatureAsync(TestLayerId, SecretMarker);
        var json = $$$$"""{"requests":[{"id":"u1","atomicityGroup":"g1","method":"PATCH","url":"Features({{{{TestLayerId}}}},{{{{id}}}})","headers":{"content-type":"application/json"},"body":{"Attributes":{"population":55}}}]}""";
        using var response = await SendAsync(_writeOnly, HttpMethod.Post, ("/odata/$batch", json));

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        body.Should().NotContain(SecretMarker);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("responses")[0].GetProperty("status").GetInt32().Should().Be(StatusCodes.Status204NoContent);
    }

    private async Task<HttpClient> CreateKeyClientAsync(string name, string[] permissions)
    {
        var keys = _fixture.Services.GetRequiredService<IAdminApiKeyStore>();
        var created = await keys.CreateAsync(name, permissions, DateTimeOffset.UtcNow.AddMinutes(30), "test", CancellationToken.None);
        return _fixture.CreateClient(client => client.DefaultRequestHeaders.Add("X-API-Key", created.Key));
    }

    private static Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, (string Path, string Json) request)
        => client.SendAsync(new HttpRequestMessage(method, request.Path)
        {
            Content = new StringContent(request.Json, Encoding.UTF8, "application/json")
        });
}
