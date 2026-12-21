// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Monitoring;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Services;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcFeatureServiceTests
{
    private readonly IOutputCacheStore _outputCache = Substitute.For<IOutputCacheStore>();

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_CommittedRow_EvictsCachedResponsesOfTheLayer()
    {
        using var receipts = new GrpcApplyEditsReceipts();
        using var context = CreateCallContext(CreateAuthenticatedUser("admin"));
        _featureWriter.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(OneCreatedRow());

        await CreateCachingSut(receipts).ApplyEdits(CreateApplyEditsRequest(editKinds: 1), context);

        await AssertEvictedAsync("roads", 21);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyEdits_NoCommittedRow_KeepsCachedResponses()
    {
        using var receipts = new GrpcApplyEditsReceipts();
        using var context = CreateCallContext(CreateAuthenticatedUser("admin"));
        _featureWriter.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(
            FeatureEditResult.Rollback(createResults: [EditOperationResult.Failure("refused")]));

        await CreateCachingSut(receipts).ApplyEdits(CreateApplyEditsRequest(editKinds: 1), context);

        await _outputCache.DidNotReceiveWithAnyArgs().EvictByTagAsync(default!, default);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/ApplyServiceEdits")]
    [Operation(Operations.ApplyEdits)]
    public async Task ApplyServiceEdits_CommittedLayers_EvictsCachedResponsesOfEveryLayer()
    {
        using var receipts = new GrpcApplyEditsReceipts();
        using var serviceReceipts = new GrpcServiceEditsReceipts();
        using var context = CreateCallContext(
            CreateAuthenticatedUser("admin"), tenantId: null, resolverGrants: null,
            services => services.AddSingleton(serviceReceipts));
        var transaction = Substitute.For<IFeatureWriterTransaction>();
        transaction.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(OneCreatedRow());
        transaction.CommitAsync(Arg.Any<CancellationToken>()).Returns(FeatureWriterTransactionCommitOutcome.Committed);
        _featureWriter.BeginTransactionAsync(Arg.Any<IsolationLevel>(), Arg.Any<CancellationToken>()).Returns(transaction);
        var request = new Proto.ApplyServiceEditsRequest { ServiceId = "test" };
        request.Edits.Add(new Proto.ServiceLayerEdits { LayerId = 0, Adds = { new Proto.Feature() } });
        request.Edits.Add(new Proto.ServiceLayerEdits { LayerId = 1, Adds = { new Proto.Feature() } });

        await CreateCachingSut(receipts).ApplyServiceEdits(request, context);

        await AssertEvictedAsync("roads", 21);
        await AssertEvictedAsync("parcels", 22);
    }

    private static FeatureEditResult OneCreatedRow()
        => FeatureEditResult.Success(1, 0, 0, createResults: [EditOperationResult.Success(7)]);

    private async Task AssertEvictedAsync(string publicationId, int storageLayerId)
    {
        await _outputCache.Received().EvictByTagAsync($"layer:{storageLayerId}", Arg.Any<CancellationToken>());
        await _outputCache.Received().EvictByTagAsync($"collection:{publicationId}", Arg.Any<CancellationToken>());
    }

    private HonuaFeatureService CreateCachingSut(GrpcApplyEditsReceipts receipts)
    {
        _graphProvider.SetGraph(new TestMetadataV2GraphBuilder()
            .AddResource("roads-data", "roads", fields: _testResource.SchemaFields)
            .AddStorageBinding("roads-storage", "roads-data", "public.roads", storageLayerId: 21)
            .AddResource("parcels-data", "parcels", fields: _testResource.SchemaFields)
            .AddStorageBinding("parcels-storage", "parcels-data", "public.parcels", storageLayerId: 22)
            .AddService("test", "test", protocols: [GrpcProtocolName])
            .AddPublication("roads", "test", "roads-data", layerIndex: 0, storageBindingId: "roads-storage", isPrimary: true)
            .AddPublication("parcels", "test", "parcels-data", layerIndex: 1, storageBindingId: "parcels-storage", isPrimary: true)
            .Build());
        var scopes = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(_graphProvider)
            .BuildServiceProvider()
            .GetRequiredService<IServiceScopeFactory>();
        return new HonuaFeatureService(
            new ResourceValidator(_graphProvider), _featureReader, _featureWriter, _streamingStore,
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            new SpatialReferenceResolver(_crsDetectionService, _crsRegistry),
            new FeatureMutationEventService(
                _featureChangeEventPublisher,
                new OutputCacheInvalidationService(
                    _outputCache, null, null, scopes, null, NullLogger<OutputCacheInvalidationService>.Instance),
                outboxCapabilityProvider: _outboxCapabilityProvider),
            Options.Create(new LimitsOptions()),
            Options.Create(new GrpcOptions()),
            NullLogger<HonuaFeatureService>.Instance,
            receipts);
    }
}
