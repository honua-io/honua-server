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
using Honua.Core.Features.Caching;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Honua.Tests.ParquetUnitSupport;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using TestProtocols = Honua.TestKit.Constants.ProtocolNames;

namespace Honua.Protocols.OData.UnitTests;

[Protocol(TestProtocols.ODataV4)]
public sealed class ODataAuditWave3Tests
{
    [UnitTest]
    public async Task ODataQueryHandler_GeoParquetExport_OmitsCallerMaskedFieldsFromParquetSchema()
    {
        var graphProvider = CreateMaskedLayerGraphProvider();
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret_salary"));

        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(5, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(0, ImmutableArray<Feature>.Empty));

        var (queryHandler, _, sp) = CreateQueryHandlers(graphProvider, reader, masks);
        using var disposableSp = sp;

        var ctx = CreateHttpContext(sp, "/odata/Layers(5)/Features", "?$format=parquet&$top=0");
        var result = await queryHandler.HandleGetFeaturesNonStreamingAsync(
            ctx,
            layerId: 5,
            top: 0,
            format: "parquet");
        await result.ExecuteAsync(ctx);

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        ctx.Response.Body.Position = 0;
        using var parquetReader = ArrowParquetTestReader.OpenLeavingStreamOpen(ctx.Response.Body);
        var columnNames = parquetReader.Schema.FieldsList.Select(static f => f.Name).ToArray();
        columnNames.Should().Contain("public_name");
        columnNames.Should().NotContain("secret_salary");
    }

    [UnitTest]
    public async Task ODataQueryHandler_GeoParquetExportWithMoreRows_AdvertisesTheNextPage()
    {
        var graphProvider = CreateMaskedLayerGraphProvider();
        var reader = Substitute.For<IFeatureReader>();
        var moreRowsThanAnyPage = Enumerable.Range(1, new ODataOptions().MaxPageSize + 1)
            .Select(id => Feature.Create(id, null, ImmutableDictionary<string, object?>.Empty.Add("public_name", $"row {id}")))
            .ToImmutableArray();
        reader.QueryAsync(5, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(moreRowsThanAnyPage.Length, moreRowsThanAnyPage));

        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<string>.Empty);
        var (queryHandler, _, sp) = CreateQueryHandlers(graphProvider, reader, masks);
        using var disposableSp = sp;

        var ctx = CreateHttpContext(sp, "/odata/Layers(5)/Features", "?$format=parquet");
        var result = await queryHandler.HandleGetFeaturesNonStreamingAsync(
            ctx,
            layerId: 5,
            format: "parquet");
        await result.ExecuteAsync(ctx);

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        var link = ctx.Response.Headers.Link.ToString();
        link.Should().StartWith("<https://localhost/odata/Layers(5)/Features?").And.EndWith(">; rel=\"next\"");
        link.Should().Contain("$format=parquet");
    }

    [UnitTest]
    public async Task ODataQueryAndStreamingHandlers_SelectMaskedField_Return400UnknownField()
    {
        var graphProvider = CreateMaskedLayerGraphProvider();
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret_salary"));

        var reader = Substitute.For<IFeatureReader>();
        var (queryHandler, streamingHandler, sp) = CreateQueryHandlers(graphProvider, reader, masks);
        using var disposableSp = sp;

        var nonStreamCtx = CreateHttpContext(sp, "/odata/Layers(5)/Features", "?$select=secret_salary&$top=10");
        var nonStreamResult = await queryHandler.HandleGetFeaturesNonStreamingAsync(
            nonStreamCtx,
            layerId: 5,
            select: "secret_salary",
            top: 10);
        await nonStreamResult.ExecuteAsync(nonStreamCtx);
        nonStreamCtx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var streamCtx = CreateHttpContext(sp, "/odata/Layers(5)/Features", "?$select=secret_salary&$top=10");
        var streamResult = await streamingHandler.HandleGetFeaturesAsync(
            streamCtx,
            layerId: 5,
            select: "secret_salary",
            top: "10");
        await streamResult.ExecuteAsync(streamCtx);
        streamCtx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [UnitTest]
    public async Task ODataMetadataHandler_WithHiddenKeyAndRefusedTargetRelationships_WithdrawsNavigationProperties()
    {
        var baseGraph = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-origin",
                "origin",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "public_fk", Type = MetadataV2FieldType.Integer, Nullable = true },
                    new MetadataV2Field { Name = "secret_fk", Type = MetadataV2FieldType.Integer, Nullable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource(
                "res-visible-target",
                "visible_target",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "target_fk", Type = MetadataV2FieldType.Integer, Nullable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource(
                "res-refused-target",
                "refused_target",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "target_fk", Type = MetadataV2FieldType.Integer, Nullable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService("svc-odata", "odata-svc", protocols: [ServiceProtocols.OData], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-origin", "svc-odata", "res-origin", layerIndex: 1, publicationType: MetadataV2LayerType.ODataEntitySet)
            .AddPublication("pub-visible", "svc-odata", "res-visible-target", layerIndex: 2, publicationType: MetadataV2LayerType.ODataEntitySet)
            .AddPublication("pub-refused", "svc-odata", "res-refused-target", layerIndex: 3, publicationType: MetadataV2LayerType.ODataEntitySet)
            .Build();

        var graph = baseGraph with
        {
            Resources = baseGraph.Resources.Select(r => r.Metadata.Id == "res-origin"
                ? r with
                {
                    Relationships =
                    [
                        new MetadataV2Relationship
                        {
                            Id = "rel-visible",
                            Name = "VisibleRel",
                            RelatedResourceId = "res-visible-target",
                            OriginField = "public_fk",
                            DestinationField = "target_fk"
                        },
                        new MetadataV2Relationship
                        {
                            Id = "rel-hidden-key",
                            Name = "SecretKeyRel",
                            RelatedResourceId = "res-visible-target",
                            OriginField = "secret_fk",
                            DestinationField = "target_fk"
                        },
                        new MetadataV2Relationship
                        {
                            Id = "rel-refused-target",
                            Name = "RefusedTargetRel",
                            RelatedResourceId = "res-refused-target",
                            OriginField = "public_fk",
                            DestinationField = "target_fk"
                        }
                    ]
                }
                : r).ToArray()
        };

        var graphProvider = new TestMetadataV2GraphProvider(graph);
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var res = call.ArgAt<MetadataV2Object>(0);
                if (res.Metadata.Id == "res-refused-target")
                {
                    throw new ResourceAccessDeniedException();
                }

                return res.Metadata.Id == "res-origin"
                    ? Task.FromResult(ImmutableArray.Create("secret_fk"))
                    : Task.FromResult(ImmutableArray<string>.Empty);
            });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(masks);
        using var sp = services.BuildServiceProvider();

        var ctx = CreateHttpContext(sp, "/odata/$metadata", string.Empty);
        ctx.Request.Headers.Accept = "application/xml";

        var metadataHandler = new ODataMetadataHandler(
            new ODataMetadataService(NullLogger<ODataMetadataLog>.Instance),
            new ODataValidationService(
                new CommonQueryValidator(Options.Create(new LimitsOptions())),
                Options.Create(new ODataOptions())));

        var result = await metadataHandler.HandleGetMetadataAsync(ctx);
        await result.ExecuteAsync(ctx);

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        ctx.Response.Body.Position = 0;
        using var streamReader = new StreamReader(ctx.Response.Body);
        var xml = await streamReader.ReadToEndAsync();
        xml.Should().Contain("VisibleRel");
        xml.Should().NotContain("SecretKeyRel");
        xml.Should().NotContain("RefusedTargetRel");
    }

    [UnitTest]
    public async Task ODataSearchService_HandleApplyAsync_RejectsMaskedFieldInGroupBy()
    {
        var graphProvider = CreateMaskedLayerGraphProvider();
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret_salary"));

        var reader = Substitute.For<IFeatureReader>();
        var (searchService, sp) = CreateSearchService(graphProvider, reader, Substitute.For<IRelationshipStore>(), masks);
        using var disposableSp = sp;

        var ctx = CreateHttpContext(sp, "/odata/Layers(5)/Features", "?$apply=groupby((secret_salary),aggregate($count as c))");
        var act = () => searchService.HandleApplyAsync(
            new ODataApplyRequest(5, "groupby((secret_salary),aggregate($count as c))", null, "https://example.test", ctx));

        await act.Should().ThrowAsync<Honua.Core.Exceptions.ValidationException>()
            .WithMessage("*Unknown field 'secret_salary' in $apply*");
        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [UnitTest]
    public async Task ODataSearchService_ProcessExpandAsync_RejectsMaskedFieldInRelatedSelectBeforeQuery()
    {
        var baseGraph = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-parent",
                "parents",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "parent_key", Type = MetadataV2FieldType.Integer, Nullable = false }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource(
                "res-child",
                "children",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "child_fk", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "public_label", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "secret_note", Type = MetadataV2FieldType.String, Nullable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-parent", "res-parent", "parents", storageLayerId: 1)
            .AddStorageBinding("bind-child", "res-child", "children", storageLayerId: 2)
            .AddService("svc-odata", "odata-svc", protocols: [ServiceProtocols.OData], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-parent", "svc-odata", "res-parent", layerIndex: 1, storageBindingId: "bind-parent", publicationType: MetadataV2LayerType.ODataEntitySet)
            .AddPublication("pub-child", "svc-odata", "res-child", layerIndex: 2, storageBindingId: "bind-child", publicationType: MetadataV2LayerType.ODataEntitySet)
            .Build();

        var graph = baseGraph with
        {
            Resources = baseGraph.Resources.Select(r => r.Metadata.Id == "res-parent"
                ? r with
                {
                    Relationships =
                    [
                        new MetadataV2Relationship
                        {
                            Id = "rel-children",
                            Name = "Children",
                            RelatedResourceId = "res-child",
                            OriginField = "parent_key",
                            DestinationField = "child_fk"
                        }
                    ]
                }
                : r).ToArray()
        };

        var graphProvider = new TestMetadataV2GraphProvider(graph);
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(call => call.ArgAt<MetadataV2Object>(0).Metadata.Id == "res-child"
                ? Task.FromResult(ImmutableArray.Create("secret_note"))
                : Task.FromResult(ImmutableArray<string>.Empty));

        var relationshipStore = Substitute.For<IRelationshipStore>();
        var (searchService, sp) = CreateSearchService(graphProvider, Substitute.For<IFeatureReader>(), relationshipStore, masks);
        using var disposableSp = sp;

        var parentResource = graph.Resources.Single(static r => r.Metadata.Id == "res-parent");
        var ctx = CreateHttpContext(sp, "/odata/Layers(1)/Features", "?$expand=Children($select=secret_note)");

        var act = () => searchService.ProcessExpandAsync(
            "Children($select=secret_note)",
            parentResource,
            sourceStorageLayerId: 1,
            objectIds: [10L],
            context: ctx,
            cancellationToken: CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*Unknown field in $expand $select: secret_note*");
        await relationshipStore.DidNotReceiveWithAnyArgs().QueryRelatedAsync(default, default!, default);
    }

    [UnitTest]
    public async Task ODataBatchOperationHandler_MultiTenantLayerIndexCollision_EvictsResolvedStorageLayerNotOtherTenant()
    {
        // Tenant A owns StorageLayerId=1 (LayerIndex=1).
        // Tenant B owns StorageLayerId=5 (LayerIndex=1).
        // Tenant B writes Layers(1)/Features(42) via $batch: must evict Tenant B's storage layer 5,
        // service, and collection tags without leaking eviction onto Tenant A's service or collection tags.
        var baseGraph = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-a",
                "tenant_a_parcels",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource(
                "res-b",
                "tenant_b_parcels",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-a", "res-a", "tenant_a_parcels", storageLayerId: 1)
            .AddStorageBinding("bind-b", "res-b", "tenant_b_parcels", storageLayerId: 5)
            .AddService("svc-a", "svc-a", protocols: [ServiceProtocols.OData], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService("svc-b", "svc-b", protocols: [ServiceProtocols.OData], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-a", "svc-a", "res-a", layerIndex: 1, storageBindingId: "bind-a", publicationType: MetadataV2LayerType.ODataEntitySet)
            .AddPublication("pub-b", "svc-b", "res-b", layerIndex: 1, storageBindingId: "bind-b", publicationType: MetadataV2LayerType.ODataEntitySet)
            .Build();

        var graph = baseGraph with
        {
            Services = baseGraph.Services.Select(s => s with
            {
                Metadata = s.Metadata with { Tenant = s.Metadata.Id == "svc-a" ? "tenant-a" : "tenant-b" }
            }).ToArray(),
            Publications = baseGraph.Publications.Select(p => p with
            {
                Metadata = p.Metadata with { Tenant = p.Metadata.Id == "pub-a" ? "tenant-a" : "tenant-b" }
            }).ToArray()
        };
        var graphProvider = new TestMetadataV2GraphProvider(graph);

        var existing = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "before"));
        var updated = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "after"));
        var getCount = 0;
        var reader = Substitute.For<IFeatureReader, IManagedFeatureWriteSupport>();
        ((IManagedFeatureWriteSupport)reader).SupportsManagedWritesAsync(default, default).ReturnsForAnyArgs(true);
        reader.GetAsync(default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                if (call.ArgAt<int>(0) != 5 || call.ArgAt<long>(1) != 42)
                {
                    return (Feature?)null;
                }

                return Interlocked.Increment(ref getCount) == 1 ? existing : updated;
            });

        var appliedLayerIds = new List<int>();
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(call =>
            {
                appliedLayerIds.Add(call.ArgAt<int>(0));
                return FeatureEditResult.Success(0, 1, 0, updateResults: ImmutableArray.Create(EditOperationResult.Success(42)));
            });

        var postgisProvider = Substitute.For<IFeatureDataProvider>();
        postgisProvider.ProviderName.Returns(DataProviderNames.Postgis);
        postgisProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        postgisProvider.Reader.Returns(reader);
        postgisProvider.Writer.Returns(writer);
        var router = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new FeatureDataProviderRegistry([postgisProvider]));

        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns("tenant-b");

        var outputCacheStore = new RecordingOutputCacheStore();
        var responseCache = Substitute.For<IResponseCache>();
        var scopeServices = new ServiceCollection();
        scopeServices.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        using var scopeProvider = scopeServices.BuildServiceProvider();
        var invalidationService = new OutputCacheInvalidationService(
            outputCacheStore,
            responseCache,
            null,
            scopeProvider.GetRequiredService<IServiceScopeFactory>(),
            null,
            NullLogger<OutputCacheInvalidationService>.Instance);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValidationServices();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(tenantContext);
        services.AddSingleton(new ODataFeatureProviderResolver(reader, writer, router));
        services.AddSingleton(invalidationService);
        services.AddSingleton(Options.Create(new ODataOptions()));
        services.AddSingleton(Options.Create(new RbacOptions()));
        services.AddSingleton(Options.Create(new LimitsOptions()));
        using var sp = services.BuildServiceProvider();

        var batchJson = """
        {
          "requests": [
            {
              "id": "1",
              "atomicityGroup": "g1",
              "method": "PATCH",
              "url": "Layers(1)/Features(42)",
              "headers": { "content-type": "application/json" },
              "body": { "name": "after" }
            }
          ]
        }
        """;

        var ctx = new DefaultHttpContext
        {
            RequestServices = sp,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "tenant-b-editor"), new Claim(ClaimTypes.Role, "admin")],
                "test"))
        };
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("example.test");
        ctx.Request.Method = HttpMethods.Post;
        ctx.Request.Path = "/odata/$batch";
        ctx.Request.ContentType = "application/json";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(batchJson));
        ctx.Response.Body = new MemoryStream();

        var handler = new ODataBatchOperationHandler(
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
                new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>(), invalidationService)),
            NullLogger<ODataBatchOperationHandler>.Instance);

        var result = await handler.HandleBatchRequestAsync(ctx);
        await result.ExecuteAsync(ctx);

        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        doc.RootElement.GetProperty("responses")[0].GetProperty("status").GetInt32().Should().Be(StatusCodes.Status200OK);
        appliedLayerIds.Should().Equal(5);
        outputCacheStore.EvictedTags.Should().Contain("layer:5");
        outputCacheStore.EvictedTags.Should().Contain("service:svc-b");
        outputCacheStore.EvictedTags.Should().Contain("collection:pub-b");
        outputCacheStore.EvictedTags.Should().Contain("collection:tenant_b_parcels");
        outputCacheStore.EvictedTags.Should().NotContain("service:svc-a");
        outputCacheStore.EvictedTags.Should().NotContain("collection:pub-a");
        outputCacheStore.EvictedTags.Should().NotContain("collection:tenant_a_parcels");
    }

    private static TestMetadataV2GraphProvider CreateMaskedLayerGraphProvider() =>
        new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-employees",
                "employees",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = true, SemanticRoles = ["geometry.primary"] },
                    new MetadataV2Field { Name = "public_name", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "secret_salary", Type = MetadataV2FieldType.Integer, Nullable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                spatial: new MetadataV2ObjectSpatial
                {
                    SpatialReference = MetadataV2SpatialReference.Wgs84,
                    GeometryType = MetadataV2GeometryType.Point,
                    PrimaryGeometryField = "shape"
                })
            .AddStorageBinding("bind-employees", "res-employees", "employees", storageLayerId: 5)
            .AddService("svc-odata", "odata-svc", protocols: [ServiceProtocols.OData], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-employees", "svc-odata", "res-employees", layerIndex: 5, storageBindingId: "bind-employees", publicationType: MetadataV2LayerType.ODataEntitySet)
            .BuildProvider();

    [UnitTheory]
    [InlineData("layers", "range", StatusCodes.Status500InternalServerError)]
    [InlineData("layer", "range", StatusCodes.Status500InternalServerError)]
    [InlineData("count", "range", StatusCodes.Status500InternalServerError)]
    [InlineData("layers", "argument", StatusCodes.Status400BadRequest)]
    public async Task ODataQueryHandler_MetadataGuardFails_IsAServerErrorUnlessTheArgumentIsTheCallers(
        string request, string failure, int expectedStatus)
    {
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns<MetadataV2GraphSnapshot>(
            _ => throw (failure == "range" ? new ArgumentOutOfRangeException(nameof(failure)) : new ArgumentException("unknown field")));
        var (handler, _, services) = CreateQueryHandlers(graphProvider, Substitute.For<IFeatureReader>(), Substitute.For<IFieldMaskSource>());
        using var disposableServices = services;
        var context = CreateHttpContext(services, "/odata/Layers", "");

        var result = request switch
        {
            "layers" => await handler.HandleGetLayersAsync(context),
            "layer" => await handler.HandleGetLayerAsync(context, layerId: 5),
            _ => await handler.HandleGetLayersCountAsync(context),
        };
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(expectedStatus);
    }

    private static (ODataQueryHandler QueryHandler, ODataStreamingQueryHandler StreamingHandler, ServiceProvider Services) CreateQueryHandlers(
        IMetadataV2GraphProvider graphProvider,
        IFeatureReader reader,
        IFieldMaskSource masks)
    {
        var postgisProvider = Substitute.For<IFeatureDataProvider>();
        postgisProvider.ProviderName.Returns(DataProviderNames.Postgis);
        postgisProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        postgisProvider.Reader.Returns(reader);
        var router = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new FeatureDataProviderRegistry([postgisProvider]));
        var providerResolver = new ODataFeatureProviderResolver(reader, Substitute.For<IFeatureWriter>(), router);

        var filterService = Substitute.For<IFilterExpressionService>();
        var adapter = new ODataQueryParameterAdapter(
            filterService,
            Options.Create(new ODataOptions()),
            NullLogger<ODataQueryParameterAdapter>.Instance);
        var queryProcessor = Substitute.For<IQueryProcessor>();
        queryProcessor.OptimizeQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(call => call.ArgAt<UnifiedQuery>(0));
        queryProcessor.ValidateQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(QueryValidationResult.Success());
        queryProcessor.ToFeatureQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(new FeatureQuery { Limit = 10 });

        var queryService = new ODataQueryService(filterService, adapter, queryProcessor);
        var searchService = new ODataSearchService(
            new ODataSearchDependencies(
                reader,
                Substitute.For<IRelationshipStore>(),
                Substitute.For<IStreamingFeatureStore>(),
                Substitute.For<IGeometryService>(),
                Substitute.For<ICrsRegistry>(),
                graphProvider,
                providerResolver,
                Options.Create(new ODataOptions())),
            queryService);
        var querySearchService = new ODataQuerySearchService(queryService, searchService, Substitute.For<ICrsRegistry>());
        var validationService = new ODataValidationService(
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            Options.Create(new ODataOptions()));
        var deps = new ODataQueryDependencies(
            reader,
            Substitute.For<IGeometryService>(),
            Substitute.For<ICrsRegistry>(),
            validationService,
            querySearchService,
            Substitute.For<IResponseCache>(),
            new ETagService(),
            Options.Create(new CacheOptions { Enabled = false }),
            providerResolver);

        var queryHandler = new ODataQueryHandler(deps, NullLogger<ODataQueryHandler>.Instance);
        var streamingHandler = new ODataStreamingQueryHandler(
            deps,
            Substitute.For<IStreamingFeatureStore>(),
            NullLogger<ODataStreamingQueryHandler>.Instance);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(masks);
        services.AddSingleton(Options.Create(new LimitsOptions()));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(queryHandler);
        var sp = services.BuildServiceProvider();

        return (queryHandler, streamingHandler, sp);
    }

    private static (ODataSearchService SearchService, ServiceProvider Services) CreateSearchService(
        IMetadataV2GraphProvider graphProvider,
        IFeatureReader reader,
        IRelationshipStore relationshipStore,
        IFieldMaskSource masks)
    {
        var postgisProvider = Substitute.For<IFeatureDataProvider>();
        postgisProvider.ProviderName.Returns(DataProviderNames.Postgis);
        postgisProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        postgisProvider.Reader.Returns(reader);
        var router = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new FeatureDataProviderRegistry([postgisProvider]));
        var providerResolver = new ODataFeatureProviderResolver(reader, Substitute.For<IFeatureWriter>(), router);

        var filterService = Substitute.For<IFilterExpressionService>();
        var adapter = new ODataQueryParameterAdapter(
            filterService,
            Options.Create(new ODataOptions()),
            NullLogger<ODataQueryParameterAdapter>.Instance);
        var queryProcessor = Substitute.For<IQueryProcessor>();
        queryProcessor.OptimizeQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(call => call.ArgAt<UnifiedQuery>(0));
        queryProcessor.ValidateQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(QueryValidationResult.Success());
        queryProcessor.ToFeatureQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>())
            .Returns(new FeatureQuery { Limit = 10 });

        var queryService = new ODataQueryService(filterService, adapter, queryProcessor);
        var searchService = new ODataSearchService(
            new ODataSearchDependencies(
                reader,
                relationshipStore,
                Substitute.For<IStreamingFeatureStore>(),
                Substitute.For<IGeometryService>(),
                Substitute.For<ICrsRegistry>(),
                graphProvider,
                providerResolver,
                Options.Create(new ODataOptions())),
            queryService);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(masks);
        var sp = services.BuildServiceProvider();

        return (searchService, sp);
    }

    private static DefaultHttpContext CreateHttpContext(IServiceProvider sp, string path, string query)
    {
        var ctx = new DefaultHttpContext { RequestServices = sp };
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("example.test");
        ctx.Request.Method = HttpMethods.Get;
        ctx.Request.Path = path;
        ctx.Request.QueryString = string.IsNullOrEmpty(query) ? QueryString.Empty : new QueryString(query);
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }

    private sealed class RecordingOutputCacheStore : IOutputCacheStore
    {
        public List<string> EvictedTags { get; } = [];

        public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
        {
            EvictedTags.Add(tag);
            return ValueTask.CompletedTask;
        }

        public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
            => ValueTask.FromResult<byte[]?>(null);

        public ValueTask SetAsync(string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken)
            => ValueTask.CompletedTask;
    }
}
