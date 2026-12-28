// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.VersionManagementServer;

[Collection("Database")]
[Protocol(TestProtocols.VersionManagementServer)]
[Operation(Operations.VersionManagement)]
public sealed class VersionManagementPostJobCallerTests : IAsyncLifetime
{
    private const string VersionBase = "/rest/services/" + BranchVersioningPublicationFixture.ServiceName + "/VersionManagementServer";

    private readonly IVersionJobRunner _runner = Substitute.For<IVersionJobRunner>();
    private readonly IEditedLayerCacheInvalidator _editedCacheInvalidator = Substitute.For<IEditedLayerCacheInvalidator>();
    private readonly WebAppFixture _fixture;

    public VersionManagementPostJobCallerTests()
        => _fixture = new WebAppFixture().ConfigureServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton(_runner));
            services.Replace(ServiceDescriptor.Singleton(_editedCacheInvalidator));
        });

    public async Task InitializeAsync()
    {
        _fixture.WithTestLicense(HonuaEdition.Enterprise);
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(WebAppFixture.TestServiceId, ["Create", "Update", "Delete"]);
        BranchVersioningPublicationFixture.ConfigureManagedPublications(_fixture);
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    public async Task PostRowsJob_Started_RunsAsTheCallerThroughTheNamedLayer()
    {
        var seen = default((JobSecurityScopeState? Caller, int? LayerIndex));
        _runner.StartPostRowsAsync(Arg.Any<string>(), Arg.Any<VersionPostRowsRequest>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                seen = await Task.Run(() => (JobSecurityScope.Current, LayerDefinitionFilterScope.Current?.LayerIndex));
                return new VersionJob(
                    Guid.NewGuid(), call.ArgAt<string>(0), call.ArgAt<VersionPostRowsRequest>(1).VersionId,
                    VersionJobKind.Post, VersionJobStatus.Pending, VersionReconcilePolicy.None, DateTimeOffset.UtcNow);
            });
        using var created = JsonDocument.Parse(await PostAsync(
            "create", ("versionName", $"admin.job-caller-{Guid.NewGuid():N}"), ("accessPermission", "private")));
        var version = created.RootElement.GetProperty("versionInfo").GetProperty("versionGuid").GetString();

        var accepted = await PostAsync(
            $"versions/{version}/post", ("rows", "[{\"layerId\":0,\"objectIds\":[1]}]"), ("async", "true"));

        accepted.Should().Contain("pending");
        (seen.Caller?.Submitter).Should().NotBeNull("the job applies the caller's row policies after the request has ended");
        seen.LayerIndex.Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    public async Task FullPostJob_Started_RunsAsTheCallerThroughTheServiceLayers()
    {
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var service = snapshot.Index.ServicesByName[BranchVersioningPublicationFixture.ServiceName];
        var layer0 = snapshot.Graph.Publications.Single(layer => layer.ServiceId == service.Metadata.Id && layer.LayerIndex == 0);
        var layer0Resource = snapshot.Index.ResourcesById[layer0.ResourceId];
        var seen = default((JobSecurityScopeState? Caller, int? LayerIndex));
        _runner.StartPostAsync(Arg.Any<string>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                seen = await Task.Run(() => (JobSecurityScope.Current, LayerDefinitionFilterScope.CurrentFor(layer0Resource)?.LayerIndex));
                return new VersionJob(
                    Guid.NewGuid(), call.ArgAt<string>(0), call.ArgAt<Guid>(1),
                    VersionJobKind.Post, VersionJobStatus.Pending, VersionReconcilePolicy.None, DateTimeOffset.UtcNow);
            });
        using var created = JsonDocument.Parse(await PostAsync(
            "create", ("versionName", $"admin.full-job-caller-{Guid.NewGuid():N}"), ("accessPermission", "private")));
        var version = created.RootElement.GetProperty("versionInfo").GetProperty("versionGuid").GetString();

        var accepted = await PostAsync($"versions/{version}/post", ("async", "true"));

        accepted.Should().Contain("pending");
        (seen.Caller?.Submitter).Should().NotBeNull("full post jobs apply the caller's row policies after the request has ended");
        seen.LayerIndex.Should().Be(0);
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/VersionManagementServer/versions/{versionGuid}/post")]
    public async Task SyncPost_EditedVersion_InvalidatesPostedStorageLayerCaches()
    {
        var versionName = $"admin.sync-post-cache-{Guid.NewGuid():N}";
        using var created = JsonDocument.Parse(await PostAsync(
            "create", ("versionName", versionName), ("accessPermission", "private")));
        var version = created.RootElement.GetProperty("versionInfo").GetProperty("versionGuid").GetString();
        var snapshot = _fixture.GetCurrentV2GraphSnapshot();
        var service = snapshot.Index.ServicesByName[BranchVersioningPublicationFixture.ServiceName];
        var layer0 = snapshot.Graph.Publications.Single(layer => layer.ServiceId == service.Metadata.Id && layer.LayerIndex == 0);
        var expectedStorageLayerId = snapshot.ResolveStorageBinding(layer0)!.StorageLayerId!.Value;

        using var editContent = new FormUrlEncodedContent(
        [
            new KeyValuePair<string, string>("f", "json"),
            new KeyValuePair<string, string>("gdbVersion", versionName),
            new KeyValuePair<string, string>("adds", """[{"geometry":{"x":1,"y":2},"attributes":{"name":"PostedTileFeature"}}]"""),
        ]);
        using var editResponse = await _fixture.Client.PostAsync(
            $"/rest/services/{BranchVersioningPublicationFixture.ServiceName}/FeatureServer/0/applyEdits",
            editContent);
        editResponse.EnsureSuccessStatusCode();

        _editedCacheInvalidator.ClearReceivedCalls();

        using var posted = JsonDocument.Parse(await PostAsync($"versions/{version}/post"));
        posted.RootElement.GetProperty("success").GetBoolean().Should().BeTrue();
        await _editedCacheInvalidator.Received(1)
            .InvalidateEditedStorageLayerAsync(expectedStorageLayerId, Arg.Any<CancellationToken>());
    }

    private async Task<string> PostAsync(string operation, params (string Key, string Value)[] fields)
    {
        using var content = new FormUrlEncodedContent(
            fields.Append(("f", "json")).Select(static field => new KeyValuePair<string, string>(field.Item1, field.Item2)));
        using var response = await _fixture.Client.PostAsync($"{VersionBase}/{operation}", content);
        return await response.Content.ReadAsStringAsync();
    }
}
