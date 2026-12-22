// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Geoprocessing;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Collaboration;
using Honua.Protocols.Ogc.Classic.Wcs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.Protocols.Ogc.Classic.Wps20;
using Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OgcClassic.UnitTests;

// Regression tests for OGC Classic Batch 4 audit fixes (OGC-04 WFS-T, OGCX-03, OGCX-04, OGCX-06, OGCX-07).
public sealed class AuditFixOgcClassicBatch4Tests
{
    [UnitTest]
    public async Task WfsTransaction_DeleteLockedFeature_EnforcesCollaborativeLock_OGC04()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-parcels", Name = "parcels" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
            ]
        };

        var existing = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "locked"));
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(1, 42, Arg.Any<CancellationToken>()).Returns(existing);

        var writer = Substitute.For<IFeatureWriter>();
        var handler = Wfs20HandlerTestFactory.Create(reader, writer);

        var lockService = new InMemoryFeatureLockService();
        var claim = await lockService.ClaimAsync(
            new FeatureRef("wfs-svc", 1, "42"),
            new LockHolder("alice", SessionId: "sess-alice"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite,
            CancellationToken.None);
        claim.IsSuccess.Should().BeTrue();

        var services = new ServiceCollection();
        services.AddLogging();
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
                Publication = new MetadataV2Layer { Metadata = resource.Metadata, ServiceId = "wfs-svc", ResourceId = resource.Metadata.Id, LayerIndex = 1 },
                ServiceName = "wfs-svc",
                Resource = resource,
                Operations = [new Wfs20EditOperation(FeatureEditOperation.Delete(42))],
                RequestGeometryChangedFlags = [false],
                RollbackOnFailure = true
            },
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse("WFS-T must reject deleting a feature locked by another user");
        result.WasRolledBack.Should().BeTrue();
        await writer.DidNotReceiveWithAnyArgs().ApplyEditsAsync(default, default, default);
    }

    [UnitTest]
    public async Task Wcs10_GetCoverage_RejectsDuplicateBandsAndEnforcesAdmission_OGCX03_And_DescribeCoverageCaps50_OGCX04()
    {
        var raster = new RasterInfo
        {
            Id = 100,
            LayerId = 1,
            Name = "dem",
            Width = 100,
            Height = 100,
            BandCount = 3,
            PixelType = "UInt8",
            Srid = 4326,
            Extent = new RasterExtent { XMin = 0, YMin = 0, XMax = 10, YMax = 10, Srid = 4326 }
        };

        var store = Substitute.For<IRasterStore>();
        store.GetPrimaryRasterInfoAsync(1, Arg.Any<CancellationToken>()).Returns(raster);

        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("res-1", "coverage_1", MetadataV2ObjectType.RasterDataset, accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-1", "res-1", "rasters:1", storageLayerId: 1)
            .AddService("svc-wcs", "wcs", protocols: [ServiceProtocols.Wcs], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-1", "svc-wcs", "res-1", layerIndex: 1, serviceLocalId: "coverage_1", storageBindingId: "bind-1")
            .BuildProvider();

        var admissionPolicy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 10
        });

        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.RequireTenantId(out Arg.Any<string?>(), out Arg.Any<string?>())
            .Returns(call => { call[0] = "default"; call[1] = null; return true; });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton<IRasterAdmissionPolicy>(admissionPolicy);
        services.AddSingleton(tenantContext);
        using var sp = services.BuildServiceProvider();

        var crs = Substitute.For<ICrsRegistry>();
#pragma warning disable CA2012
        crs.IsSridSupportedAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(true));
#pragma warning restore CA2012
        var backend = new Wcs20CoverageBackend(new Wcs20CoverageBackendDependencies
        {
            RasterStore = store,
            ZarrStore = Substitute.For<IZarrStore>(),
            ZarrRasterSliceReader = Substitute.For<IZarrRasterSliceReader>(),
            AdmissionPolicy = null
        });
        var handler = new Wcs20Handler(
            graph,
            backend,
            crs,
            NullLogger<Wcs20Handler>.Instance);

        var scope = Wcs20RouteScope.ForService("wcs");

        // OGCX-03A: duplicate BANDS=1,1,1,1 must be rejected with 400
        var dupCtx = CreateWcsContext(sp, "?SERVICE=WCS&REQUEST=GetCoverage&VERSION=1.0.0&COVERAGE=coverage_1&CRS=EPSG:4326&BBOX=0,0,4,4&WIDTH=2&HEIGHT=2&BANDS=1,1,1,1&FORMAT=image/png");
        var dupRes = await handler.HandleAsync(dupCtx, scope);
        await dupRes.ExecuteAsync(dupCtx);
        dupCtx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        // OGCX-03B: valid BANDS=1,2 exceeding MaxOutputCells (10) must be rejected with 413 ServiceExceptionReport without calling ExportImageAsync
        var admitCtx = CreateWcsContext(sp, "?SERVICE=WCS&REQUEST=GetCoverage&VERSION=1.0.0&COVERAGE=coverage_1&CRS=EPSG:4326&BBOX=0,0,4,4&WIDTH=4&HEIGHT=4&BANDS=1,2&FORMAT=image/png");
        var admitRes = await handler.HandleAsync(admitCtx, scope);
        await admitRes.ExecuteAsync(admitCtx);
        admitCtx.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        admitCtx.Response.Body.Position = 0;
        var admitBody = Encoding.UTF8.GetString(((MemoryStream)admitCtx.Response.Body).ToArray());
        admitBody.Should().Contain("ServiceExceptionReport");
        await store.DidNotReceiveWithAnyArgs().ExportImageAsync(default, default, default, default);

        // OGCX-04: WCS 1.0 DescribeCoverage with >50 COVERAGE tokens must return 400
        var tooMany = string.Join(",", Enumerable.Range(1, 55).Select(i => $"coverage_{i}"));
        var descCtx = CreateWcsContext(sp, $"?SERVICE=WCS&REQUEST=DescribeCoverage&VERSION=1.0.0&COVERAGE={tooMany}");
        var descRes = await handler.HandleAsync(descCtx, scope);
        await descRes.ExecuteAsync(descCtx);
        descCtx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task Wps20_ChunkedFormPostCap_ApprovalRequired403_AndJobKindIsolation_OGCX06_OGCX07()
    {
        var env = Substitute.For<IHostEnvironment>();
        env.EnvironmentName.Returns(Environments.Production);
        var wpsOptions = Substitute.For<IOptionsMonitor<Wps20Options>>();
        wpsOptions.CurrentValue.Returns(new Wps20Options());
        using var echo = new Wps20ConformanceEcho(wpsOptions, env);
        var catalog = new BuiltInProcessCatalog();
        var logger = NullLogger<Wps20Endpoint.Wps20EndpointLog>.Instance;

        await using var sp = new ServiceCollection().AddLogging().BuildServiceProvider();

        // OGCX-06A: Chunked form POST (ContentLength == null) exceeding 1 MB must return 413 PayloadTooLarge
        var bigFormPayload = Encoding.UTF8.GetBytes("service=WPS&version=2.0.0&request=GetCapabilities&pad=" + new string('a', 1_100_000));
        var formCtx = new DefaultHttpContext { RequestServices = sp };
        formCtx.Request.Method = HttpMethods.Post;
        formCtx.Request.ContentType = "application/x-www-form-urlencoded";
        formCtx.Request.ContentLength = null;
        formCtx.Request.Body = new MemoryStream(bigFormPayload);
        formCtx.Response.Body = new MemoryStream();

        var jobs = Substitute.For<IGeoprocessingJobService>();
        var formRes = await Wps20Endpoint.DispatchAsync(formCtx, catalog, jobs, echo, logger);
        await formRes.ExecuteAsync(formCtx);
        formCtx.Response.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);

        // OGCX-06B: GeoprocessingApprovalRequiredException must map to 403 AccessDenied OWS XML
        var approvalJobs = Substitute.For<IGeoprocessingJobService>();
        approvalJobs.GetJobAsync("job-approval", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns<Task<ExecutionJobRecord>>(_ => throw new GeoprocessingApprovalRequiredException("policy:require-approval", "Approval required."));
        var approvalCtx = new DefaultHttpContext { RequestServices = sp };
        approvalCtx.Request.Method = HttpMethods.Get;
        approvalCtx.Request.QueryString = new QueryString("?service=WPS&version=2.0.0&request=GetStatus&jobId=job-approval");
        approvalCtx.Response.Body = new MemoryStream();

        var approvalRes = await Wps20Endpoint.DispatchAsync(approvalCtx, catalog, approvalJobs, echo, logger);
        await approvalRes.ExecuteAsync(approvalCtx);
        approvalCtx.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        approvalCtx.Response.Body.Position = 0;
        var approvalXml = Encoding.UTF8.GetString(((MemoryStream)approvalCtx.Response.Body).ToArray());
        approvalXml.Should().Contain("exceptionCode=\"AccessDenied\"");

        // OGCX-07A: GetStatus and GetResult must reject non-Geoprocessing control-plane jobs with 404 NoSuchJob
        var now = DateTimeOffset.UtcNow;
        var nonGpJob = new ExecutionJobRecord
        {
            OperationId = "op-publish-1",
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.LayerPublish,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "test-backend",
                WorkloadName = "layer-publish"
            },
            Status = ExecutionJobStatus.Succeeded,
            CreatedAt = now,
            UpdatedAt = now
        };
        var isoJobs = Substitute.For<IGeoprocessingJobService>();
        isoJobs.GetJobAsync("op-publish-1", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(nonGpJob);

        var statusCtx = new DefaultHttpContext { RequestServices = sp };
        statusCtx.Request.Method = HttpMethods.Get;
        statusCtx.Request.QueryString = new QueryString("?service=WPS&version=2.0.0&request=GetStatus&jobId=op-publish-1");
        statusCtx.Response.Body = new MemoryStream();
        var statusRes = await Wps20Endpoint.DispatchAsync(statusCtx, catalog, isoJobs, echo, logger);
        await statusRes.ExecuteAsync(statusCtx);
        statusCtx.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);

        var resultCtx = new DefaultHttpContext { RequestServices = sp };
        resultCtx.Request.Method = HttpMethods.Get;
        resultCtx.Request.QueryString = new QueryString("?service=WPS&version=2.0.0&request=GetResult&jobId=op-publish-1");
        resultCtx.Response.Body = new MemoryStream();
        var resultRes = await Wps20Endpoint.DispatchAsync(resultCtx, catalog, isoJobs, echo, logger);
        await resultRes.ExecuteAsync(resultCtx);
        resultCtx.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        await isoJobs.DidNotReceiveWithAnyArgs().GetJobResultsAsync(default!, default!, default);

        // OGCX-07B: GetResult on Failed geoprocessing job returns 409 OWS XML without calling GetJobResultsAsync
        var failedGpJob = new ExecutionJobRecord
        {
            OperationId = "op-gp-fail",
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Geoprocessing,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "test-backend",
                WorkloadName = "buffer"
            },
            Status = ExecutionJobStatus.Failed,
            ErrorMessage = "Buffer failed",
            CreatedAt = now,
            UpdatedAt = now
        };
        isoJobs.GetJobAsync("op-gp-fail", Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(failedGpJob);

        var failedCtx = new DefaultHttpContext { RequestServices = sp };
        failedCtx.Request.Method = HttpMethods.Get;
        failedCtx.Request.QueryString = new QueryString("?service=WPS&version=2.0.0&request=GetResult&jobId=op-gp-fail");
        failedCtx.Response.Body = new MemoryStream();
        var failedRes = await Wps20Endpoint.DispatchAsync(failedCtx, catalog, isoJobs, echo, logger);
        await failedRes.ExecuteAsync(failedCtx);
        failedCtx.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        await isoJobs.DidNotReceiveWithAnyArgs().GetJobResultsAsync(default!, default!, default);
    }

    private static DefaultHttpContext CreateWcsContext(IServiceProvider sp, string queryString)
    {
        var ctx = new DefaultHttpContext { RequestServices = sp };
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("example.test");
        ctx.Request.Method = "GET";
        ctx.Request.Path = "/wcs";
        ctx.Request.QueryString = new QueryString(queryString);
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }
}
