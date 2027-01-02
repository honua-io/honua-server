// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Query;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Core.Features.Styling.Domain;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Edr;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Models;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Api.Styles;
using Honua.Protocols.Ogc.Api.Tiles;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests;

// Regression tests for OGC API Batch 3 audit fixes (OGC-03, OGC-08, OGCX-01, OGCX-02, OGCX-05, OGCX-08).
public sealed class AuditFixOgcApiBatch3Tests
{
    [UnitTest]
    public async Task OgcFeaturesPatch_NullProperties_PreservesPublicIdHiddenAndMaskedFields_OGC03()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-items",
                "items",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "external_id", Type = MetadataV2FieldType.String, Nullable = false, Editable = true, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "title", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
                    new MetadataV2Field { Name = "internal_secret", Type = MetadataV2FieldType.String, Nullable = true, Editable = true, Hidden = true },
                    new MetadataV2Field { Name = "masked_note", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-items", "res-items", "items", storageLayerId: 7)
            .AddService("svc-ogc", "ogc-svc", protocols: [ServiceProtocols.OgcFeatures], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-items", "svc-ogc", "res-items", layerIndex: 7, serviceLocalId: "items", storageBindingId: "bind-items")
            .BuildProvider();

        var existingRow = Feature.Create(
            42,
            null,
            ImmutableDictionary<string, object?>.Empty
                .Add("external_id", "EXT-42")
                .Add("title", "Old Title")
                .Add("internal_secret", "KEEP-HIDDEN")
                .Add("masked_note", "KEEP-MASKED"));

        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [existingRow]));
        reader.GetAsync(7, 42, Arg.Any<CancellationToken>())
            .Returns(existingRow);

        var filterTranslator = Substitute.For<IFilterExpressionTranslator>();
        filterTranslator.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(new SqlFragment("attributes->>'external_id' = @p0", ["EXT-42"]));
        var queryProcessor = new QueryProcessor(filterTranslator, reader, NullLogger<QueryProcessor>.Instance, graphProvider);

        var writer = new CapturingFeatureWriter();

        var adapter = new OgcFeaturesEditParameterAdapter(NullLogger<OgcFeaturesEditParameterAdapter>.Instance);
        var geometry = new OgcFeaturesGeometryServices(
            Substitute.For<IGeometryService>(),
            Substitute.For<ICoordinateTransformService>(),
            Options.Create(new LimitsOptions()));
        var processor = new EditProcessor(NullLogger<EditProcessor>.Instance);
        var validator = new FeatureMutationValidator(Substitute.For<IGeometryValidator>());
        var events = new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>());
        var handler = new OgcFeaturesTransactionHandler(
            new OgcFeaturesEditDependencies(
                reader, writer, new WellKnownCrsRegistry(), geometry, adapter, processor,
                queryProcessor, new ETagService(), validator, events),
            NullLogger<OgcFeaturesTransactionHandler>.Instance);

        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("masked_note"));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValidationServices();
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(Options.Create(new RbacOptions()));
        services.AddSingleton(Options.Create(new LimitsOptions()));
        services.AddSingleton(masks);

        var ctx = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Role, "admin")], "test"))
        };
        ctx.Request.Method = "PATCH";
        ctx.Request.Path = "/ogc/features/collections/items/items/EXT-42";
        ctx.Request.ContentType = "application/merge-patch+json";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"properties":null}"""));
        ctx.Response.Body = new MemoryStream();

        var result = await handler.HandlePatchFeatureAsync("items", "EXT-42", null, ctx, CancellationToken.None);
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        var responseBody = Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());

        writer.LastBatch.Should().NotBeNull($"PATCH {{\"properties\":null}} must execute update, got status={ctx.Response.StatusCode} body={responseBody}");
        var updated = writer.LastBatch!.Value.Updates.Single();
        updated.ExplicitAttributeRemovals.Should().Contain("title", "visible editable properties must be cleared on properties:null")
            .And.NotContain(["external_id", "internal_secret", "masked_note"]);
        updated.PreservedAttributeNames.Should().Contain("masked_note", "policy-masked fields must not be wiped by properties:null");
        updated.PreserveOmittedMaskedAttributes.Should().BeTrue("the writer keeps the identifier and the hidden field from its own row");
        updated.Attributes.Should().BeEmpty();
    }

    [UnitTest]
    public async Task OgcFeaturesItemsAndAggregate_MaskFieldsBeforeValidatingQueryParameters_OGC08()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-masked",
                "masked_col",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "public_name", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "secret_tag", Type = MetadataV2FieldType.String, Nullable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-masked", "res-masked", "masked_col", storageLayerId: 12)
            .AddService("svc-ogc", "ogc-svc", protocols: [ServiceProtocols.OgcFeatures], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-masked", "svc-ogc", "res-masked", layerIndex: 12, storageBindingId: "bind-masked")
            .BuildProvider();

        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret_tag"));

        var reader = Substitute.For<IFeatureReader>();
        var queryValidator = Substitute.For<ICommonQueryValidator>();
        queryValidator.QueryLimits.Returns(new QueryLimits());
        var crsRegistry = new WellKnownCrsRegistry();
        var handler = new OgcFeaturesQueryHandler(
            new OgcFeaturesQueryDependencies(
                reader,
                Substitute.For<IStreamingFeatureStore>(),
                Substitute.For<IResourceValidator>(),
                queryValidator,
                crsRegistry,
                new OgcFilterProcessor(Substitute.For<IFilterExpressionService>(), crsRegistry, NullLogger<OgcFilterProcessor>.Instance),
                new OgcFeaturesGeometryServices(
                    Substitute.For<IGeometryService>(),
                    Substitute.For<ICoordinateTransformService>(),
                    Options.Create(new LimitsOptions())),
                Substitute.For<IQueryParameterAdapter<OgcFeaturesQueryParameters>>(),
                Substitute.For<IQueryProcessor>(),
                Substitute.For<IResponseCache>(),
                new ETagService(),
                Options.Create(new CacheOptions()),
                Options.Create(new OgcFeaturesOptions())),
            NullLogger<OgcFeaturesQueryHandler>.Instance);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddValidationServices();
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(Options.Create(new LimitsOptions()));
        services.AddSingleton(masks);
        var sp = services.BuildServiceProvider();

        // /items?secret_tag=classified must be rejected as unknown query parameter (400) before query execution
        var itemsCtx = new DefaultHttpContext { RequestServices = sp };
        itemsCtx.Request.Method = "GET";
        itemsCtx.Request.Path = "/ogc/features/collections/masked_col/items";
        itemsCtx.Request.QueryString = new QueryString("?secret_tag=classified");
        itemsCtx.Response.Body = new MemoryStream();
        var itemsResult = await handler.HandleGetItemsAsync(
            "masked_col", itemsCtx, null, null, null, null, null, null, null, null, null, null, CancellationToken.None);
        await itemsResult.ExecuteAsync(itemsCtx);
        itemsCtx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default, default);

        // /aggregate?secret_tag=classified must also be rejected with 400
        var aggCtx = new DefaultHttpContext { RequestServices = sp };
        aggCtx.Request.Method = "POST";
        aggCtx.Request.Path = "/ogc/features/collections/masked_col/aggregate";
        aggCtx.Request.QueryString = new QueryString("?secret_tag=classified");
        aggCtx.Request.ContentType = "application/json";
        aggCtx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes("""{"figures":{"c":{"kind":"count"}}}"""));
        aggCtx.Response.Body = new MemoryStream();
        var aggResult = await handler.HandleAggregateAsync("masked_col", aggCtx, CancellationToken.None);
        await aggResult.ExecuteAsync(aggCtx);
        aggCtx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task OgcStyles_MirroredLayerStyleId_EnforcesLayerPolicyAndTenantIsolation_OGCX01()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-private",
                "private_layer",
                accessPolicy: new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["gis-admin"] })
            .AddStorageBinding("bind-private", "res-private", "private_layer", storageLayerId: 7)
            .AddService("svc-maps", "maps", protocols: [ServiceProtocols.OgcApiMaps])
            .AddPublication("pub-private", "svc-maps", "res-private", layerIndex: 7, storageBindingId: "bind-private")
            .BuildProvider();
        var snapshot = await graphProvider.GetCurrentAsync();
        graphProvider.SetGraph(snapshot.Graph with
        {
            Resources = snapshot.Graph.Resources
                .Select(r => r with { Metadata = r.Metadata with { Tenant = "tenant-a" } })
                .ToArray()
        });

        var wrongRoleCtx = CreateMirroredStyleAuthContext("tenant-a", "viewer");
        var denied = await OgcStylesEndpoints.AuthorizeStyleAsync(wrongRoleCtx, "style-layer-7", graphProvider, CancellationToken.None);
        denied.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        var otherTenantCtx = CreateMirroredStyleAuthContext("tenant-b", "gis-admin");
        var hidden = await OgcStylesEndpoints.AuthorizeStyleAsync(otherTenantCtx, "style-layer-7", graphProvider, CancellationToken.None);
        hidden.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);

        var allowedCtx = CreateMirroredStyleAuthContext("tenant-a", "gis-admin");
        var allowed = await OgcStylesEndpoints.AuthorizeStyleAsync(allowedCtx, "style-layer-7", graphProvider, CancellationToken.None);
        allowed.Should().BeNull();
    }

    private static DefaultHttpContext CreateMirroredStyleAuthContext(string tenantId, string role)
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(tenantId);
        var services = new ServiceCollection()
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton(tenantContext)
            .AddSingleton(Options.Create(new TenantContextOptions
            {
                Enabled = true,
                TenantClaimTypes = ["tenant_id"]
            }))
            .BuildServiceProvider();

        return new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [
                    new Claim(ClaimTypes.Role, role),
                    new Claim("tenant_id", tenantId)
                ],
                "test"))
        };
    }

    [UnitTest]
    public async Task OgcStyles_AuthorizeStyleWriteAsync_ShadowedGlobalCatalogStyle_RequiresPlatformAdmin_OGCX02()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("res-streets", "streets", MetadataV2ObjectType.FeatureDataset)
            .AddStorageBinding("bind-streets", "res-streets", "streets", storageLayerId: 5)
            .AddService("svc-maps", "maps", protocols: [ServiceProtocols.OgcApiMaps])
            .AddPublication("pub-streets", "svc-maps", "res-streets", layerIndex: 5, storageBindingId: "bind-streets")
            .BuildProvider();
        var currentSnap = await graphProvider.GetCurrentAsync();
        graphProvider.SetGraph(currentSnap.Graph with
        {
            Resources = currentSnap.Graph.Resources
                .Select(r => r with { Metadata = r.Metadata with { Tenant = "tenant-a" } })
                .ToArray()
        });

        var styleCatalog = Substitute.For<IStyleCatalog>();
        styleCatalog.GetStyleAsync("streets", Arg.Any<CancellationToken>())
            .Returns(new StyleCatalogRecord
            {
                StyleId = "streets",
                Title = "Global Streets",
                MapLibreStyleJson = """{"version":8,"sources":{},"layers":[]}""",
                StyleVersion = 1,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            });

        var tenantOptions = Options.Create(new TenantContextOptions
        {
            Enabled = true,
            MultiTenantAdminRoles = ["platform-admin"]
        });

        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton(styleCatalog)
            .AddSingleton(tenantOptions)
            .BuildServiceProvider();

        var tenantAdminUser = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.Role, "admin"),
                new Claim("tenant_id", "tenant-a")
            ],
            "test"));

        // PUT /ogc/styles/streets: tenant has layer named "streets", but standalone catalog ALSO has "streets" -> must require platform-admin (403)
        var putCtx = new DefaultHttpContext { RequestServices = services, User = tenantAdminUser };
        putCtx.Request.Method = "PUT";
        var putDenied = await OgcStylesEndpoints.AuthorizeStyleWriteAsync(putCtx, "streets", CancellationToken.None);
        putDenied.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);

        // DELETE /ogc/styles/streets: always deletes from standalone catalog -> must require platform-admin (403)
        var delCtx = new DefaultHttpContext { RequestServices = services, User = tenantAdminUser };
        delCtx.Request.Method = "DELETE";
        var delDenied = await OgcStylesEndpoints.AuthorizeStyleWriteAsync(delCtx, "streets", CancellationToken.None);
        delDenied.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    [UnitTest]
    public async Task EdrHandler_GetCube_RejectsOutOfRangeCrs84BboxAndNonFiniteValues_OGCX05()
    {
        var rasterStore = Substitute.For<IRasterStore>();
        var raster = new RasterInfo
        {
            Id = 9001,
            LayerId = 42,
            Name = "dem",
            Width = 8,
            Height = 8,
            BandCount = 1,
            PixelType = "F32",
            Srid = 4326
        };
        rasterStore.GetPrimaryRasterInfoAsync(42, Arg.Any<CancellationToken>()).Returns(raster);
        rasterStore.IdentifyAsync(
                Arg.Any<int>(), Arg.Any<long>(), Arg.Any<double>(), Arg.Any<double>(),
                Arg.Any<int?>(), Arg.Any<RasterIdentifyRendering?>(), Arg.Any<CancellationToken>())
            .Returns(new PixelValueResult
            {
                X = 0,
                Y = 0,
                HasData = true,
                BandValues = new Dictionary<int, object?> { [1] = double.NaN }
            });

        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc", "coverages", protocols: [ServiceProtocols.OgcApiCoverages], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddResource("res-dem", "dem", MetadataV2ObjectType.RasterDataset, accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-dem", "res-dem", "dem", storageLayerId: 42)
            .AddPublication("pub-dem", "svc", "res-dem", layerIndex: 42, storageBindingId: "bind-dem")
            .BuildProvider();

        var handler = new EdrHandler(new EdrDependencies(graph, rasterStore, Substitute.For<ICoordinateTransformService>()));
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMetadataV2GraphProvider>(graph)
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();

        // Out-of-bounds CRS84 bbox must return 400 Bad Request
        var badBboxCtx = new DefaultHttpContext { RequestServices = services };
        badBboxCtx.Request.Method = "GET";
        badBboxCtx.Request.Path = "/edr/collections/dem/cube";
        badBboxCtx.Request.QueryString = new QueryString("?bbox=-1e308,-90,1e308,90");
        badBboxCtx.Response.Body = new MemoryStream();
        var badRes = await handler.GetCubeAsync(badBboxCtx, "dem", CancellationToken.None);
        await badRes.ExecuteAsync(badBboxCtx);
        badBboxCtx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        // Valid CRS84 bbox with NaN pixel values must serialize as JSON null instead of throwing
        var nanCtx = new DefaultHttpContext { RequestServices = services };
        nanCtx.Request.Method = "GET";
        nanCtx.Request.Path = "/edr/collections/dem/cube";
        nanCtx.Request.QueryString = new QueryString("?bbox=-10,-10,10,10&resolution-x=2");
        nanCtx.Response.Body = new MemoryStream();
        var nanRes = await handler.GetCubeAsync(nanCtx, "dem", CancellationToken.None);
        await nanRes.ExecuteAsync(nanCtx);
        nanCtx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        nanCtx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(nanCtx.Response.Body);
        doc.RootElement.GetProperty("type").GetString().Should().Be("Coverage");
    }

    [UnitTest]
    public async Task OgcTiles_ResolveDatasetLayersAsync_CapsCollectionsBeforeScanning_OGCX08()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-tiles", "tiles", protocols: [ServiceProtocols.OgcApiTiles], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .BuildProvider();

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IMetadataV2GraphProvider>(graph)
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();
        var ctx = new DefaultHttpContext { RequestServices = services };
        ctx.Response.Body = new MemoryStream();

        var collections = string.Join(",", Enumerable.Range(1, 25).Select(i => $"col-{i}"));
        var resolveMethod = typeof(TilesEndpoints).GetMethod("ResolveDatasetLayersAsync", BindingFlags.Static | BindingFlags.NonPublic);
        resolveMethod.Should().NotBeNull();

        var task = (Task)resolveMethod!.Invoke(null, [collections, graph, ctx, CancellationToken.None])!;
        await task;
        var resultProp = task.GetType().GetProperty("Result")!;
        var tuple = resultProp.GetValue(task)!;
        var errorField = tuple.GetType().GetField("Item2")!;
        var error = (IResult?)errorField.GetValue(tuple);
        error.Should().NotBeNull("requesting 25 collections must be rejected with 400 before per-collection scanning");
        await error!.ExecuteAsync(ctx);
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    private sealed class CapturingFeatureWriter : IFeatureWriter
    {
        public FeatureEditBatch? LastBatch { get; private set; }

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            LastBatch = editBatch;
            return Task.FromResult(FeatureEditResult.Success(
                0,
                editBatch.Updates.Length,
                0,
                updateResults: [.. editBatch.Updates.Select(static f => EditOperationResult.Success(f.Id))]));
        }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<IFeatureWriterTransaction> BeginTransactionAsync(System.Data.IsolationLevel isolationLevel = System.Data.IsolationLevel.ReadCommitted, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
