// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Collaboration;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests;

// Regression tests for OData Batch 4 audit fixes (OGC-04, OGC-06, OGC-09).
public sealed class AuditFixODataBatch4Tests
{
    [UnitTest]
    public async Task ODataBatchAtomicGroup_PatchLockedFeature_Returns423Locked_OGC04()
    {
        var existing = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "original"));
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(1, 42, Arg.Any<CancellationToken>()).Returns(existing);

        var writer = Substitute.For<IFeatureWriter>();
        var lockService = new InMemoryFeatureLockService();
        var claim = await lockService.ClaimAsync(
            new FeatureRef("odata-svc", 1, "42"),
            new LockHolder("alice", SessionId: "session-alice"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite,
            CancellationToken.None);
        claim.IsSuccess.Should().BeTrue();

        const string batchJson = """
        {
          "requests": [
            {
              "id": "1",
              "atomicityGroup": "g1",
              "method": "PATCH",
              "url": "Layers(1)/Features(42)",
              "headers": { "content-type": "application/json" },
              "body": { "name": "overwritten-by-bob" }
            }
          ]
        }
        """;

        var ctx = await ExecuteJsonBatchAsync(reader, writer, (batchJson, "bob", lockService));
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        var subResponse = doc.RootElement.GetProperty("responses")[0];
        subResponse.GetProperty("status").GetInt32().Should().Be(423, $"OData $batch atomic PATCH on locked feature must return 423 Locked, body={subResponse}");
        await writer.DidNotReceiveWithAnyArgs().ApplyEditsAsync(default, default, default);
    }

    [UnitTest]
    public async Task ODataSearch_WithPolicyMaskedStringField_ExcludesMaskedFieldFromSearchQuery_OGC06()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-notes",
                "notes",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "title", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "secret_notes", Type = MetadataV2FieldType.String, Nullable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-notes", "res-notes", "notes", storageLayerId: 5)
            .AddService("svc-odata", "odata-svc", protocols: [ServiceProtocols.OData], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-notes", "svc-odata", "res-notes", layerIndex: 5, serviceLocalId: "5", storageBindingId: "bind-notes")
            .BuildProvider();

        FeatureQuery? capturedQuery = null;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(5, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedQuery = call.ArgAt<FeatureQuery>(1);
                return Task.FromResult(QueryResult<Feature>.Create(0, ImmutableArray<Feature>.Empty));
            });

        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret_notes"));

        var queryAdapter = Substitute.For<IQueryParameterAdapter<ODataQueryParameters>>();
        queryAdapter.ConvertAsync(Arg.Any<ODataQueryParameters>(), Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(QueryAdapterResult.Success(new UnifiedQuery { Limit = 10 })));
        var queryProcessor = Substitute.For<IQueryProcessor>();
        queryProcessor.OptimizeQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(call => call.ArgAt<UnifiedQuery>(0));
        queryProcessor.ValidateQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(QueryValidationResult.Success());
        queryProcessor.ToFeatureQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(new FeatureQuery { Limit = 10 });

        var queryService = new ODataQueryService(
            Substitute.For<IFilterExpressionService>(),
            queryAdapter,
            queryProcessor);

        var searchProvider = Substitute.For<IFeatureDataProvider>();
        searchProvider.ProviderName.Returns(DataProviderNames.Postgis);
        searchProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        searchProvider.Reader.Returns(reader);
        var providerRouter = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new FeatureDataProviderRegistry([searchProvider]));
        var searchService = new ODataSearchService(
            new ODataSearchDependencies(
                reader,
                Substitute.For<IRelationshipStore>(),
                Substitute.For<IStreamingFeatureStore>(),
                Substitute.For<IGeometryService>(),
                Substitute.For<ICrsRegistry>(),
                graphProvider,
                new ODataFeatureProviderResolver(reader, Substitute.For<IFeatureWriter>(), providerRouter),
                Options.Create(new ODataOptions())),
            queryService);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValidationServices();
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(masks);
        services.AddSingleton(Options.Create(new LimitsOptions()));
        using var sp = services.BuildServiceProvider();
        var ctx = new DefaultHttpContext { RequestServices = sp };

        var searchResult = await searchService.HandleSearchAsync(
            new ODataSearchRequest(5, "alpha", "https://example.test") { Top = 10, Context = ctx },
            CancellationToken.None);

        searchResult.Should().NotBeNull();
        capturedQuery.Should().NotBeNull();
        var sql = capturedQuery!.Value.SqlFilter?.Sql ?? string.Empty;
        sql.Should().Contain("title");
        sql.Should().NotContain("secret_notes", "policy-masked fields must be excluded before building $search predicates");
    }

    [UnitTest]
    public async Task ODataAggregationHandler_RejectsNonTerminalNonFilterTransforms_OGC09()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-pop", Name = "pop" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "state", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.Integer }
            ]
        };

        var reader = Substitute.For<IFeatureReader>();
        var queryService = new ODataQueryService(
            Substitute.For<IFilterExpressionService>(),
            Substitute.For<IQueryParameterAdapter<ODataQueryParameters>>(),
            Substitute.For<IQueryProcessor>());
        var handler = new ODataAggregationHandler(
            reader,
            streamingFeatureStore: null,
            queryService);

        var act = () => handler.ProcessAggregationAsync(
            new ODataAggregationRequest(
                1,
                resource,
                "groupby((state), aggregate(population with sum as Total))/aggregate(Total with max as MaxPop)")
            { BaseUrl = "https://example.test", PublicLayerId = 1 },
            CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>(
            "non-terminal groupby/compute/aggregate segments must be rejected with 400 rather than silently dropped");
        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default, default);
    }

    [UnitTest]
    public async Task ODataBatchAtomicGroup_PutAndDeleteWithIfNoneMatch_RegistersSnapshotPreconditions()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(1, 42, Arg.Any<CancellationToken>())
            .Returns(Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "orig-42")));
        reader.GetAsync(1, 43, Arg.Any<CancellationToken>())
            .Returns(Feature.Create(43, null, ImmutableDictionary<string, object?>.Empty.Add("name", "orig-43")));
        var writer = new RecordingFeatureWriter();
        const string batchJson = """
        {
          "requests": [
            {
              "id": "1",
              "atomicityGroup": "g1",
              "method": "PUT",
              "url": "Layers(1)/Features(42)",
              "headers": { "content-type": "application/json", "If-None-Match": "\"stale-etag\"" },
              "body": { "name": "updated-42" }
            },
            {
              "id": "2",
              "atomicityGroup": "g1",
              "method": "DELETE",
              "url": "Layers(1)/Features(43)",
              "headers": { "If-None-Match": "\"stale-etag\"" }
            }
          ]
        }
        """;

        await ExecuteJsonBatchAsync(reader, writer, (batchJson, "alice", null));

        writer.CapturedBatch.Should().NotBeNull();
        writer.CapturedBatch!.Value.Preconditions.Should().Contain(p => p.ObjectId == 42);
        writer.CapturedBatch.Value.Preconditions.Should().Contain(p => p.ObjectId == 43);
    }

    private static async Task<DefaultHttpContext> ExecuteJsonBatchAsync(
        IFeatureReader reader,
        IFeatureWriter writer,
        (string Json, string User, IFeatureLockService? LockService) request)
    {
        using var sp = BuildBatchServiceProvider(reader, writer, request.LockService);
        var ctx = new DefaultHttpContext
        {
            RequestServices = sp,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, request.User), new Claim(ClaimTypes.Role, "admin")], "test"))
        };
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/odata/$batch";
        ctx.Request.ContentType = "application/json";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(request.Json));
        ctx.Response.Body = new MemoryStream();

        var handler = CreateBatchHandler(reader, writer);
        var result = await handler.HandleBatchRequestAsync(ctx);
        await result.ExecuteAsync(ctx);
        return ctx;
    }

    private static ServiceProvider BuildBatchServiceProvider(
        IFeatureReader reader,
        IFeatureWriter writer,
        IFeatureLockService? lockService)
        => BuildBatchServiceProvider((reader, writer), CreateParcelsGraphProvider(), lockService);

    internal static ServiceProvider BuildBatchServiceProvider(
        (IFeatureReader Reader, IFeatureWriter Writer) store,
        IMetadataV2GraphProvider graphProvider,
        IFeatureLockService? lockService = null)
    {
        var postgisProvider = Substitute.For<IFeatureDataProvider>();
        postgisProvider.ProviderName.Returns(DataProviderNames.Postgis);
        postgisProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        postgisProvider.Reader.Returns(store.Reader);
        postgisProvider.Writer.Returns(store.Writer);
        var batchRouter = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new FeatureDataProviderRegistry([postgisProvider]));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValidationServices();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(new ODataFeatureProviderResolver(store.Reader, store.Writer, batchRouter));
        if (lockService is not null)
        {
            services.AddSingleton(lockService);
            services.AddSingleton<IFeatureEditGuard>(new FeatureEditGuard(lockService));
        }
        services.AddSingleton(Options.Create(new ODataOptions()));
        services.AddSingleton(Options.Create(new RbacOptions()));
        services.AddSingleton(Options.Create(new LimitsOptions()));
        return services.BuildServiceProvider();
    }

    private static TestMetadataV2GraphProvider CreateParcelsGraphProvider() =>
        new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-parcels",
                "parcels",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService("svc-odata", "odata-svc", protocols: [ServiceProtocols.OData], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-parcels", "svc-odata", "res-parcels", layerIndex: 1, serviceLocalId: "1")
            .BuildProvider();

    internal static ODataBatchOperationHandler CreateBatchHandler(IFeatureReader reader, IFeatureWriter writer) =>
        new(
            new ODataBatchDependencies(
                reader,
                writer,
                Substitute.For<IGeometryService>(),
                new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
                Substitute.For<ICrsRegistry>(),
                new EditLimits(),
                new ODataValidationService(
                    new CommonQueryValidator(Options.Create(new LimitsOptions())),
                    Options.Create(new ODataOptions())),
                new ETagService(),
                new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
                new EditProcessor(NullLogger<EditProcessor>.Instance),
                new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>())),
            NullLogger<ODataBatchOperationHandler>.Instance);

    internal sealed class RecordingFeatureWriter : IFeatureWriter
    {
        public FeatureEditBatch? CapturedBatch { get; private set; }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            CapturedBatch = editBatch;
            return Task.FromResult(FeatureEditResult.Success(
                createdCount: 0,
                updatedCount: editBatch.Updates.Length,
                deletedCount: editBatch.Deletes.Length,
                createdIds: ImmutableArray<long>.Empty,
                createResults: ImmutableArray<EditOperationResult>.Empty,
                updateResults: editBatch.Updates.Select(u => EditOperationResult.Success(u.Id)).ToImmutableArray(),
                deleteResults: editBatch.Deletes.Select(id => EditOperationResult.Success(id)).ToImmutableArray()));
        }
    }
}
