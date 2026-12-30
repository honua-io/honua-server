// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.Protocols.Ogc.Common;
using Honua.ServiceDefaults;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

[Protocol(TestProtocols.Wfs20)]
[global::Xunit.Trait("Tier", "Fast")]
public sealed class Wfs20TransactionReceiptTests
{
    [Fact]
    public void GetReceiptCommitState_PreservesEveryCanonicalOutcome()
    {
        Wfs20Handler.GetReceiptCommitState(EditOperationResult.Success(42)).Should().Be("true");
        Wfs20Handler.GetReceiptCommitState(EditOperationResult.Failure("rejected")).Should().Be("false");
        Wfs20Handler.GetReceiptCommitState(
                EditOperationResult.FailureWithUnknownCommitOutcome("commit acknowledgement was lost"))
            .Should().Be("unknown");
    }

    [UnitTest]
    public async Task HandleTransactionAsync_UnknownCommitOutcome_InvalidatesStorageLayerAndRecordsErrorTelemetry()
    {
        var unknownResult = FeatureEditResult.FailureWithUnknownCommitOutcome(
            createResults: [EditOperationResult.FailureWithUnknownCommitOutcome("commit outcome unknown")]);
        var harness = CreateHarness(unknownResult);
        var (status, activity, logs) = await RunInsertTransactionAsync(harness, "false");

        status.Should().Be(StatusCodes.Status200OK);
        await harness.CacheStore.Received().EvictByTagAsync("layer:1", Arg.Any<CancellationToken>());
        activity.Should().NotBeNull();
        activity!.Status.Should().Be(ActivityStatusCode.Error);
        logs.Should().Contain(entry =>
            entry.Level >= LogLevel.Warning &&
            entry.Message.Contains("unknown", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public async Task HandleTransactionAsync_ClientDisconnectAfterCommit_StillInvalidatesStorageLayer()
    {
        using var requestCts = new CancellationTokenSource();
        var writer = new StubTransactionWriter((_, _, _) =>
        {
            requestCts.Cancel();
            return FeatureEditResult.Success(1, 0, 0, [101L], [EditOperationResult.Success(101)]);
        });

        var harness = CreateHarness(customWriter: writer);
        var (status, _, _) = await RunInsertTransactionAsync(harness, "true", requestCts.Token);

        status.Should().Be(StatusCodes.Status200OK);
        await harness.CacheStore.Received().EvictByTagAsync("layer:1", Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task HandleTransactionAsync_PartialFailureWithoutRollback_LogsWarningAndMarksActivityError()
    {
        var partialResult = FeatureEditResult.Success(
            createdCount: 0,
            updatedCount: 0,
            deletedCount: 0,
            createResults: [EditOperationResult.Failure("constraint violation")]);
        var harness = CreateHarness(partialResult);
        var (status, activity, logs) = await RunInsertTransactionAsync(harness, "false");

        status.Should().Be(StatusCodes.Status200OK);
        activity.Should().NotBeNull();
        activity!.Status.Should().Be(ActivityStatusCode.Error);
        logs.Should().Contain(entry => entry.Level == LogLevel.Warning);
    }

    private sealed record TransactionHarness
    {
        public required Wfs20Handler Handler { get; init; }
        public required IMetadataV2GraphProvider Provider { get; init; }
        public required IOutputCacheStore CacheStore { get; init; }
        public required RecordingLogger<Wfs20Handler> Logger { get; init; }
    }

    private static TransactionHarness CreateHarness(
        FeatureEditResult? fixedResult = null,
        IFeatureWriter? customWriter = null)
    {
        var provider = CreateSingleLayerProvider();
        var writer = customWriter ?? new StubTransactionWriter((_, _, _) =>
            fixedResult ?? FeatureEditResult.Success(0, 0, 0));

        var (cacheStore, invalidation) = CreateInvalidationService();
        var logger = new RecordingLogger<Wfs20Handler>();
        var coordinateTransform = Substitute.For<ICoordinateTransformService>();
        var queryServices = new Wfs20QueryServices(
            Substitute.For<IFeatureReader>(), provider, Substitute.For<IFilterExpressionService>(),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            Substitute.For<IQueryProcessor>(), Options.Create(new Wfs20Options()), Substitute.For<IConfiguration>());
        var editServices = new Wfs20EditServices(
            writer, new Wfs20EditParameterAdapter(NullLogger<Wfs20EditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>(), invalidation),
            Options.Create(new LimitsOptions()));
        var spatialServices = new Wfs20SpatialServices(
            new OgcFeaturesGeometryServices(Substitute.For<IGeometryService>(), coordinateTransform, Options.Create(new LimitsOptions())),
            coordinateTransform, Substitute.For<ICrsRegistry>());

        return new TransactionHarness
        {
            Handler = new Wfs20Handler(logger, queryServices, new Lazy<Wfs20EditServices>(editServices), spatialServices),
            Provider = provider,
            CacheStore = cacheStore,
            Logger = logger
        };
    }

    private static (IOutputCacheStore CacheStore, OutputCacheInvalidationService Invalidation) CreateInvalidationService()
    {
        var cacheStore = Substitute.For<IOutputCacheStore>();
        var scopeFactory = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
        var invalidation = new OutputCacheInvalidationService(
            cacheStore, responseCache: null, metadataCache: null, scopeFactory,
            refreshCoordinator: null, NullLogger<OutputCacheInvalidationService>.Instance);
        return (cacheStore, invalidation);
    }

    private static async Task<(int Status, Activity? Activity, IReadOnlyList<RecordedLogEntry> Logs)>
        RunInsertTransactionAsync(
            TransactionHarness harness,
            string rollbackOnFailure,
            CancellationToken cancellationToken = default)
    {
        Activity? capturedActivity = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == HonuaTelemetry.ActivitySource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.DisplayName == "wfs20.transaction")
                {
                    capturedActivity = activity;
                }
            }
        };
        ActivitySource.AddActivityListener(listener);

        using var sp = BuildRequestServices(harness.Provider);
        var context = CreateInsertContext(sp, rollbackOnFailure);
        var result = await harness.Handler.HandleTransactionAsync(context, cancellationToken);
        await result.ExecuteAsync(context);
        return (context.Response.StatusCode, capturedActivity, harness.Logger.Entries);
    }

    private static ServiceProvider BuildRequestServices(IMetadataV2GraphProvider provider)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }));
        services.AddSingleton(provider);
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateInsertContext(IServiceProvider services, string rollbackOnFailure)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "editor")], "Test"))
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/wfs";
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes($"""
            <wfs:Transaction service="WFS" version="2.0.0" rollbackOnFailure="{rollbackOnFailure}"
                xmlns:wfs="http://www.opengis.net/wfs/2.0"
                xmlns:cities="http://honua.io/wfs/cities">
              <wfs:Insert>
                <cities:cities><cities:name>alpha</cities:name></cities:cities>
              </wfs:Insert>
            </wfs:Transaction>
            """));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static TestMetadataV2GraphProvider CreateSingleLayerProvider()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-cities", "cities", MetadataV2ObjectType.FeatureDataset, fields:
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
            ])
            .AddStorageBinding("bind-cities", "res-cities", "test.layers.1", storageLayerId: 1)
            .AddService("svc-cities", "cities", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication("pub-cities", "svc-cities", "res-cities", layerIndex: 0, storageBindingId: "bind-cities",
                publicationType: MetadataV2LayerType.OgcCollection)
            .BuildProvider();

    private sealed class StubTransactionWriter(
        Func<int, FeatureEditBatch, CancellationToken, FeatureEditResult> onApply) : IFeatureWriter
    {
        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(int layerId, long objectId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<FeatureEditResult> ApplyEditsAsync(
            int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
            => Task.FromResult(onApply(layerId, editBatch, cancellationToken));
    }
}
