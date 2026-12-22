// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Data;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Collaboration;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.Protocols.Ogc.Common;
using Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

public sealed class Wfs20TransactionRegressionTests
{
    [UnitTest]
    public async Task ExecutePreparedEditAsync_LockRejectedFirstOp_AlignsGeometryChangedFlagsOnRemainingOps()
    {
        var resource = CreateResource("cities", includeBoundedBy: false);
        var reader = new StubFeatureReader(
            new Dictionary<(int, long), Feature>
            {
                [(1, 1)] = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "locked")),
                [(1, 2)] = Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("name", "unlocked"))
            });

        bool? capturedGeometryChanged = null;
        var writer = new OutboxCapableRecordingWriter((_, batch) =>
        {
            var scope = FeatureMutationOutboxScope.Current;
            scope.Should().NotBeNull();
            scope!.BeginRowAttempt?.Invoke("update");
            var entry = scope.EntryFactory(2, "update", batch.Operations[0].Feature);
            entry.Should().NotBeNull();
            using var doc = JsonDocument.Parse(entry!.EventPayload);
            capturedGeometryChanged = doc.RootElement.GetProperty("GeometryChanged").GetBoolean();
            return FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(2)]);
        });

        var queryServices = new Wfs20QueryServices(
            reader,
            Substitute.For<IMetadataV2GraphProvider>(),
            Substitute.For<IFilterExpressionService>(),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            Substitute.For<IQueryProcessor>(),
            Options.Create(new Wfs20Options()),
            Substitute.For<IConfiguration>());
        var coordinateTransform = Substitute.For<ICoordinateTransformService>();
        var editServices = new Wfs20EditServices(
            writer,
            new Wfs20EditParameterAdapter(NullLogger<Wfs20EditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            new FeatureMutationEventService(
                Substitute.For<IFeatureChangeEventPublisher>(),
                outboxCapabilityProvider: writer),
            Options.Create(new LimitsOptions()));
        var spatialServices = new Wfs20SpatialServices(
            new OgcFeaturesGeometryServices(
                Substitute.For<IGeometryService>(),
                coordinateTransform,
                Options.Create(new LimitsOptions())),
            coordinateTransform,
            Substitute.For<ICrsRegistry>());
        var handler = new Wfs20Handler(
            NullLogger<Wfs20Handler>.Instance,
            queryServices,
            new Lazy<Wfs20EditServices>(editServices),
            spatialServices);

        var lockService = new InMemoryFeatureLockService();
        (await lockService.ClaimAsync(
            new FeatureRef("wfs-svc", 1, "1"),
            new LockHolder("alice", SessionId: "sess-alice"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite,
            CancellationToken.None)).IsSuccess.Should().BeTrue();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMetadataV2GraphProvider>(CreateSingleLayerProvider(includeBoundedBy: false));
        services.AddSingleton<IFeatureLockService>(lockService);
        services.AddSingleton<IFeatureEditGuard>(new FeatureEditGuard(lockService));
        services.AddSingleton(Options.Create(new RbacOptions()));
        using var sp = services.BuildServiceProvider();

        var ctx = new DefaultHttpContext
        {
            RequestServices = sp,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "bob")], "test"))
        };

        var result = await handler.ExecutePreparedEditAsync(
            ctx,
            new Wfs20Handler.WfsPreparedEditRequest
            {
                LayerId = 1,
                PublicLayerId = 1,
                ServiceName = "wfs-svc",
                Resource = resource,
                Operations =
                [
                    new Wfs20EditOperation(FeatureEditOperation.Update(Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "a")))),
                    new Wfs20EditOperation(FeatureEditOperation.Update(Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("name", "b"))))
                ],
                RequestGeometryChangedFlags = [false, true],
                RollbackOnFailure = false
            },
            CancellationToken.None);

        result.UpdatedCount.Should().Be(1);
        capturedGeometryChanged.Should().BeTrue();
    }

    [UnitTest]
    public async Task HandleTransactionAsync_MultiLayerRollback_StopsAfterFirstFailingLayerResult()
    {
        var provider = CreateMultiLayerProvider();
        var reader = new StubFeatureReader(
            new Dictionary<(int, long), Feature>
            {
                [(1, 1)] = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "old1")),
                [(2, 2)] = Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("name", "old2"))
            });
        var tx = new RecordingWriterTransaction(layerId => layerId == 1
            ? FeatureEditResult.Success(0, 0, 0, updateResults: [EditOperationResult.Failure("Layer 1 failed.")])
            : throw new InvalidOperationException("25P02 aborted"));
        var writer = new RecordingTransactionalWriter(tx);

        var handler = Wfs20WriteTestHandler.Create(provider, writer, reader);
        var body = """
            <wfs:Update typeName="cities:layer1">
              <wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>a</wfs:Value></wfs:Property>
              <fes:Filter><fes:ResourceId rid="cities.layer1.1"/></fes:Filter>
            </wfs:Update>
            <wfs:Update typeName="cities:layer2">
              <wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>b</wfs:Value></wfs:Property>
              <fes:Filter><fes:ResourceId rid="cities.layer2.2"/></fes:Filter>
            </wfs:Update>
            """;

        var (status, response) = await ExecuteAsync(body, provider, handler);

        status.Should().Be(StatusCodes.Status400BadRequest, response);
        response.Should().Contain("Layer 1 failed.");
        tx.AppliedLayers.Should().Equal(1);
        tx.RollbackCount.Should().Be(1);
    }

    [UnitTheory]
    [InlineData("""<fes:ResourceId rid="cities.cities.1"/><fes:ResourceId rid=""/>""")]
    [InlineData("""<fes:ResourceId rid="cities.cities.1"/><fes:ResourceId/>""")]
    public async Task HandleTransactionAsync_EmptyOrMissingResourceIdRid_ReturnsBadRequest(string resourceIds)
    {
        var provider = CreateSingleLayerProvider(includeBoundedBy: false);
        var reader = new StubFeatureReader(new Dictionary<(int, long), Feature>());
        var writer = new OutboxCapableRecordingWriter((_, _) => throw new InvalidOperationException("should not write"));
        var handler = Wfs20WriteTestHandler.Create(provider, writer, reader);

        var action = $"""
            <wfs:Delete typeName="cities:cities">
              <fes:Filter>{resourceIds}</fes:Filter>
            </wfs:Delete>
            """;

        var (status, response) = await ExecuteAsync(action, provider, handler);

        status.Should().Be(StatusCodes.Status400BadRequest, response);
        writer.ApplyCount.Should().Be(0);
    }

    [UnitTheory]
    [InlineData("http://www.opengis.net/gml/3.2")]
    [InlineData("http://www.opengis.net/gml")]
    public async Task HandleTransactionAsync_UpdateWithCustomGmlPrefixAndNonGmlBoundedBy_RespectsXmlNamespaces(string gmlNamespace)
    {
        var provider = CreateSingleLayerProvider(includeBoundedBy: true);
        var reader = new StubFeatureReader(
            new Dictionary<(int, long), Feature>
            {
                [(1, 1)] = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "old").Add("boundedBy", "old-bb"))
            });

        FeatureEditBatch? captured = null;
        var writer = new OutboxCapableRecordingWriter((_, batch) =>
        {
            captured = batch;
            return FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(1)]);
        });

        var handler = Wfs20WriteTestHandler.Create(provider, writer, reader);
        var action = $"""
            <wfs:Update typeName="cities:cities" xmlns:g="{gmlNamespace}">
              <wfs:Property><wfs:ValueReference>g:identifier</wfs:ValueReference><wfs:Value>id-9</wfs:Value></wfs:Property>
              <wfs:Property><wfs:ValueReference>boundedBy</wfs:ValueReference><wfs:Value>new-bb</wfs:Value></wfs:Property>
              <fes:Filter><fes:ResourceId rid="cities.cities.1"/></fes:Filter>
            </wfs:Update>
            """;

        var (status, response) = await ExecuteAsync(action, provider, handler);

        status.Should().Be(StatusCodes.Status200OK, response);
        captured.Should().NotBeNull();
        var attrs = captured!.Value.Operations.Single().Feature!.Value.Attributes;
        attrs["boundedBy"].Should().Be("new-bb");
        attrs[ValidationExtensions.WfsGmlIdentifierAttributeName].Should().Be("id-9");
    }

    private static async Task<(int Status, string Body)> ExecuteAsync(
        string action,
        IMetadataV2GraphProvider provider,
        Wfs20Handler handler)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }));
        services.AddSingleton(provider);
        using var sp = services.BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = sp };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "editor")],
            "Test"));
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/wfs";
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            "<wfs:Transaction service=\"WFS\" version=\"2.0.0\" " +
            "xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" " +
            "xmlns:fes=\"http://www.opengis.net/fes/2.0\" " +
            "xmlns:cities=\"http://honua.io/wfs/cities\">" + action + "</wfs:Transaction>"));
        context.Response.Body = new MemoryStream();

        var result = await handler.HandleTransactionAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private static MetadataV2Object CreateResource(string name, bool includeBoundedBy)
    {
        var fields = new List<MetadataV2Field>
        {
            new() { Name = "objectid", Type = MetadataV2FieldType.Integer, SemanticRoles = ["id.primary"] },
            new() { Name = "name", Type = MetadataV2FieldType.String }
        };
        if (includeBoundedBy)
        {
            fields.Add(new MetadataV2Field { Name = "boundedBy", Type = MetadataV2FieldType.String });
        }

        return new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"res-{name}", Name = name },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            SchemaFields = fields.ToArray()
        };
    }

    private static TestMetadataV2GraphProvider CreateSingleLayerProvider(bool includeBoundedBy)
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-cities", "cities", MetadataV2ObjectType.FeatureDataset,
                fields: CreateResource("cities", includeBoundedBy).SchemaFields)
            .AddStorageBinding("bind-cities", "res-cities", "test.layers.1", storageLayerId: 1)
            .AddService("svc-cities", "cities", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication("pub-cities", "svc-cities", "res-cities", layerIndex: 0, storageBindingId: "bind-cities", publicationType: MetadataV2LayerType.OgcCollection)
            .BuildProvider();

    private static TestMetadataV2GraphProvider CreateMultiLayerProvider()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-1", "layer1", MetadataV2ObjectType.FeatureDataset,
                fields: CreateResource("layer1", includeBoundedBy: false).SchemaFields)
            .AddStorageBinding("bind-1", "res-1", "test.layers.1", storageLayerId: 1)
            .AddResource("res-2", "layer2", MetadataV2ObjectType.FeatureDataset,
                fields: CreateResource("layer2", includeBoundedBy: false).SchemaFields)
            .AddStorageBinding("bind-2", "res-2", "test.layers.2", storageLayerId: 2)
            .AddService("svc-cities", "cities", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication("pub-1", "svc-cities", "res-1", layerIndex: 0, storageBindingId: "bind-1", publicationType: MetadataV2LayerType.OgcCollection)
            .AddPublication("pub-2", "svc-cities", "res-2", layerIndex: 1, storageBindingId: "bind-2", publicationType: MetadataV2LayerType.OgcCollection)
            .BuildProvider();

    private sealed class StubFeatureReader(IReadOnlyDictionary<(int LayerId, long ObjectId), Feature> rows) : IFeatureReader
    {
        public Task<Feature?> GetAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => Task.FromResult(rows.TryGetValue((layerId, featureId), out var row) ? (Feature?)row : null);

        public Task<QueryResult<Feature>> QueryAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        {
            var matched = rows.Where(kvp => kvp.Key.LayerId == layerId).Select(kvp => kvp.Value).ToImmutableArray();
            return Task.FromResult(QueryResult<Feature>.Create(matched.Length, matched));
        }

        public Task<ImmutableArray<long>> QueryObjectIdsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
        {
            var ids = rows.Where(kvp => kvp.Key.LayerId == layerId).Select(kvp => kvp.Key.ObjectId).ToImmutableArray();
            return Task.FromResult(ids);
        }

        public Task<long> CountAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => Task.FromResult((long)rows.Count(kvp => kvp.Key.LayerId == layerId));

        public Task<byte[]?> QueryFlatGeobufAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureExtent?> GetExtentAsync(int layerId, FeatureQuery? query = null, CancellationToken cancellationToken = default)
            => Task.FromResult<FeatureExtent?>(null);

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryStatisticsAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<TemporalExtentResult?> GetTemporalExtentAsync(int layerId, string fieldName, TemporalPropertyType propertyType, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<EstimateResult> GetEstimatesAsync(int layerId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<QueryResult<Feature>> QueryTopFeaturesAsync(int layerId, FeatureQuery query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryDateBinsAsync(int layerId, FeatureQuery query, DateBinDefinition dateBin, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryBinsAsync(int layerId, FeatureQuery query, BinDefinition binDefinition, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ImmutableArray<IReadOnlyDictionary<string, object?>>> QueryH3Async(int layerId, FeatureQuery query, H3AggregationQuery h3Query, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class OutboxCapableRecordingWriter(
        Func<int, FeatureEditBatch, FeatureEditResult> onApply) : IFeatureWriter, IOutboxCapabilityProvider
    {
        public int ApplyCount { get; private set; }
        public bool SupportsTransactionalOutbox => true;
        public string? CapabilityLimitationDescription => null;

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(int layerId, long objectId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            ApplyCount++;
            return Task.FromResult(onApply(layerId, editBatch));
        }
    }

    private sealed class RecordingTransactionalWriter(IFeatureWriterTransaction transaction) : IFeatureWriter
    {
        public Task<IFeatureWriterTransaction> BeginTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => Task.FromResult(transaction);
        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(int layerId, long objectId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RecordingWriterTransaction(
        Func<int, FeatureEditResult> onApply) : IFeatureWriterTransaction
    {
        public List<int> AppliedLayers { get; } = [];
        public int RollbackCount { get; private set; }

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            AppliedLayers.Add(layerId);
            return Task.FromResult(onApply(layerId));
        }

        public Task<FeatureWriterTransactionCommitOutcome> CommitAsync(CancellationToken cancellationToken = default)
            => Task.FromResult(FeatureWriterTransactionCommitOutcome.Committed);

        public Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            RollbackCount++;
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
