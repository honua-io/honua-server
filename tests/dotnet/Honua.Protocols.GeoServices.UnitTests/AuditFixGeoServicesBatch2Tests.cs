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
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.GeometryService.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Crs;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Portal.Domain;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Tiles;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Tiles;
using Honua.Infrastructure.Validation;
using Honua.Protocols.GeoServices.GeometryService.Services;
using Honua.Protocols.GeoServices.ImageServer;
using Honua.Protocols.GeoServices.ImageServer.Handlers;
using Honua.Protocols.GeoServices.ImageServer.Models;
using Honua.Protocols.GeoServices.ImageServer.Services;
using Honua.Protocols.GeoServices.Sharing;
using Honua.Protocols.GeoServices.VersionManagementServer;
using Honua.Server.Tests.Features.Protocols.GeoServices.ImageServer;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

// Regression tests for GeoServices Batch 2 audit fixes
// (GEO-06, GADV-01, GADV-03, GADV-04, GADV-06, GADV-07, GADV-08, GADV-09, GADV-10, GADV-11, GADV-12, GADV-13, GADV-14).
public sealed class AuditFixGeoServicesBatch2Tests
{
    private static ILicenseEntitlementService CreateAllEntitledLicenseService()
    {
        var licenseService = Substitute.For<ILicenseEntitlementService>();
        licenseService.CheckEntitlement(Arg.Any<string>())
            .Returns(call => new LicenseEntitlementDecision(
                call.Arg<string>(),
                IsActive: true,
                HonuaEdition.Enterprise,
                LicenseValidationState.Valid,
                RequiredEdition: null,
                UpgradeMessage: string.Empty));
        return licenseService;
    }

    [UnitTest]
    public async Task ImageServerExportTiles_EstimateAsync_ReportsTrueTotalTileCountWhenClamped_GEO06()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.GetPrimaryRasterInfoAsync(1, Arg.Any<CancellationToken>())
            .Returns(ImageServerTestFixtures.CreateWorldRgbRasterInfo());
        rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns([ImageServerTestFixtures.CreateWorldRgbRasterInfo()]);

        var handler = new ImageServerExportTilesHandler(
            graphProvider,
            rasterStore,
            NullLogger<ImageServerExportTilesHandler>.Instance);

        var ctx = ImageServerTestFixtures.CreateContext("/rest/services/image-svc-1/ImageServer/estimateExportTilesSize", services =>
        {
            services.AddValidationServices();
            services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
            services.AddSingleton(Options.Create(new LimitsOptions()));
        });
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity([], "test"));

        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["f"] = "json",
            ["format"] = "png",
            ["levels"] = "4",
            ["maxTiles"] = "10"
        };

        var result = await handler.EstimateAsync(ctx, 1, values, CancellationToken.None);
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        doc.RootElement.GetProperty("tileCount").GetInt64().Should().Be(256L);
        doc.RootElement.GetProperty("exceededTransferLimit").GetBoolean().Should().BeTrue();
    }

    [UnitTest]
    public async Task VersionManagementServer_HandleInspectConflicts_ScopesToServiceAndCallerAcl_GADV01()
    {
        var graph = InspectConflictsGraph();
        var publicSvc = graph.Services.Single(service => service.Metadata.Id == "svc-pub");
        var graphProvider = new TestMetadataV2GraphProvider(graph);
        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async("public-map", ServiceProtocols.FeatureServer, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(publicSvc));

        var versionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var version = new GdbVersion
        {
            VersionId = versionId,
            VersionName = "public.v1",
            Owner = "alice",
            Access = VersionAccess.Public,
            State = VersionState.Active,
            CommonAncestorGeneration = 1,
            BranchGeneration = 2,
            CreatedAt = now,
            ModifiedAt = now
        };
        var versionManager = Substitute.For<IVersionManager>();
        versionManager.SupportsVersioning.Returns(true);
        versionManager.ListAsync(Arg.Any<CancellationToken>()).Returns([version]);
        versionManager.GetPendingConflictsAsync(versionId, Arg.Any<IReadOnlyCollection<int>?>(), Arg.Any<CancellationToken>())
            .Returns(call => new[]
            {
                new VersionReconcileConflict(
                    LayerId: 1,
                    ObjectId: 10,
                    ConflictType: ReplicaConflictType.Attribute,
                    DefaultAttributesJson: """{"title":"ok","hidden_note":"TOP-SECRET-HIDDEN"}""",
                    VersionAttributesJson: """{"title":"mod","hidden_note":"MOD-HIDDEN"}"""),
                new VersionReconcileConflict(
                    LayerId: 2,
                    ObjectId: 42,
                    ConflictType: ReplicaConflictType.Attribute,
                    DefaultAttributesJson: """{"classified":"SECRET-PAYLOAD"}""",
                    VersionAttributesJson: """{"classified":"MODIFIED"}"""),
                new VersionReconcileConflict(
                    LayerId: 3,
                    ObjectId: 43,
                    ConflictType: ReplicaConflictType.Attribute,
                    DefaultAttributesJson: """{"plan":"DRAFT-PAYLOAD"}""",
                    VersionAttributesJson: """{"plan":"DRAFT-EDIT"}""")
            }.Where(conflict => call.Arg<IReadOnlyCollection<int>?>()!.Contains(conflict.LayerId)).ToArray());

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton(CreateAllEntitledLicenseService());
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        var ctx = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        ctx.Request.Path = $"/rest/services/public-map/VersionManagementServer/versions/{versionId}/inspectConflicts";
        ctx.Response.Body = new MemoryStream();

        var method = typeof(VersionManagementServerEndpoints).GetMethod(
            "HandleInspectConflicts",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var result = await (Task<IResult>)method!.Invoke(null, ["public-map", versionId.ToString(), ctx, resourceValidator, versionManager, CancellationToken.None])!;
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        var body = Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());

        body.Should().NotContain("SECRET-PAYLOAD");
        body.Should().NotContain("DRAFT-", "a draft layer is not served");
        body.Should().NotContain("TOP-SECRET-HIDDEN");
        body.Should().NotContain("MOD-HIDDEN");
        body.Should().Contain("\"layerId\":1");
    }

    // Two services over three layers: a public one, one only the clearance role may read, and a draft one.
    private static MetadataV2Graph InspectConflictsGraph()
    {
        var publicSvc = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-pub", Name = "public-map" },
            Protocols = [ServiceProtocols.FeatureServer],
            PublicationIds = ["pub-1", "pub-3"],
            AccessPolicy = new AccessPolicy { AllowAnonymous = true }
        };
        var secretSvc = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-sec", Name = "secret-svc" },
            Protocols = [ServiceProtocols.FeatureServer],
            PublicationIds = ["pub-2"],
            AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["clearance"] }
        };
        var graph = new MetadataV2Graph
        {
            Resources = InspectConflictsResources(),
            StorageBindings =
            [
                new MetadataV2StorageBinding { Metadata = new MetadataV2ObjectMetadata { Id = "b1", Name = "b1" }, ResourceId = "res-pub", StorageLayerId = 1 },
                new MetadataV2StorageBinding { Metadata = new MetadataV2ObjectMetadata { Id = "b2", Name = "b2" }, ResourceId = "res-sec", StorageLayerId = 2 },
                new MetadataV2StorageBinding { Metadata = new MetadataV2ObjectMetadata { Id = "b3", Name = "b3" }, ResourceId = "res-draft", StorageLayerId = 3 }
            ],
            Services = [publicSvc, secretSvc],
            Publications =
            [
                new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "public_layer" }, ServiceId = "svc-pub", ResourceId = "res-pub", LayerIndex = 0, StorageBindingId = "b1" },
                new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub-2", Name = "secret_layer" }, ServiceId = "svc-sec", ResourceId = "res-sec", LayerIndex = 0, StorageBindingId = "b2" },
                new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub-3", Name = "draft_layer" }, ServiceId = "svc-pub", ResourceId = "res-draft", LayerIndex = 1, StorageBindingId = "b3" }
            ]
        };

        return graph;
    }

    private static MetadataV2Object[] InspectConflictsResources()
    {
        var publicRes = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-pub", Name = "public_layer" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "title", Type = MetadataV2FieldType.String },
                new MetadataV2Field { Name = "hidden_note", Type = MetadataV2FieldType.String, Hidden = true }
            ]
        };
        var secretRes = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-sec", Name = "secret_layer" },
            AccessPolicy = new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["clearance"] }
        };
        var draftRes = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-draft", Name = "draft_layer" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Draft }
        };

        return [publicRes, secretRes, draftRes];
    }

    [UnitTest]
    public async Task VersionManagementServer_HandleResolveConflicts_CatchesVersionLockedAs409_GADV03()
    {
        var (svc, graphProvider) = CreateEditableServiceAndGraph("edit-svc");
        var resourceValidator = Substitute.For<IResourceValidator>();
        resourceValidator.ValidateServiceV2Async("edit-svc", ServiceProtocols.FeatureServer, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(svc));

        var versionId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var version = new GdbVersion
        {
            VersionId = versionId,
            VersionName = "alice.v1",
            Owner = "alice",
            Access = VersionAccess.Public,
            State = VersionState.Active,
            CommonAncestorGeneration = 1,
            BranchGeneration = 2,
            CreatedAt = now,
            ModifiedAt = now
        };
        var versionManager = Substitute.For<IVersionManager>();
        versionManager.SupportsVersioning.Returns(true);
        versionManager.ListAsync(Arg.Any<CancellationToken>()).Returns([version]);
        versionManager.ResolveConflictsAsync(versionId, Arg.Any<IReadOnlyList<VersionConflictResolution>>(), Arg.Any<CancellationToken>())
            .Returns<VersionConflictResolutionResult>(_ => throw new VersionLockedException(versionId));

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton(resourceValidator);
        services.AddSingleton(CreateAllEntitledLicenseService());
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(Options.Create(new RbacOptions()));

        var ctx = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        ctx.Request.Method = "POST";
        ctx.Request.Path = $"/rest/services/edit-svc/VersionManagementServer/versions/{versionId}/resolveConflicts";
        ctx.Request.ContentType = "application/x-www-form-urlencoded";
        var formPayload = "resolutions=%5B%7B%22layerId%22%3A1%2C%22objectId%22%3A10%2C%22choice%22%3A%22takeVersion%22%7D%5D";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(formPayload));
        ctx.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "alice"), new Claim(ClaimTypes.Role, "admin")], "test"));
        ctx.Response.Body = new MemoryStream();

        var method = typeof(VersionManagementServerEndpoints).GetMethod(
            "HandleResolveConflicts",
            BindingFlags.Static | BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var result = await (Task<IResult>)method!.Invoke(null, ["edit-svc", versionId.ToString(), ctx, versionManager, CancellationToken.None])!;
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        var body = Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());
        using var doc = JsonDocument.Parse(body);
        var is409 = ctx.Response.StatusCode == 409
            || (doc.RootElement.TryGetProperty("error", out var err) && err.GetProperty("code").GetInt32() == 409);
        is409.Should().BeTrue($"VersionLockedException must map to 409 Conflict, got status={ctx.Response.StatusCode}, body={body}");
    }

    [UnitTest]
    public void SharingCommunityEndpoints_OidcOwnerWithDistinctPreferredUsername_CanSeeOwnPrivateGroup_GADV04()
    {
        var now = DateTimeOffset.UtcNow;
        var group = new PortalGroupRecord(
            Id: "grp-1",
            Title: "Private Group",
            Description: null,
            Owner: "auth0|12345",
            Access: PortalGroupAccess.Private,
            Tags: [],
            Members: ["auth0|12345"],
            Created: now,
            Modified: now);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, "auth0|12345"),
                new Claim("preferred_username", "alice")
            ],
            "oidc"));

        var canSeeGroup = typeof(SharingCommunityEndpoints).GetMethod("CanSeeGroup", BindingFlags.Static | BindingFlags.NonPublic);
        var canSeeMembers = typeof(SharingCommunityEndpoints).GetMethod("CanSeeMembers", BindingFlags.Static | BindingFlags.NonPublic);
        canSeeGroup.Should().NotBeNull();
        canSeeMembers.Should().NotBeNull();

        ((bool)canSeeGroup!.Invoke(null, [group, principal])!).Should().BeTrue();
        ((bool)canSeeMembers!.Invoke(null, [group, principal])!).Should().BeTrue();
    }

    [UnitTest]
    public async Task GeometryService_PlanarAreasAndLengthsAndBufferAndTrimExtend_GuardOverflowAndShortReach_GADV06_07_08()
    {
        var opService = Substitute.For<IGeometryOperationService>();
        var converter = Substitute.For<IGeometryConverter>();
        converter.ConvertGeoServicesJsonToWkb(Arg.Any<string>())
            .Returns(call => ConvertTestGeoServicesJsonToWkb(call.Arg<string>()));
        var crsDetection = Substitute.For<ICrsDetectionService>();
        var crsRegistry = Substitute.For<ICrsRegistry>();
        crsRegistry.IsSridSupportedAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(true);
        crsRegistry.ResolveBySridAsync(3857, Arg.Any<CancellationToken>())
            .Returns(new CrsDefinition("EPSG:3857", 3857, AxisOrder.EastNorth, false));
        var srResolver = new SpatialReferenceResolver(crsDetection, crsRegistry);
        var handler = new GeometryServiceHandler(opService, converter, srResolver, NullLogger<GeometryServiceHandler>.Instance);

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(Options.Create(new LimitsOptions()));
        var sp = services.BuildServiceProvider();

        // GADV-06A: extreme planar polygon NaN must return 400 (not 500 ArithmeticException)
        var areaCtx = new DefaultHttpContext { RequestServices = sp };
        areaCtx.Request.Method = "GET";
        areaCtx.Request.Path = "/rest/services/Utilities/Geometry/GeometryServer/areasAndLengths";
        areaCtx.Request.QueryString = new QueryString(
            "?polygons=" + Uri.EscapeDataString("""[{"rings":[[[0,0],[1e155,0],[1e155,1e155],[0,1e155],[0,0]]]}]""") +
            "&sr=3857&calculationType=planar&f=json");
        areaCtx.Response.Body = new MemoryStream();
        var areaResult = await handler.HandleAreaAsync(areaCtx, CancellationToken.None);
        await areaResult.ExecuteAsync(areaCtx);
        areaCtx.Response.Body.Position = 0;
        using (var doc = await JsonDocument.ParseAsync(areaCtx.Response.Body))
        {
            var is400 = areaCtx.Response.StatusCode == 400
                || (doc.RootElement.TryGetProperty("error", out var err) && err.GetProperty("code").GetInt32() == 400);
            is400.Should().BeTrue("extreme planar polygon overflow must return 400");
        }

        // GADV-06B: extreme planar length +Infinity must return 400 instead of throwing STJ ArgumentException
        var lenCtx = new DefaultHttpContext { RequestServices = sp };
        lenCtx.Request.Method = "GET";
        lenCtx.Request.Path = "/rest/services/Utilities/Geometry/GeometryServer/lengths";
        lenCtx.Request.QueryString = new QueryString(
            "?polylines=" + Uri.EscapeDataString("""[{"paths":[[[-1e308,0],[1e308,0]]]}]""") +
            "&sr=3857&calculationType=planar&f=json");
        lenCtx.Response.Body = new MemoryStream();
        var lenResult = await handler.HandleLengthAsync(lenCtx, CancellationToken.None);
        await lenResult.ExecuteAsync(lenCtx);
        lenCtx.Response.Body.Position = 0;
        using (var doc = await JsonDocument.ParseAsync(lenCtx.Response.Body))
        {
            var is400 = lenCtx.Response.StatusCode == 400
                || (doc.RootElement.TryGetProperty("error", out var err) && err.GetProperty("code").GetInt32() == 400);
            is400.Should().BeTrue("extreme planar length overflow must return 400");
        }

        // GADV-07: buffer distance unit conversion overflow must return 400 without calling BufferAsync(Infinity)
        opService.ProjectToBufferPlaneAsync(Arg.Any<byte[]>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => new BufferPlane(call.ArgAt<byte[]>(0), 1.0));
        var bufCtx = new DefaultHttpContext { RequestServices = sp };
        bufCtx.Request.Method = "GET";
        bufCtx.Request.Path = "/rest/services/Utilities/Geometry/GeometryServer/buffer";
        bufCtx.Request.QueryString = new QueryString(
            "?geometries=" + Uri.EscapeDataString("""{"geometryType":"esriGeometryPoint","geometries":[{"x":0,"y":0}]}""") +
            "&inSR=3857&distances=1e308&unit=9036&f=json");
        bufCtx.Response.Body = new MemoryStream();
        var bufResult = await handler.HandleBufferAsync(bufCtx, CancellationToken.None);
        await GeoServicesErrorAssertions.AssertGeoServicesErrorAsync(bufCtx, bufResult, StatusCodes.Status400BadRequest);
        await opService.DidNotReceive().BufferAsync(Arg.Any<byte[]>(), Arg.Any<int>(), double.PositiveInfinity, Arg.Any<bool>(), Arg.Any<CancellationToken>());

        // GADV-08A & 08B: trimExtend reaches separated trim line and handles extreme coords without NaN crash
        var factory = new GeometryFactory();
        var separatedLine = factory.CreateLineString([new Coordinate(0, 0), new Coordinate(1, 0)]);
        var trimLine = factory.CreateLineString([new Coordinate(10, -5), new Coordinate(10, 5)]);
        var extended = GeometryServiceHandler.TrimOrExtend(separatedLine, trimLine);
        extended.Coordinates[^1].X.Should().BeApproximately(10.0, 1e-9);

        var extremeLine = factory.CreateLineString([new Coordinate(-1e160, 0), new Coordinate(1e160, 0)]);
        var extremeTrim = factory.CreateLineString([new Coordinate(2e160, -1e160), new Coordinate(2e160, 1e160)]);
        var act = () => GeometryServiceHandler.TrimOrExtend(extremeLine, extremeTrim);
        act.Should().NotThrow();
    }

    [UnitTest]
    public async Task ImageServer_MeasureAndIdentify_RejectNonFiniteCoordinatesWith400_GADV09()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.GetPrimaryRasterInfoAsync(1, Arg.Any<CancellationToken>())
            .Returns(ImageServerTestFixtures.CreateSmallRasterInfo(1));

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray<string>.Empty);

        var measureHandler = new ImageServerMeasureHandler(rasterStore, NullLogger<ImageServerMeasureHandler>.Instance);
        var mCtx = ImageServerTestFixtures.CreateContext("/rest/services/image-svc-1/ImageServer/measure", services =>
        {
            services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
            services.AddSingleton(maskSource);
        });
        var mValues = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["fromGeometry"] = "NaN,NaN",
            ["measureOperation"] = "point"
        };
        var mResult = await measureHandler.MeasureAsync(mCtx, 1, mValues, CancellationToken.None);
        await mResult.ExecuteAsync(mCtx);
        mCtx.Response.Body.Position = 0;
        using (var mDoc = await JsonDocument.ParseAsync(mCtx.Response.Body))
        {
            var is400 = mCtx.Response.StatusCode == 400
                || (mDoc.RootElement.TryGetProperty("error", out var err) && err.GetProperty("code").GetInt32() == 400);
            is400.Should().BeTrue("measure must reject NaN coordinates with 400");
        }

        var zarrReader = Substitute.For<IZarrPointSliceReader>();
        var identifyHandler = new ImageServerIdentifyHandler(graphProvider, rasterStore, zarrReader, NullLogger<ImageServerIdentifyHandler>.Instance);
        var iCtx = ImageServerTestFixtures.CreateContext("/rest/services/image-svc-1/ImageServer/identify", services =>
        {
            services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
            services.AddSingleton(maskSource);
        });
        var iResult = await identifyHandler.IdentifyAsync(iCtx, 1, new IdentifyRequest { Geometry = "NaN,Infinity" }, CancellationToken.None);
        await iResult.ExecuteAsync(iCtx);
        iCtx.Response.Body.Position = 0;
        using (var iDoc = await JsonDocument.ParseAsync(iCtx.Response.Body))
        {
            var is400 = iCtx.Response.StatusCode == 400
                || (iDoc.RootElement.TryGetProperty("error", out var err) && err.GetProperty("code").GetInt32() == 400);
            is400.Should().BeTrue("identify must reject NaN/Infinity coordinates with 400");
        }
    }

    [UnitTest]
    public async Task ImageServer_CalculateVolume_AuthorizesSecondaryDemLayer_GADV10()
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("res-img", "public-img", MetadataV2ObjectType.RasterDataset, accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-img", "res-img", "rasters:1", storageLayerId: 1)
            .AddService("svc-img", "public-img-svc", protocols: [ServiceProtocols.ImageServer], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-img", "svc-img", "res-img", layerIndex: 0, storageBindingId: "bind-img")
            .AddResource("res-dem", "restricted-dem", MetadataV2ObjectType.RasterDataset, accessPolicy: new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["dem-reader"] })
            .AddStorageBinding("bind-dem", "res-dem", "rasters:999", storageLayerId: 999)
            .AddService("svc-dem", "restricted-dem-svc", protocols: [ServiceProtocols.ImageServer], accessPolicy: new AccessPolicy { AllowAnonymous = false, AllowedRoles = ["dem-reader"] })
            .AddPublication("pub-dem", "svc-dem", "res-dem", layerIndex: 0, storageBindingId: "bind-dem")
            .BuildProvider();

        var rasterStore = Substitute.For<IRasterStore>();
        var primaryRaster = ImageServerTestFixtures.CreateSmallRasterInfo(1) with
        {
            Id = 10,
            Srid = 3857,
            SensorMetadata = new RasterSensorMetadata { RasterDataId = 10, DemSource = "999" }
        };
        rasterStore.GetPrimaryRasterInfoAsync(1, Arg.Any<CancellationToken>()).Returns(primaryRaster);
        rasterStore.GetSensorMetadataAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RasterSensorMetadata> { [10] = primaryRaster.SensorMetadata! });

        var handler = new ImageServerCalculateVolumeHandler(
            rasterStore,
            Options.Create(new ImageServerCalculateVolumeOptions()),
            NullLogger<ImageServerCalculateVolumeHandler>.Instance);

        var ctx = ImageServerTestFixtures.CreateContext("/rest/services/public-img-svc/ImageServer/calculateVolume", services =>
        {
            services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
            services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        });

        var values = new Dictionary<string, StringValues>(StringComparer.OrdinalIgnoreCase)
        {
            ["geometries"] = """[{"xmin":0,"ymin":0,"xmax":10,"ymax":10}]""",
            ["geometryType"] = "esriGeometryEnvelope",
            ["baseType"] = "0",
            ["constantZ"] = "0"
        };

        var result = await handler.CalculateVolumeAsync(ctx, 1, values, CancellationToken.None);
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        doc.RootElement.TryGetProperty("error", out var err).Should().BeTrue();
        err.GetProperty("code").GetInt32().Should().Be(499, "anonymous access to a protected secondary DEM layer must require a token (GeoServices 499)");
        await rasterStore.DidNotReceive().ReadClippedBandVectorsAsync(
            999, Arg.Any<long[]>(), Arg.Any<RasterMergeStrategy>(), Arg.Any<byte[]>(), Arg.Any<int?>(), Arg.Any<int[]?>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public void ImageServer_RasterFunctionPlannerAndStatisticsHistograms_GuardIntMaxInfinityAndTerrain_GADV11()
    {
        var hillshadeDoc = JsonSerializer.Deserialize(
            """{"rasterFunction":"Hillshade","rasterFunctionArguments":{"BandId":2147483647}}""",
            ImageServerJsonContext.Default.RasterFunctionDocument)!;
        var hillshadeMap = ImageServerRasterFunctionPlanner.MapRenderingRule(hillshadeDoc);
        hillshadeMap.Supported.Should().BeFalse("BandId=int.MaxValue must not wrap around to int.MinValue");

        var bandArithDoc = JsonSerializer.Deserialize(
            """{"rasterFunction":"BandArithmetic","rasterFunctionArguments":{"Method":1,"BandIndexes":"2147483648 1"}}""",
            ImageServerJsonContext.Default.RasterFunctionDocument)!;
        var bandArithMap = ImageServerRasterFunctionPlanner.MapRenderingRule(bandArithDoc);
        bandArithMap.Supported.Should().BeFalse("a band number past int.MaxValue must be rejected");

        var stretchDoc = JsonSerializer.Deserialize(
            """{"rasterFunction":"Stretch","rasterFunctionArguments":{"StretchType":3,"NumberOfStandardDeviations":"Infinity"}}""",
            ImageServerJsonContext.Default.RasterFunctionDocument)!;
        var stretchMap = ImageServerRasterFunctionPlanner.MapRenderingRule(stretchDoc);
        stretchMap.Supported.Should().BeFalse("Non-finite NumberOfStandardDeviations must be rejected");

        var tryMap = typeof(ImageServerStatisticsHistogramsHandler).GetMethod(
            "TryMapRenderingRule",
            BindingFlags.Static | BindingFlags.NonPublic);
        tryMap.Should().NotBeNull();
        object?[] args = ["""{"rasterFunction":"Hillshade"}""", null, null, false];
        var ok = (bool)tryMap!.Invoke(null, args)!;
        ok.Should().BeFalse("Terrain rule must not be silently dropped by computeStatisticsHistograms");
        ((bool)args[3]!).Should().BeTrue("Terrain rule in computeStatisticsHistograms must report 501 Not Implemented");
    }

    [UnitTest]
    public void ImageServer_GeometryHelpersAndComputePixelLocation_RejectOverflowNonFinite_GADV12()
    {
        var ok = ImageServerGeometryHelpers.TryGetSamplePoints(
            """{"paths":[[[-1e308,0],[1e308,0]]]}""",
            sampleDistance: 1000.0,
            maxPointCount: 10,
            out var pts,
            out var error);
        ok.Should().BeFalse("overflowing polyline sample distance interpolation must not emit NaN sample points");
        error.Should().NotBeNullOrWhiteSpace();
        pts.Should().BeEmpty();

        var tryMapToPixel = typeof(ImageServerCoordinateMetadataHandler).GetMethod(
            "TryMapToPixel",
            BindingFlags.Static | BindingFlags.NonPublic);
        tryMapToPixel.Should().NotBeNull();
        var raster = ImageServerTestFixtures.CreateSmallRasterInfo(1) with
        {
            GeoTransform = [0.0, 1e-6, 0.0, 0.0, 0.0, -1e-6]
        };
        object?[] mapArgs = [raster, 1e308, 0.0, 0.0, 0.0];
        var mapped = (bool)tryMapToPixel!.Invoke(null, mapArgs)!;
        mapped.Should().BeFalse("TryMapToPixel must reject coordinates that overflow to Infinity");
    }

    [UnitTest]
    public async Task ImageServerRasterItemHandler_GetImageSupportData_MasksNameWhenFieldMasked_GADV13()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        var raster = ImageServerTestFixtures.CreateSmallRasterInfo(1) with { Name = "CONFIDENTIAL-SCENE-NAME" };
        rasterStore.GetRasterInfoAsync(1, 100, Arg.Any<CancellationToken>()).Returns(raster);
        rasterStore.GetSensorMetadataAsync(Arg.Any<IReadOnlyCollection<long>>(), Arg.Any<CancellationToken>())
            .Returns(new Dictionary<long, RasterSensorMetadata>
            {
                [100] = new RasterSensorMetadata { RasterDataId = 100, SensorName = "Landsat-9" }
            });

        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("Name"));

        var handler = new ImageServerRasterItemHandler(rasterStore, NullLogger<ImageServerRasterItemHandler>.Instance);
        var ctx = ImageServerTestFixtures.CreateContext("/rest/services/image-svc-1/ImageServer/100/imageSupportData", services =>
        {
            services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
            services.AddSingleton(maskSource);
        });

        var result = await handler.GetImageSupportDataAsync(ctx, 1, 100, CancellationToken.None);
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        var body = Encoding.UTF8.GetString(((MemoryStream)ctx.Response.Body).ToArray());

        body.Should().NotContain("CONFIDENTIAL-SCENE-NAME");
        body.Should().Contain("Landsat-9");
    }

    [UnitTest]
    public async Task ImageServerTileHandler_GetGridImageTileAsync_EnforcesRasterAdmissionPolicy_GADV14()
    {
        var graphProvider = ImageServerTestFixtures.BuildGraphWithLayer(1);
        var rasterStore = Substitute.For<IRasterStore>();
        rasterStore.QueryRastersAsync(1, Arg.Any<RasterSelectionQuery>(), Arg.Any<CancellationToken>())
            .Returns([ImageServerTestFixtures.CreateWorldRgbRasterInfo()]);

        using var deniedDecision = new RasterAdmissionDecision
        {
            Outcome = RasterAdmissionOutcome.ConcurrencyLimited,
            StatusCode = 429,
            Surface = RasterSurface.ImageServer,
            Operation = "tile",
            Reason = "Raster capacity exceeded",
            RetryAfterSeconds = 5
        };
        var admissionPolicy = Substitute.For<IRasterAdmissionPolicy>();
        admissionPolicy.Admit(Arg.Any<RasterWorkEstimate>()).Returns(deniedDecision);

        var handler = new ImageServerTileHandler(
            graphProvider,
            rasterStore,
            NullLogger<ImageServerTileHandler>.Instance);

        var ctx = ImageServerTestFixtures.CreateContext("/rest/services/image-svc-1/ImageServer/tile/WorldCRS84Quad/0/0/0", services =>
        {
            services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
            services.AddSingleton(admissionPolicy);
        });

        var grid = new GridGeometry
        {
            Id = "WorldCRS84Quad",
            Srid = 4326,
            IsGeographic = true,
            TopLeftX = -180,
            TopLeftY = 90,
            TileWidth = 256,
            TileHeight = 256,
            Levels = [new GridLevel(0, 279541132.0143589, 180.0 / 256.0, 2, 1)]
        };

        var result = await handler.GetGridImageTileAsync(ctx, 1, grid, 0, 0, 0, "png", cancellationToken: CancellationToken.None);
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        var is429Or503 = ctx.Response.StatusCode is 429 or 503
            || (doc.RootElement.TryGetProperty("error", out var err) && err.GetProperty("code").GetInt32() is 429 or 503);
        is429Or503.Should().BeTrue("grid image tile must enforce IRasterAdmissionPolicy and reject with 429/503");
        admissionPolicy.Received(1).Admit(Arg.Any<RasterWorkEstimate>());
        await rasterStore.DidNotReceiveWithAnyArgs().GetImageTileAsync(default, default, default(RasterTileWindow), default, default);
    }

    private static byte[] ConvertTestGeoServicesJsonToWkb(string geometryJson)
    {
        var writer = new WKBWriter();
        using var doc = JsonDocument.Parse(geometryJson);
        var root = doc.RootElement;
        var factory = new GeometryFactory();
        if (root.TryGetProperty("x", out var x) && root.TryGetProperty("y", out var y))
        {
            return writer.Write(factory.CreatePoint(new Coordinate(x.GetDouble(), y.GetDouble())));
        }

        if (root.TryGetProperty("rings", out var rings))
        {
            var ring = rings[0].EnumerateArray().Select(p => new Coordinate(p[0].GetDouble(), p[1].GetDouble())).ToArray();
            return writer.Write(factory.CreatePolygon(ring));
        }

        if (root.TryGetProperty("paths", out var paths))
        {
            var path = paths[0].EnumerateArray().Select(p => new Coordinate(p[0].GetDouble(), p[1].GetDouble())).ToArray();
            return writer.Write(factory.CreateLineString(path));
        }

        throw new ArgumentException("Unsupported test geometry");
    }

    private static (MetadataV2Service Service, TestMetadataV2GraphProvider GraphProvider) CreateEditableServiceAndGraph(
        string serviceName)
    {
        var res = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "edit-layer" },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true }
        };
        var svc = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = serviceName },
            Protocols = [ServiceProtocols.FeatureServer],
            PublicationIds = ["pub-1"],
            AccessPolicy = new AccessPolicy { AllowAnonymous = true }
        };
        var graphProvider = new TestMetadataV2GraphProvider(new MetadataV2Graph
        {
            Resources = [res],
            StorageBindings =
            [
                new MetadataV2StorageBinding { Metadata = new MetadataV2ObjectMetadata { Id = "b1", Name = "b1" }, ResourceId = "res-1", StorageLayerId = 1 }
            ],
            Services = [svc],
            Publications =
            [
                new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "edit_layer" }, ServiceId = "svc-1", ResourceId = "res-1", LayerIndex = 0, StorageBindingId = "b1" }
            ]
        });
        return (svc, graphProvider);
    }
}
