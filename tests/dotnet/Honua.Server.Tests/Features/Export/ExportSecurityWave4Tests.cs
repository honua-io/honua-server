// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Progress;
using Honua.Io.Export;
using Honua.Io.Export.Writers;
using Honua.Plugins.Abstractions;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NetTopologySuite.Geometries;
using NSubstitute;

namespace Honua.Server.Tests.Features.Export;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Export)]
[SecurityTest]
public sealed class ExportSecurityWave4Tests
{
    [UnitTest]
    public async Task HandleExport_TenantAdminRequestingOtherTenantLayer_Returns404WithoutReadingFeatures()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        var validator = CreateValidator("svc-b", 0, serviceTenant: "tenant-b", resourceTenant: "tenant-b");

        await using var services = BuildServices(tenantId: "tenant-a", multiTenancyEnabled: true);
        var context = CreateHttpContext(services, CreateTenantAdminPrincipal("tenant-a"));

        var result = await InvokeHandleExportAsync("svc-b", 0, context, validator, featureReader, streamingStore);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        await featureReader.DidNotReceiveWithAnyArgs().CountAsync(default, default, default);
        _ = streamingStore.DidNotReceiveWithAnyArgs().StreamFeaturesAsync(default, default, default);
    }

    [UnitTest]
    public async Task HandleExport_TenantAdminRequestingPlatformPrivateLayer_Returns404NotFound()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        var validator = CreateValidator("platform-svc", 0, serviceTenant: null, resourceTenant: null);

        await using var services = BuildServices(tenantId: "tenant-a", multiTenancyEnabled: true);
        var context = CreateHttpContext(services, CreateTenantAdminPrincipal("tenant-a"));

        var result = await InvokeHandleExportAsync("platform-svc", 0, context, validator, featureReader, streamingStore);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status404NotFound);
        await featureReader.DidNotReceiveWithAnyArgs().CountAsync(default, default, default);
    }

    [UnitTest]
    public async Task HandleExport_TenantAdminRequestingOwnLayer_OmitsHiddenAndMaskedFieldsFromCsvHeader()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.CountAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(1L);

        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(SinglePointFeatureStream());

        var fieldMaskSource = Substitute.For<IFieldMaskSource>();
        fieldMaskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("ssn"));

        var validator = CreateValidator(
            "svc-a",
            0,
            serviceTenant: "tenant-a",
            resourceTenant: "tenant-a",
            fields:
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "internal_note", Type = MetadataV2FieldType.String, Nullable = true, Hidden = true },
                new MetadataV2Field { Name = "ssn", Type = MetadataV2FieldType.String, Nullable = true },
            ]);

        await using var services = BuildServices(
            tenantId: "tenant-a",
            multiTenancyEnabled: true,
            configure: sc => sc.AddSingleton(fieldMaskSource));
        var context = CreateHttpContext(services, CreateTenantAdminPrincipal("tenant-a"));

        var result = await InvokeHandleExportAsync("svc-a", 0, context, validator, featureReader, streamingStore);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        var csv = await reader.ReadToEndAsync();
        var header = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0];
        header.Should().Contain("name");
        header.Should().Contain("WKT");
        header.Should().NotContain("internal_note", "hidden schema fields must not leak in exported headers");
        header.Should().NotContain("ssn", "caller-masked fields must not leak in exported headers");
    }

    [UnitTest]
    public async Task HandleExport_ScopedAdminReadKeyWithoutReadGrant_Returns403Forbidden()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        var validator = CreateValidator("svc-a", 0, serviceTenant: "tenant-a", resourceTenant: "tenant-a");

        await using var services = BuildServices(
            tenantId: "tenant-a",
            multiTenancyEnabled: true,
            configure: sc => sc.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator()));

        var scopedAdminReadPrincipal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "key-1"),
            new Claim(ClaimTypes.Role, AdminApiKeyPermission.ScopedAdminRole),
            new Claim("permission", "admin:read"),
            new Claim("tid", "tenant-a"),
        ], "ApiKey"));
        var context = CreateHttpContext(services, scopedAdminReadPrincipal);

        var result = await InvokeHandleExportAsync("svc-a", 0, context, validator, featureReader, streamingStore);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        await featureReader.DidNotReceiveWithAnyArgs().CountAsync(default, default, default);
    }

    [UnitTest]
    public async Task ResolveJobSourceAsync_CrossTenantSubmitter_ThrowsInvalidOperationException()
    {
        var validator = CreateValidator("svc-b", 0, serviceTenant: "tenant-b", resourceTenant: "tenant-b");
        await using var services = new ServiceCollection()
            .AddSingleton(validator)
            .AddSingleton(Substitute.For<IStreamingFeatureStore>())
            .AddSingleton<IOptions<TenantContextOptions>>(Options.Create(new TenantContextOptions { Enabled = true }))
            .BuildServiceProvider();

        var job = new ExportJob(
            JobId: "job-cross-tenant",
            ServiceName: "svc-b",
            StorageLayerId: 1,
            LayerName: "parcels",
            Format: "csv",
            Query: new FeatureQuery(),
            Fields: [new ExportField("name", ExportFieldType.String, true)],
            OutputSrid: 4326,
            TotalFeatures: 1,
            GeometryType: ExportGeometryType.Point,
            Submitter: new JobSecurityContext("admin-a", "tenant-a", [new JobSecurityClaim(ClaimTypes.Role, "admin")]))
        {
            ServiceLayerIndex = 0
        };

        var act = () => ExportLayerReader.ResolveJobSourceAsync(services, job, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*no longer accessible to the export submitter*");
    }

    [UnitTest]
    public async Task ExportJobExecutor_ExecuteAsync_SetsTenantIdOnCloudUploadRequest()
    {
        const string jobId = "wave4-export-tenant";
        var progressStore = new ComparingInMemoryProgressStore();
        var submitter = new JobSecurityContext("user-a", "tenant-a", [new JobSecurityClaim(ClaimTypes.Role, "admin")]);
        var exportJob = new ExportJob(
            JobId: jobId,
            ServiceName: "svc-a",
            StorageLayerId: 1,
            LayerName: "parcels",
            Format: "csv",
            Query: new FeatureQuery { Limit = 10 },
            Fields: [new ExportField("name", ExportFieldType.String, true)],
            OutputSrid: 4326,
            TotalFeatures: 1,
            GeometryType: ExportGeometryType.Point,
            Submitter: submitter)
        {
            ServiceLayerIndex = 0
        };

        var now = DateTimeOffset.UtcNow;
        var record = new ExecutionJobRecord
        {
            OperationId = jobId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = now,
            UpdatedAt = now,
            Audit = new OperationAuditInfo
            {
                RequestedBy = "user-a",
                SubmitterSecurityContext = submitter
            },
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.Export,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "export:csv:svc-a:0",
                Parameters = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    [ExportJobService.RequestParameter] = JsonSerializer.Serialize(
                        exportJob with { Submitter = null },
                        ExportJsonContext.Default.ExportJob)
                }
            }
        };

        FileUploadRequest? capturedUpload = null;
        var cloudStorage = Substitute.For<ICloudFileStorage>();
        cloudStorage.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                capturedUpload = call.Arg<FileUploadRequest>();
                return Task.FromResult(new UploadResult
                {
                    Success = true,
                    File = new CloudFile
                    {
                        FileId = "export-artifact-1",
                        FileName = capturedUpload.FileName,
                        StoragePath = "exports/" + capturedUpload.FileName,
                        ContentType = capturedUpload.ContentType,
                        SizeBytes = 32,
                        UploadedAt = DateTimeOffset.UtcNow,
                        Provider = CloudStorageProvider.Local
                    }
                });
            });

        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(SinglePointFeatureStream());

        var validator = CreateValidator("svc-a", 0, serviceTenant: "tenant-a", resourceTenant: "tenant-a");

        await using var sp = new ServiceCollection()
            .AddSingleton(streamingStore)
            .AddSingleton(cloudStorage)
            .AddSingleton(validator)
            .AddSingleton(Substitute.For<ICrsRegistry>())
            .AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions()))
            .AddSingleton<IOptions<TenantContextOptions>>(Options.Create(new TenantContextOptions { Enabled = true }))
            .BuildServiceProvider();

        var executionContext = Substitute.For<IJobExecutionContext>();
        executionContext.OperationId.Returns(jobId);
        executionContext.TryPublishArtifactAsync("export-artifact-1", Arg.Any<CancellationToken>()).Returns(true);

        var executor = new ExportJobExecutor(
            progressStore,
            sp.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ExportJobExecutor>.Instance);

        var result = await executor.ExecuteAsync(record, executionContext, CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Succeeded, result.ErrorMessage);
        capturedUpload.Should().NotBeNull();
        capturedUpload!.TenantId.Should().Be("tenant-a");
    }

    [UnitTest]
    public async Task HandleExport_UnboundPlatformAdminAsyncPlatformLayerWithDefaultTenantPublic_SucceedsInJobResolution()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        featureReader.CountAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(60_000L);
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        var validator = CreateValidator("platform-svc", 0, serviceTenant: null, resourceTenant: null);

        ExportJob? queuedJob = null;
        var exportJobService = Substitute.For<IExportJobService>();
        exportJobService.StartAsync(Arg.Any<ExportJob>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                queuedJob = call.Arg<ExportJob>();
                return Task.FromResult(queuedJob.JobId);
            });

        var tenantOptions = new TenantContextOptions { Enabled = true, DefaultTenantId = "public" };
        await using var services = BuildServices(
            tenantId: "public",
            multiTenancyEnabled: true,
            configure: sc => sc
                .AddSingleton(exportJobService)
                .AddSingleton(Substitute.For<ICloudFileStorage>())
                .AddSingleton(validator)
                .AddSingleton(streamingStore)
                .AddSingleton<IOptions<TenantContextOptions>>(Options.Create(tenantOptions)));

        var unboundPlatformAdmin = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "platform-api-key"),
            new Claim(ClaimTypes.Role, "admin"),
        ], "ApiKey"));
        var context = CreateHttpContext(services, unboundPlatformAdmin);

        var result = await InvokeHandleExportAsync("platform-svc", 0, context, validator, featureReader, streamingStore);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status202Accepted);
        queuedJob.Should().NotBeNull();
        queuedJob!.Submitter!.TenantId.Should().Be("public");
        queuedJob.SubmitterHasPlatformAdminAuthority.Should().BeTrue();

        var resolvedStream = await ExportLayerReader.ResolveJobSourceAsync(services, queuedJob, CancellationToken.None);
        resolvedStream.Stream.Should().BeSameAs(streamingStore);
    }

    [UnitTest]
    public async Task ResolveJobSourceAsync_TenantBoundAdminTargetingPlatformLayer_StillThrowsEvenIfFlagSet()
    {
        var validator = CreateValidator("platform-svc", 0, serviceTenant: null, resourceTenant: null);
        var tenantOptions = new TenantContextOptions { Enabled = true, DefaultTenantId = "public" };
        await using var services = new ServiceCollection()
            .AddSingleton(validator)
            .AddSingleton(Substitute.For<IStreamingFeatureStore>())
            .AddSingleton<IOptions<TenantContextOptions>>(Options.Create(tenantOptions))
            .BuildServiceProvider();

        var tenantBoundPrincipal = CreateTenantAdminPrincipal("public");
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns("public");
        var capturedSubmitter = JobSecurityContextCapture.Capture(tenantBoundPrincipal, new RbacOptions(), tenantContext);

        var job = new ExportJob(
            JobId: "job-tenant-bound-platform",
            ServiceName: "platform-svc",
            StorageLayerId: 1,
            LayerName: "parcels",
            Format: "csv",
            Query: new FeatureQuery(),
            Fields: [new ExportField("name", ExportFieldType.String, true)],
            OutputSrid: 4326,
            TotalFeatures: 60_000,
            GeometryType: ExportGeometryType.Point,
            Submitter: capturedSubmitter)
        {
            ServiceLayerIndex = 0,
            SubmitterHasPlatformAdminAuthority = true
        };

        var act = () => ExportLayerReader.ResolveJobSourceAsync(services, job, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*no longer accessible to the export submitter*");
    }

    private static ServiceProvider BuildServices(
        string? tenantId,
        bool multiTenancyEnabled,
        Action<IServiceCollection>? configure = null)
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(tenantId);

        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(tenantContext)
            .AddSingleton<IOptions<TenantContextOptions>>(Options.Create(new TenantContextOptions { Enabled = multiTenancyEnabled }))
            .AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions()));

        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static DefaultHttpContext CreateHttpContext(IServiceProvider services, ClaimsPrincipal user)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = user,
        };
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static ClaimsPrincipal CreateTenantAdminPrincipal(string tenantId)
        => new(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, $"admin-{tenantId}"),
            new Claim(ClaimTypes.Role, "admin"),
            new Claim("tid", tenantId),
        ], "TestAuth"));

    private static IResourceValidator CreateValidator(
        string serviceName,
        int layerIndex,
        string? serviceTenant,
        string? resourceTenant,
        MetadataV2Field[]? fields = null)
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = $"svc-{serviceName}",
                Name = serviceName,
                Tenant = serviceTenant
            }
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = $"res-{serviceName}",
                Name = "parcels",
                Tenant = resourceTenant
            },
            SchemaFields = fields ?? [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true }]
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = $"pub-{serviceName}",
                Name = "parcels",
                Tenant = resourceTenant
            },
            ServiceId = service.Metadata.Id,
            ResourceId = resource.Metadata.Id,
            LayerIndex = layerIndex
        };

        var triple = new MetadataV2ServiceLayerTriple(service, publication, resource)
        {
            StorageLayerId = 1
        };

        var validator = Substitute.For<IResourceValidator>();
        validator.ValidateServiceLayerV2Async(serviceName, layerIndex, Arg.Any<CancellationToken>())
            .Returns(ResourceValidationResult.Success(triple));
        return validator;
    }

    private static Task<IResult> InvokeHandleExportAsync(
        string serviceName,
        int layerIndex,
        HttpContext context,
        IResourceValidator resourceValidator,
        IFeatureReader featureReader,
        IStreamingFeatureStore streamingStore)
    {
        var method = typeof(ExportEndpoints).GetMethod(
            "HandleExport",
            BindingFlags.Static | BindingFlags.NonPublic)!;

        return (Task<IResult>)method.Invoke(
            null,
            [
                serviceName, layerIndex, "csv", null, null, null, null,
                resourceValidator,
                featureReader,
                streamingStore,
                Substitute.For<ICrsRegistry>(),
                Substitute.For<IFeatureOutputFormatRegistry>(),
                context,
                CancellationToken.None,
            ])!;
    }

    private static async IAsyncEnumerable<Feature> SinglePointFeatureStream(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var geom = new GeometryFactory(new PrecisionModel(), 4326).CreatePoint(new Coordinate(-122.4, 37.8));
        yield return Feature.Create(
            1,
            geom.AsBinary(),
            ImmutableDictionary<string, object?>.Empty
                .SetItem("name", "Parcel 1")
                .SetItem("internal_note", "secret")
                .SetItem("ssn", "123-45-6789"));
        await Task.CompletedTask;
    }
}
