// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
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
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TestProtocols = Honua.TestKit.Constants.ProtocolNames;

namespace Honua.Protocols.OData.UnitTests;

[Protocol(TestProtocols.ODataV4)]
public sealed class Wave3RefusedLayerMappingTests
{
    [UnitTest]
    [Operation(Operations.ODataApply)]
    [InterfaceOperation(TestProtocols.ODataV4, "Apply")]
    [Endpoint("GET /odata/Features({layerId})/$apply")]
    public async Task ODataAdvancedQueryHandler_ApplyWithRefusedLayer_Returns403()
    {
        var (handler, context) = CreateAdvancedQueryFixture();
        context.Request.QueryString = new QueryString("?$apply=groupby((name))");

        var result = await handler.HandleApplyAsync(context, layerId: 5, apply: "groupby((name))");
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    [Operation(Operations.ODataSearch)]
    [InterfaceOperation(TestProtocols.ODataV4, "Search")]
    [Endpoint("GET /odata/Features({layerId})/$search")]
    public async Task ODataAdvancedQueryHandler_SearchWithRefusedLayer_Returns403()
    {
        var (handler, context) = CreateAdvancedQueryFixture();
        context.Request.QueryString = new QueryString("?$search=alpha");

        var result = await handler.HandleSearchAsync(context, layerId: 5, search: "alpha");
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    [Operation(Operations.ODataBatch)]
    [InterfaceOperation(TestProtocols.ODataV4, "Batch")]
    [Endpoint("POST /odata/$batch")]
    public async Task ODataBatchAtomicGroup_CreateWithDeniedReadback_Returns201Acknowledgement()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(1, 99, Arg.Any<CancellationToken>())
            .Returns<Feature?>(_ => throw new ResourceAccessDeniedException());
        var writer = new StubFeatureWriter(new FeatureEditResult
        {
            CreatedCount = 1,
            UpdatedCount = 0,
            DeletedCount = 0,
            CreateResults = [EditOperationResult.Success(99)],
            UpdateResults = [],
            DeleteResults = []
        });

        var sub = await ExecuteAtomicBatchAsync(reader, writer, """
        {
          "requests": [
            {
              "id": "1",
              "atomicityGroup": "g1",
              "method": "POST",
              "url": "Layers(1)/Features",
              "headers": { "content-type": "application/json" },
              "body": { "name": "created" }
            }
          ]
        }
        """);

        sub.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status201Created);
        sub.GetProperty("body").GetProperty("ObjectId").GetInt64().Should().Be(99);
        sub.GetProperty("body").GetProperty("LayerId").GetInt32().Should().Be(1);
    }

    [UnitTheory]
    [InlineData("null")]
    [InlineData("cancelled")]
    [InlineData("error")]
    [Operation(Operations.ODataBatch)]
    [InterfaceOperation(TestProtocols.ODataV4, "Batch")]
    [Endpoint("POST /odata/$batch")]
    public async Task ODataBatchAtomicGroup_CreateWithUnavailableReadback_ReturnsIdentityOnlyAcknowledgement(string mode)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(1, 99, Arg.Any<CancellationToken>())
            .Returns<Feature?>(_ => mode switch
            {
                "null" => (Feature?)null,
                "cancelled" => throw new OperationCanceledException(),
                _ => throw new InvalidOperationException("readback failed")
            });
        var writer = new StubFeatureWriter(new FeatureEditResult
        {
            CreatedCount = 1,
            UpdatedCount = 0,
            DeletedCount = 0,
            CreateResults = [EditOperationResult.Success(99)],
            UpdateResults = [],
            DeleteResults = []
        });

        var sub = await ExecuteAtomicBatchAsync(reader, writer, """
        {
          "requests": [
            {
              "id": "1",
              "atomicityGroup": "g1",
              "method": "POST",
              "url": "Layers(1)/Features",
              "headers": { "content-type": "application/json" },
              "body": { "name": "created" }
            }
          ]
        }
        """);

        sub.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status201Created);
        var body = sub.GetProperty("body");
        body.GetProperty("ObjectId").GetInt64().Should().Be(99);
        body.GetProperty("LayerId").GetInt32().Should().Be(1);
        body.TryGetProperty("name", out _).Should().BeFalse("unavailable readback must not echo submitted attributes");
        body.TryGetProperty("@odata.etag", out _).Should().BeFalse();
        if (sub.TryGetProperty("headers", out var headers))
        {
            headers.TryGetProperty("ETag", out _).Should().BeFalse();
        }
    }

    [UnitTest]
    [Operation(Operations.ODataBatch)]
    [InterfaceOperation(TestProtocols.ODataV4, "Batch")]
    [Endpoint("POST /odata/$batch")]
    public async Task ODataBatchAtomicGroup_PatchWithDeniedSnapshotRead_Returns403()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(1, 42, Arg.Any<CancellationToken>())
            .Returns<Feature?>(_ => throw new ResourceAccessDeniedException());
        var writer = Substitute.For<IFeatureWriter>();

        var sub = await ExecuteAtomicBatchAsync(reader, writer, PatchBatchJson());

        sub.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status403Forbidden, "sub={0}", sub.GetRawText());
    }

    [UnitTest]
    [Operation(Operations.ODataBatch)]
    [InterfaceOperation(TestProtocols.ODataV4, "Batch")]
    [Endpoint("POST /odata/$batch")]
    public async Task ODataBatchAtomicGroup_PatchWithDeniedReadback_AcknowledgesTheCommittedUpdate()
    {
        var existing = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "orig"));
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(1, 42, Arg.Any<CancellationToken>())
            .Returns(
                _ => Task.FromResult<Feature?>(existing),
                _ => throw new ResourceAccessDeniedException());
        var writer = new StubFeatureWriter(new FeatureEditResult
        {
            CreatedCount = 0,
            UpdatedCount = 1,
            DeletedCount = 0,
            CreateResults = [],
            UpdateResults = [EditOperationResult.Success(42)],
            DeleteResults = []
        });

        var sub = await ExecuteAtomicBatchAsync(reader, writer, PatchBatchJson());

        sub.GetProperty("status").GetInt32().Should().Be(StatusCodes.Status204NoContent, "sub={0}", sub.GetRawText());
    }

    private static string PatchBatchJson() => """
    {
      "requests": [
        {
          "id": "1",
          "atomicityGroup": "g1",
          "method": "PATCH",
          "url": "Layers(1)/Features(42)",
          "headers": { "content-type": "application/json" },
          "body": { "name": "updated" }
        }
      ]
    }
    """;

    private static (ODataAdvancedQueryHandler Handler, DefaultHttpContext Context) CreateAdvancedQueryFixture()
    {
        var graphProvider = BuildGraph(layerIndex: 5, "notes");
        var reader = Substitute.For<IFeatureReader>();
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns<ImmutableArray<string>>(_ => throw new ResourceAccessDeniedException());
        var crs = Substitute.For<ICrsRegistry>();
        var queryService = CreateQueryService();
        var resolver = CreateResolver(reader, Substitute.For<IFeatureWriter>());
        var searchService = new ODataSearchService(
            new ODataSearchDependencies(
                reader, Substitute.For<IRelationshipStore>(), Substitute.For<IStreamingFeatureStore>(),
                Substitute.For<IGeometryService>(), crs, graphProvider, resolver, Options.Create(new ODataOptions())),
            queryService);
        var validation = new ODataValidationService(
            new CommonQueryValidator(Options.Create(new LimitsOptions())), Options.Create(new ODataOptions()));
        var handler = new ODataAdvancedQueryHandler(
            new ODataQuerySearchService(queryService, searchService, crs), validation, NullLogger<ODataAdvancedQueryHandler>.Instance);
        var sp = BuildServices(graphProvider, resolver, masks);
        var context = new DefaultHttpContext { RequestServices = sp };
        context.Response.Body = new MemoryStream();
        return (handler, context);
    }

    private static async Task<JsonElement> ExecuteAtomicBatchAsync(
        IFeatureReader reader, IFeatureWriter writer, string batchJson)
    {
        var graphProvider = BuildBatchGraph(layerIndex: 1, "parcels");
        var resolver = CreateResolver(reader, writer);
        var sp = BuildServices(graphProvider, resolver, masks: null);
        var ctx = new DefaultHttpContext
        {
            RequestServices = sp,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "bob"), new Claim(ClaimTypes.Role, "admin")], "test"))
        };
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/odata/$batch";
        ctx.Request.ContentType = "application/json";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(batchJson));
        ctx.Response.Body = new MemoryStream();
        var handler = new ODataBatchOperationHandler(CreateBatchDependencies(reader, writer), NullLogger<ODataBatchOperationHandler>.Instance);
        var result = await handler.HandleBatchRequestAsync(ctx);
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        return doc.RootElement.GetProperty("responses")[0].Clone();
    }

    private sealed record GraphSpec
    {
        public required int LayerIndex { get; init; }
        public required string Name { get; init; }
        public bool IncludeStorageBinding { get; init; }
    }

    private static TestMetadataV2GraphProvider BuildGraph(int layerIndex, string name) =>
        BuildGraphFromSpec(new GraphSpec { LayerIndex = layerIndex, Name = name, IncludeStorageBinding = true });

    private static TestMetadataV2GraphProvider BuildBatchGraph(int layerIndex, string name) =>
        BuildGraphFromSpec(new GraphSpec { LayerIndex = layerIndex, Name = name });

    private static TestMetadataV2GraphProvider BuildGraphFromSpec(GraphSpec spec)
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddResource(
                $"res-{spec.Name}",
                spec.Name,
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true });
        if (spec.IncludeStorageBinding)
        {
            builder.AddStorageBinding($"bind-{spec.Name}", $"res-{spec.Name}", spec.Name, storageLayerId: spec.LayerIndex);
        }

        return builder
            .AddService("svc-odata", "odata-svc", protocols: [ServiceProtocols.OData], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication($"pub-{spec.Name}", "svc-odata", $"res-{spec.Name}", layerIndex: spec.LayerIndex, serviceLocalId: $"{spec.LayerIndex}", storageBindingId: spec.IncludeStorageBinding ? $"bind-{spec.Name}" : null)
            .BuildProvider();
    }

    private static ODataQueryService CreateQueryService() =>
        new(
            Substitute.For<IFilterExpressionService>(),
            Substitute.For<IQueryParameterAdapter<ODataQueryParameters>>(),
            Substitute.For<IQueryProcessor>());

    private static ODataFeatureProviderResolver CreateResolver(IFeatureReader reader, IFeatureWriter writer)
    {
        var provider = Substitute.For<IFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.Postgis);
        provider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        provider.Reader.Returns(reader);
        provider.Writer.Returns(writer);
        var router = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(), new FeatureDataProviderRegistry([provider]));
        return new ODataFeatureProviderResolver(reader, writer, router);
    }

    private static ServiceProvider BuildServices(
        IMetadataV2GraphProvider graphProvider, ODataFeatureProviderResolver resolver, IFieldMaskSource? masks)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValidationServices();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(resolver);
        services.AddSingleton(Options.Create(new ODataOptions()));
        services.AddSingleton(Options.Create(new RbacOptions()));
        services.AddSingleton(Options.Create(new LimitsOptions()));
        if (masks is not null)
        {
            services.AddSingleton(masks);
        }

        return services.BuildServiceProvider();
    }

    private static ODataBatchDependencies CreateBatchDependencies(IFeatureReader reader, IFeatureWriter writer) =>
        new(
            reader, writer, Substitute.For<IGeometryService>(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            Substitute.For<ICrsRegistry>(), new EditLimits(),
            new ODataValidationService(new CommonQueryValidator(Options.Create(new LimitsOptions())), Options.Create(new ODataOptions())),
            new ETagService(), new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()));

    private sealed class StubFeatureWriter(FeatureEditResult result) : IFeatureWriter
    {
        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
            => Task.FromResult(result);
    }
}
