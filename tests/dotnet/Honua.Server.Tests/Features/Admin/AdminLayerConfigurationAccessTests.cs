// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class AdminLayerConfigurationAccessTests(AdminLayerConfigurationHost host)
    : IClassFixture<AdminLayerConfigurationHost>, IAsyncLifetime
{
    private readonly WebAppFixture _fixture = host.Application;

    public Task InitializeAsync() => host.RestoreSeededStateAsync();

    public Task DisposeAsync() => Task.CompletedTask;

    [IntegrationTheory]
    [InlineData("/api/v1/admin/metadata/layers/0/display", "{}")]
    [InlineData("/api/v1/admin/metadata/layers/0/spatial", "{}")]
    [InlineData("/api/v1/admin/metadata/layers/0/extrusion", """{"clearExtrusion":true}""")]
    [InlineData("/api/v1/admin/metadata/layers/0/status", """{"lifecycle":"draft"}""")]
    [InlineData("/api/v1/admin/services/test/layers/0/metadata", "{}")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/display")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/display")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/spatial")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/spatial")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    public async Task Route_AnonymousOrReader_IsRefusedWithoutMutation(string path, string validBody)
    {
        var before = _fixture.GetCurrentV2GraphSnapshot().Etag;
        using var anonymous = _fixture.CreateClient();
        using var reader = await host.CreateReaderClientAsync();

        using var anonymousRead = await anonymous.GetAsync(path);
        using var anonymousWrite = await anonymous.PutJsonAsync(path, validBody);
        using var readerRead = await reader.GetAsync(path);
        using var readerWrite = await reader.PutJsonAsync(path, validBody);

        anonymousRead.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        anonymousWrite.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        readerRead.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        readerWrite.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(before);
    }

    [IntegrationTheory]
    [InlineData("/api/v1/admin/metadata/layers/999999/display", "{}")]
    [InlineData("/api/v1/admin/metadata/layers/999999/spatial", "{}")]
    [InlineData("/api/v1/admin/metadata/layers/999999/extrusion", """{"clearExtrusion":true}""")]
    [InlineData("/api/v1/admin/metadata/layers/999999/status", """{"lifecycle":"draft"}""")]
    [InlineData("/api/v1/admin/services/test/layers/999999/metadata", "{}")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/display")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/display")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/spatial")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/spatial")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("GET /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("GET /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    [Endpoint("PUT /api/v1/admin/services/{serviceName}/layers/{serviceLayerIndex}/metadata")]
    public async Task Route_UnpublishedLayer_ReturnsNotFoundWithoutMutation(string path, string validBody)
    {
        using var client = _fixture.CreateAdminClient();
        var before = _fixture.GetCurrentV2GraphSnapshot().Etag;

        using var read = await client.GetAsync(path);
        using var write = await client.PutJsonAsync(path, validBody);

        read.StatusCode.Should().Be(HttpStatusCode.NotFound);
        write.StatusCode.Should().Be(HttpStatusCode.NotFound);
        _fixture.GetCurrentV2GraphSnapshot().Etag.Should().Be(before);
    }
}
