// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Admin;

[Collection("Database")]
[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class AdminLayerConfigurationConcurrencyTests : IAsyncLifetime
{
    private readonly WebAppFixture _fixture = new WebAppFixture().UseSeed("tests/seed/server.yaml")
        .ConfigureServices(services => services.AddSingleton<IMetadataV2GraphStore>(provider =>
            new ConflictingGraphStore(provider.GetRequiredService<TestMetadataV2GraphProvider>())));

    public Task InitializeAsync() => _fixture.InitializeAsync();

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTheory]
    [InlineData("extrusion", """{"clearExtrusion":true}""")]
    [InlineData("status", """{"lifecycle":"draft"}""")]
    [InlineData("display", """{"minScale":1000}""")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/extrusion")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/status")]
    [Endpoint("PUT /api/v1/admin/metadata/layers/{storageLayerId}/display")]
    public async Task Update_GraphKeepsChanging_ReturnsConflictAfterRetrying(string section, string body)
    {
        using var client = _fixture.CreateAdminClient();
        var before = _fixture.GetCurrentV2GraphSnapshot();
        using var content = new StringContent(body, Encoding.UTF8, "application/json");

        using var response = await client.PutAsync($"/api/v1/admin/metadata/layers/0/{section}", content);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        _fixture.GetCurrentV2GraphSnapshot().Graph.Should().BeSameAs(before.Graph);
        ((ConflictingGraphStore)_fixture.GetService<IMetadataV2GraphStore>()).Saves.Should().BeGreaterThan(1);
    }

    private sealed class ConflictingGraphStore(TestMetadataV2GraphProvider provider) : IMetadataV2GraphStore
    {
        private int _saves;

        public int Saves => _saves;

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default) =>
            provider.GetCurrentAsync(cancellationToken);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default) =>
            provider.GetByRevisionAsync(revision, cancellationToken);

        public Task<MetadataV2GraphSnapshot> SaveAsync(
            MetadataV2Graph graph, string? expectedEtag, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _saves);
            throw new MetadataV2GraphConcurrencyException("Concurrent graph commit.", expectedEtag, "concurrent-etag");
        }

        public Task<MetadataV2GraphSnapshot> ActivateRevisionAsync(
            long revision, string? expectedCurrentEtag, CancellationToken cancellationToken = default) =>
            provider.ActivateRevisionAsync(revision, expectedCurrentEtag, cancellationToken);
    }
}
