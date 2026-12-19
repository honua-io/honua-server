// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Hosting;
using NSubstitute;

namespace Honua.Server.Tests.Features.Streaming;

public sealed partial class FeatureStreamEndpointsTests
{
    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features/capabilities")]
    public async Task Capabilities_RefusedByFieldMask_OmitsRefusedLayer()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryObjectIdsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<long>.Empty);
        await using var fixture = BaselineCapabilityFixture(reader)
            .ReplaceService<IFieldMaskSource>(new ResourceRefusingFieldMaskSource("res-stream-restricted-service"));
        await fixture.InitializeAsync();

        using var response = await fixture.CreateAdminClient().GetAsync("/api/v1/streaming/features/capabilities");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var layers = document.RootElement.GetProperty("data").GetProperty("layers");
        layers.GetArrayLength().Should().Be(1);
        layers[0].GetProperty("layerId").GetInt32().Should().Be(ServiceLevelAccessStreamLayerCatalog.OpenLayerId);
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/streaming/features")]
    public async Task Sse_SnapshotPreflightRefusedByFieldMask_ReturnsForbidden()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryObjectIdsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<ImmutableArray<long>>(new ResourceAccessDeniedException()));
        await using var fixture = BaselineCapabilityFixture(reader);
        await fixture.InitializeAsync();

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/api/v1/streaming/features?layers=0&mode=snapshot");
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await fixture.CreateAdminClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [IntegrationTheory]
    [Operation(Operations.Streaming)]
    [Endpoint("GET /api/v1/streaming/features")]
    [InlineData("\"layerId\":1")]
    [InlineData("\"serviceId\":\"test\"")]
    public async Task WebSocket_SubscribeRefusedByFieldMask_ReturnsErrorAndAcceptsAllowedScope(string deniedScope)
    {
        var masks = new ResourceRefusingFieldMaskSource(string.Empty);
        await using var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IFieldMaskSource>(masks)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", WebAppFixture.SharedAdminPassword);
            });
        await fixture.InitializeAsync();
        await SetLayerOneRefusedResourceAsync(fixture, masks);
        fixture.UpdateV2ResourceMetadata(0,
            accessPolicy: new AccessPolicy { AllowAnonymous = false, AllowedRoles = [AlphaRole] });
        fixture.UpdateV2ResourceMetadata(1,
            accessPolicy: new AccessPolicy { AllowAnonymous = false, AllowedRoles = [AlphaRole] });

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = await IssueSplitTokenAsync(fixture.GetService<IPortalTokenIssuer>(),
            "mask-reader", [AlphaRole], null, timeout.Token);
        var client = fixture.CreateWebSocketClient();
        var configure = client.ConfigureRequest;
        client.ConfigureRequest = request =>
        {
            configure?.Invoke(request);
            request.Headers["X-Honua-Test-Schema"] = fixture.CurrentSchema;
            request.Headers.Referer = SplitReferer;
        };
        using var socket = await client.ConnectAsync(new Uri(
            $"ws://localhost/api/v1/streaming/features?layers=0&token={token}"), timeout.Token);
        (await ReceiveWebSocketJsonAsync(socket, timeout.Token)).GetProperty("status").GetString().Should().Be("connected");
        (await ReceiveWebSocketJsonAsync(socket, timeout.Token)).GetProperty("status").GetString().Should().Be("subscribed");

        await AssertDeniedControlThenAllowedAsync(socket, deniedScope, timeout.Token);
    }

    private static async Task SetLayerOneRefusedResourceAsync(
        WebAppFixture fixture, ResourceRefusingFieldMaskSource masks)
    {
        var provider = fixture.GetService<IMetadataV2GraphProvider>();
        var snapshot = await provider.GetCurrentAsync(CancellationToken.None);
        var layerOne = snapshot.Graph.Publications
            .First(p => snapshot.ResolveStorageLayerId(p) == 1);
        masks.TargetResourceId = layerOne.ResourceId;
    }

    private sealed class ResourceRefusingFieldMaskSource(string refusedResourceId) : IFieldMaskSource
    {
        public string TargetResourceId { get; set; } = refusedResourceId;

        public Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken = default)
            => !string.IsNullOrEmpty(TargetResourceId) && string.Equals(resource.Metadata.Id, TargetResourceId, StringComparison.Ordinal)
                ? Task.FromException<ImmutableArray<string>>(new ResourceAccessDeniedException())
                : Task.FromResult(ImmutableArray<string>.Empty);
    }
}
