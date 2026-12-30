// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Caching.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Middleware;
using Honua.Plugins.Abstractions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Extensions;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests.Features.Caching;

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.ApplyEdits)]
public sealed class FeatureServerEditCacheInvalidationTests : IAsyncLifetime
{
    private const string ServiceId = "test";
    private const int LayerId = 0;

    private const string CachedQueryKey = "query:featureserver:service:test:layer:0:query-hash";

    private readonly WebAppFixture _fixture = new WebAppFixture()
        .WithTestLicense(HonuaEdition.Pro)
        .ConfigureWebHost(builder =>
        {
            builder.UseSetting("Cache:Enabled", "true");
            builder.UseSetting("Cache:ResponseCachingEnabled", "true");
        });

    private CacheServiceResponseCache _warmReplica = null!;

    private readonly SchemaContext _schemaContext = new();

    public async Task InitializeAsync()
    {
        await _fixture.InitializeAsync();
        _fixture.EnableV2ServiceEditingCapabilities(ServiceId, ["Create", "Update", "Delete"]);
        _warmReplica = new CacheServiceResponseCache(_fixture.Services.GetRequiredService<ICacheService>());
    }

    public Task DisposeAsync() => _fixture.DisposeAsync();

    private void JoinTenantCacheScope() => _schemaContext.CurrentSchema = _fixture.CurrentSchema;

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_Add_InvalidatesTheLayersCachedQueryResponsesOnAWarmReplica()
    {
        JoinTenantCacheScope();
        await SeedWarmReplicaAsync();

        await ApplyEditsAsync(
            """{"adds":[{"attributes":{"name":"cache-add"},"geometry":{"x":-122.4194,"y":37.7749,"spatialReference":{"wkid":4326}}}]}""");

        (await _warmReplica.GetAsync<string>(CachedQueryKey)).Should().BeNull(
            "an add must invalidate the layer's cached query responses immediately — read-your-writes " +
            "cannot be deferred to the end of the 30-second namespace TTL (#4259)");
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_Update_InvalidatesTheLayersCachedQueryResponsesOnAWarmReplica()
    {
        JoinTenantCacheScope();
        var objectId = await AddFeatureAsync("cache-update-before");
        await SeedWarmReplicaAsync();

        await ApplyEditsAsync(
            """{"updates":[{"attributes":{"objectid":OBJECTID,"name":"cache-update-after"}}]}"""
                .Replace("OBJECTID", objectId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));

        (await _warmReplica.GetAsync<string>(CachedQueryKey)).Should().BeNull(
            "an update must invalidate the layer's cached query responses");
        (await _fixture.ReadStoredFeatureNameAsync(LayerId, objectId)).Should().Be(
            "cache-update-after",
            "the edit itself must have committed — an invalidation without a write proves nothing");
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_Delete_InvalidatesTheLayersCachedQueryResponsesOnAWarmReplica()
    {
        JoinTenantCacheScope();
        var objectId = await AddFeatureAsync("cache-delete");
        await SeedWarmReplicaAsync();

        await ApplyEditsAsync(
            """{"deletes":[OBJECTID]}"""
                .Replace("OBJECTID", objectId.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal));

        (await _warmReplica.GetAsync<string>(CachedQueryKey)).Should().BeNull(
            "a delete must invalidate the layer's cached query responses");
        (await _fixture.ReadStoredFeatureNameAsync(LayerId, objectId)).Should().BeNull();
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_AfterInvalidation_AReplicaCachesAndServesTheNewGeneration()
    {
        JoinTenantCacheScope();
        // The complementary half: invalidation must not poison the namespace. After the edit, the
        // replica has to be able to cache and read back a fresh response.
        await SeedWarmReplicaAsync();
        await ApplyEditsAsync(
            """{"adds":[{"attributes":{"name":"cache-regeneration"},"geometry":{"x":-122.4,"y":37.7,"spatialReference":{"wkid":4326}}}]}""");
        (await _warmReplica.GetAsync<string>(CachedQueryKey)).Should().BeNull();

        await _warmReplica.SetAsync(CachedQueryKey, "after-edit", TimeSpan.FromMinutes(5));

        (await _warmReplica.GetAsync<string>(CachedQueryKey)).Should().Be("after-edit");
        var otherReplica = new CacheServiceResponseCache(_fixture.Services.GetRequiredService<ICacheService>());
        (await otherReplica.GetAsync<string>(CachedQueryKey)).Should().Be(
            "after-edit",
            "the regenerated response must be visible to every replica, not only the one that wrote it");
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_FailedEdit_LeavesTheCacheAlone()
    {
        JoinTenantCacheScope();
        // The negative control: an edit that changed nothing must not evict, or every rejected
        // request would become a cache-stampede trigger.
        await SeedWarmReplicaAsync();

        var response = await ApplyEditsRawAsync("""{"updates":[{"attributes":{"objectid":999999,"name":"ghost"}}]}""");
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("\"success\":false", body);

        (await _warmReplica.GetAsync<string>(CachedQueryKey)).Should().Be(
            "before-edit",
            "an edit that committed no rows must not invalidate the layer's cached responses");
    }

    private async Task SeedWarmReplicaAsync()
    {
        await _warmReplica.SetAsync(CachedQueryKey, "before-edit", TimeSpan.FromMinutes(5));
        (await _warmReplica.GetAsync<string>(CachedQueryKey)).Should().Be(
            "before-edit",
            "the replica must actually be warm before the edit, or the assertion below is vacuous");
    }

    private async Task<long> AddFeatureAsync(string name)
    {
        var body = await ApplyEditsAsync(
            """{"adds":[{"attributes":{"name":"NAME"},"geometry":{"x":-122.4194,"y":37.7749,"spatialReference":{"wkid":4326}}}]}"""
                .Replace("NAME", name, StringComparison.Ordinal));
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("addResults")[0].GetProperty("objectId").GetInt64();
    }

    private async Task<string> ApplyEditsAsync(string json)
    {
        var response = await ApplyEditsRawAsync(json);
        var body = await response.Content.ReadAsStringAsync();
        response.Be200Ok();
        body.Should().Contain("\"success\":true", body);
        return body;
    }

    private async Task<HttpResponseMessage> ApplyEditsRawAsync(string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        return await _fixture.Client.PostAsync(
            $"/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits", content);
    }
}

[Collection("Database")]
[Protocol(TestProtocols.FeatureServer)]
[Operation(Operations.ApplyEdits)]
public sealed class FeatureServerEditResilienceTests
{
    private const string ServiceId = "test";
    private const int LayerId = 0;
    private const string CachedQueryKey = "query:featureserver:service:test:layer:0:resilience-query";
    private const string SingleAddPayload =
        """{"adds":[{"attributes":{"name":"resilience-add"},"geometry":{"x":-122.4194,"y":37.7749,"spatialReference":{"wkid":4326}}}]}""";

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_WhenCommitOutcomeIsUnknown_InvalidatesLayerCache()
    {
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(
            FeatureEditResult.FailureWithUnknownCommitOutcome(
                createResults: [EditOperationResult.FailureWithUnknownCommitOutcome("commit ack lost")]));

        await RunWithFixtureAsync(CreateCachedFixture().ReplaceService<IFeatureWriter>(writer), async fixture =>
        {
            _ = new SchemaContext { CurrentSchema = fixture.CurrentSchema };
            var replica = await SeedWarmReplicaAsync(fixture);
            using var content = new StringContent(SingleAddPayload, Encoding.UTF8, "application/json");
            var response = await fixture.Client.PostAsync($"/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits", content);
            response.Be200Ok();

            (await replica.GetAsync<string>(CachedQueryKey)).Should().BeNull();
        });
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/applyEdits")]
    public async Task ServiceApplyEdits_WhenSharedTransactionCommitOutcomeIsUnknown_InvalidatesLayerCache()
    {
        var transaction = Substitute.For<IFeatureWriterTransaction>();
        transaction.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(
            FeatureEditResult.Success(1, 0, 0, createdIds: [1], createResults: [EditOperationResult.Success(1)]));
        transaction.CommitAsync(default).ReturnsForAnyArgs(FeatureWriterTransactionCommitOutcome.Unknown);

        var writer = Substitute.For<IFeatureWriter>();
        writer.BeginTransactionAsync(default, default).ReturnsForAnyArgs(transaction);

        await RunWithFixtureAsync(CreateCachedFixture().ReplaceService<IFeatureWriter>(writer), async fixture =>
        {
            AddSecondEditableLayer(fixture);
            _ = new SchemaContext { CurrentSchema = fixture.CurrentSchema };
            var replica = await SeedWarmReplicaAsync(fixture);
            const string servicePayload =
                """[{"id":0,"adds":[{"attributes":{"name":"svc-unknown-0"},"geometry":{"x":-122.4194,"y":37.7749,"spatialReference":{"wkid":4326}}}]},{"id":1,"adds":[{"attributes":{"name":"svc-unknown-1"},"geometry":{"x":-122.4194,"y":37.7749,"spatialReference":{"wkid":4326}}}]}]""";
            using var content = new StringContent(servicePayload, Encoding.UTF8, "application/json");
            var response = await fixture.Client.PostAsync($"/rest/services/{ServiceId}/FeatureServer/applyEdits?rollbackOnFailure=true", content);
            response.Be200Ok();

            (await replica.GetAsync<string>(CachedQueryKey)).Should().BeNull();
        });
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_WhenWriterThrowsTransientDatabaseException_Returns503WithRetryAfter()
    {
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(
            Task.FromException<FeatureEditResult>(new PostgresException("connection failure", "FATAL", "FATAL", "08006")));

        var fixture = new WebAppFixture().WithTestLicense(HonuaEdition.Pro).ReplaceService<IFeatureWriter>(writer);
        await RunWithFixtureAsync(fixture, async app =>
        {
            using var content = new StringContent(SingleAddPayload, Encoding.UTF8, "application/json");
            var response = await app.Client.PostAsync($"/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits", content);
            var body = await response.Content.ReadAsStringAsync();

            response.Headers.RetryAfter.Should().NotBeNull(body);
            using var document = JsonDocument.Parse(body);
            document.RootElement.GetProperty("error").GetProperty("code").GetInt32().Should().Be(503, body);
            document.RootElement.GetProperty("error").GetProperty("retryable").GetBoolean().Should().BeTrue(body);
        });
    }

    [IntegrationTest]
    [Endpoint("POST /rest/services/{serviceId}/FeatureServer/{layerId}/applyEdits")]
    public async Task ApplyEdits_WhenRequestCancelsDuringPostCommitInvalidation_StillPublishesEventsAndRunsAfterHooks()
    {
        using var requestAbortedCts = new CancellationTokenSource();
        var featureStore = new TestFeatureStore();
        var events = new List<FeatureChangeEventRequest>();
        var afterHooksCalled = 0;

        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        publisher.PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => { events.Add(call.Arg<FeatureChangeEventRequest>()); return Task.CompletedTask; });

        var fixture = CreateCachedFixture()
            .ConfigureWebHost(builder => builder.ConfigureServices(services =>
                services.AddSingleton<IStartupFilter>(new RequestAbortedOverrideFilter(requestAbortedCts.Token))))
            .ReplaceService<IFeatureReader>(featureStore)
            .ReplaceService<IFeatureWriter>(featureStore)
            .ReplaceService<IOutputCacheStore>(new CancellingOutputCacheStore(requestAbortedCts))
            .ReplaceService<IOutboxCapabilityProvider>(Substitute.For<IOutboxCapabilityProvider>())
            .ReplaceService<IFeatureChangeEventPublisher>(publisher)
            .ReplaceService<IPluginEditPipeline>(new RecordingPluginEditPipeline(() => afterHooksCalled++));
        fixture.UseInMemoryFeatureProvider(featureStore);

        await RunWithFixtureAsync(fixture, async app =>
        {
            using var content = new StringContent(SingleAddPayload, Encoding.UTF8, "application/json");
            var response = await app.Client.PostAsync($"/rest/services/{ServiceId}/FeatureServer/{LayerId}/applyEdits", content);
            response.Be200Ok();

            requestAbortedCts.IsCancellationRequested.Should().BeTrue("invalidation must have triggered client disconnect");
            events.Should().ContainSingle(e => e.Operation == "create");
            afterHooksCalled.Should().Be(1);
        });
    }

    private sealed class CancellingOutputCacheStore(CancellationTokenSource requestAbortedCts) : IOutputCacheStore
    {
        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
        {
            requestAbortedCts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.CompletedTask;
        }

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
            => ValueTask.FromResult<byte[]?>(null);

        ValueTask IOutputCacheStore.SetAsync(string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }

    private sealed class RecordingPluginEditPipeline(Action onAfterHook) : IPluginEditPipeline
    {
        public bool HasPlugins => true;

        public ValueTask<PluginEditOutcome> ValidateAndRunBeforeHooksAsync(
            EditHookContext context,
            CancellationToken cancellationToken)
            => ValueTask.FromResult(PluginEditOutcome.Allowed);

        public ValueTask RunAfterHooksAsync(EditHookContext context, CancellationToken cancellationToken)
        {
            onAfterHook();
            return ValueTask.CompletedTask;
        }
    }

    private static void AddSecondEditableLayer(WebAppFixture fixture)
    {
        fixture.MutateV2Graph(graph =>
        {
            var layer0 = graph.Publications.First(static p => p.LayerIndex == LayerId);
            var layer1 = layer0 with
            {
                Metadata = layer0.Metadata with { Id = $"{layer0.Metadata.Id}-second" },
                LayerIndex = 1,
                ServiceLocalId = "1",
                IsPrimary = false
            };
            return graph with { Publications = [.. graph.Publications, layer1] };
        });
    }

    private static async Task RunWithFixtureAsync(WebAppFixture fixture, Func<WebAppFixture, Task> test)
    {
        await fixture.InitializeAsync();
        try
        {
            fixture.EnableV2ServiceEditingCapabilities(ServiceId, ["Create", "Update", "Delete"]);
            await test(fixture);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }

    private static WebAppFixture CreateCachedFixture()
        => new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ConfigureWebHost(builder =>
            {
                builder.UseSetting("Cache:Enabled", "true");
                builder.UseSetting("Cache:ResponseCachingEnabled", "true");
            });

    private static async Task<CacheServiceResponseCache> SeedWarmReplicaAsync(WebAppFixture fixture)
    {
        var replica = new CacheServiceResponseCache(fixture.Services.GetRequiredService<ICacheService>());
        await replica.SetAsync(CachedQueryKey, "before-edit", TimeSpan.FromMinutes(5));
        (await replica.GetAsync<string>(CachedQueryKey)).Should().Be("before-edit");
        return replica;
    }

    private sealed class RequestAbortedOverrideFilter(CancellationToken token) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, pipeline) =>
            {
                context.RequestAborted = token;
                return pipeline();
            });
            next(app);
        };
    }
}
