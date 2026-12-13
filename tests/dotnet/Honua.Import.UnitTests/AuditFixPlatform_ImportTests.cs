// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Asp.Versioning;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.ObjectStorage;
using Honua.Import.FileImport;
using Honua.Import.FileImport.Durable;
using Honua.Import.RasterImport;
using Honua.Import.TileCachePackage;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Honua.Migration;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Import.UnitTests;

public sealed class AuditFixPlatform_ImportTests
{
    [UnitTest]
    public async Task IMP12_ImportSourceUrlValidation_RejectsNonS3AwsElbApiGatewayAndNonDefaultPorts()
    {
        static Task<IPAddress[]> PublicResolver(string _, CancellationToken __)
            => Task.FromResult(new[] { IPAddress.Parse("52.216.10.20") });

        var elb = await ImportSourceUrlValidation.ValidateAsync(
            "https://s3-attacker-12345.us-east-1.elb.amazonaws.com/file.geojson",
            PublicResolver);
        elb.IsValid.Should().BeFalse("AWS ELB host must not match S3 allowlist");

        var apiGw = await ImportSourceUrlValidation.ValidateAsync(
            "https://evil.s3.us-east-1.execute-api.amazonaws.com/file.geojson",
            PublicResolver);
        apiGw.IsValid.Should().BeFalse("AWS API Gateway host must not match S3 allowlist");

        var nonDefaultPort = await ImportSourceUrlValidation.ValidateAsync(
            "https://my-bucket.s3.us-east-1.amazonaws.com:8443/file.geojson",
            PublicResolver);
        nonDefaultPort.IsValid.Should().BeFalse("non-443 HTTPS port must be rejected");

        var validS3 = await ImportSourceUrlValidation.ValidateAsync(
            "https://my-bucket.s3.us-east-1.amazonaws.com/data/file.geojson",
            PublicResolver);
        validS3.IsValid.Should().BeTrue();

        var validAzure = await ImportSourceUrlValidation.ValidateAsync(
            "https://myaccount123.blob.core.windows.net/container/file.geojson",
            PublicResolver);
        validAzure.IsValid.Should().BeTrue();
    }

    [UnitTest]
    public void RIMP06_MigrationRunAdminEndpoints_TryFormatSafeETag_RejectsCrlfAndQuotes()
    {
        MigrationRunAdminEndpoints.TryFormatSafeETag("fp\"\r\nX-Injected: evil", out _).Should().BeFalse();
        MigrationRunAdminEndpoints.TryFormatSafeETag("abc\ndef", out _).Should().BeFalse();
        MigrationRunAdminEndpoints.TryFormatSafeETag("abc\"def", out _).Should().BeFalse();
        MigrationRunAdminEndpoints.TryFormatSafeETag("sha256:0123456789abcdef", out var safe).Should().BeTrue();
        safe.Should().Be("\"sha256:0123456789abcdef\"");
    }

    [UnitTest]
    public async Task IMP11_RIMP01_04_06_07_08_PlatformAdminPolicy_DeniesTenantBoundAdminAcrossAllGlobalEndpoints()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddRouting();
        builder.Services.AddApiVersioning(o => o.DefaultApiVersion = new ApiVersion(1, 0));
        builder.Services.Configure<TenantContextOptions>(o => o.Enabled = true);
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy(AuthenticationExtensions.AdminPolicy, p => p.RequireRole("admin"));
        });

        await using var app = builder.Build();
        app.MapMigrationRunAdminEndpoints();
        app.MapMigrationBatchEndpoints();
        app.MapGeoServicesMigrationEvidenceEndpoints();
        app.MapRasterImportEndpoints();
        app.MapTileCachePackageEndpoints();
        app.MapOgcWfsImportEndpoints();
        app.MapOgcApiFeaturesImportEndpoints();
        app.MapOgcCoverageImportEndpoints();
        app.MapOgcWcsImportEndpoints();
        app.MapOgcTileCacheExportEndpoints();
        app.MapGeoServerImportEndpoints();

        var expectedRouteNames = new[]
        {
            "ListMigrationRuns",
            "CancelMigrationRun",
            "StartMigrationBatch",
            "GetMigrationBatch",
            "ListGeoServicesMigrationRuns",
            "ImportRasterV1",
            "DeleteRasterV1",
            "UpdateRasterV1",
            "ImportTileCachePackage",
            "StartOgcWfsImport",
            "ImportOgcApiFeaturesCollection",
            "ImportOgcCoverages",
            "ImportOgcWcsCoverages",
            "ExportOgcTileCache",
            "StartGeoServerImport",
        };

        var endpoints = ((IEndpointRouteBuilder)app).DataSources
            .SelectMany(ds => ds.Endpoints)
            .OfType<RouteEndpoint>()
            .ToList();

        var tenantAdmin = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "tenant-a-admin"),
            new Claim(ClaimTypes.Role, "admin"),
            new Claim("tid", "tenant-a")
        ], "TestAuth"));

        var authService = app.Services.GetRequiredService<IAuthorizationService>();
        var policyProvider = app.Services.GetRequiredService<IAuthorizationPolicyProvider>();

        foreach (var routeName in expectedRouteNames)
        {
            var endpoint = endpoints.FirstOrDefault(e =>
                string.Equals(e.Metadata.GetMetadata<IEndpointNameMetadata>()?.EndpointName, routeName, StringComparison.Ordinal));
            endpoint.Should().NotBeNull($"route '{routeName}' must be registered");

            var authorizeData = endpoint!.Metadata.GetOrderedMetadata<IAuthorizeData>();
            var inlinePolicies = endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>();
            var policy = await AuthorizationPolicy.CombineAsync(policyProvider, authorizeData, inlinePolicies);
            policy.Should().NotBeNull($"route '{routeName}' must declare authorization policies");

            var httpContext = new DefaultHttpContext
            {
                RequestServices = app.Services,
                User = tenantAdmin
            };

            var result = await authService.AuthorizeAsync(tenantAdmin, httpContext, policy!);
            result.Succeeded.Should().BeFalse($"tenant-bound admin must be denied on '{routeName}' when multi-tenancy is enabled");
        }
    }

    [UnitTest]
    public async Task IMP14_RIMP05_GeoservicesImportJobExecutor_RejectsDisallowedTokenUrlBeforeCallingImportService()
    {
        var services = new ServiceCollection();
        var recordingImport = new RecordingGeoservicesImportService();
        services.AddSingleton<IGeoservicesImportService>(recordingImport);
        services.AddHonuaTenantContext(new ConfigurationBuilder().Build());
        await using var sp = services.BuildServiceProvider();

        var progressStore = new InMemoryProgressStore();
        var jobManager = new GeoservicesImportJobManager(
            progressStore,
            NullLogger<GeoservicesImportJobManager>.Instance);

        var urlOpts = Options.Create(new MigrationUrlValidationOptions
        {
            AllowedServiceHostSuffixes = ["allowed.example"]
        });

        var executor = new GeoservicesImportJobExecutor(
            sp.GetRequiredService<IServiceScopeFactory>(),
            jobManager,
            NullLogger<GeoservicesImportJobExecutor>.Instance,
            urlOpts);

        var request = new GeoservicesImportRequest
        {
            JobId = "imp14-job",
            ServiceUrl = "https://services.allowed.example/geoservices/rest/services/Roads/FeatureServer",
            LayerId = 0,
            TableName = "roads",
            Credentials = new GeoservicesCredentialDescriptor
            {
                Mode = "portal-token",
                Username = "svc",
                Password = "secret",
                TokenUrl = "https://1.1.1.1/sharing/rest/generateToken"
            }
        };

        await progressStore.SetProgressAsync(
            request.JobId,
            GeoservicesImportProgress.CreateInitial(request.JobId, request.ServiceUrl, request.LayerId, request.TableName),
            TimeSpan.FromHours(1));

        var now = DateTimeOffset.UtcNow;
        var job = new ExecutionJobRecord
        {
            OperationId = request.JobId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.GeoservicesImport,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoservices-import:roads",
                Parameters = new Dictionary<string, string>
                {
                    ["honua.import.request"] = JsonSerializer.Serialize(request, GeoservicesImportJsonContext.Default.GeoservicesImportRequest)
                }
            }
        };

        var result = await executor.ExecuteAsync(job, new StubJobExecutionContext(request.JobId), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        recordingImport.ReceivedRequests.Should().BeEmpty("disallowed TokenUrl must be blocked before calling ImportLayerAsync");
    }

    [UnitTest]
    public async Task RIMP08_GeoServerImportJobExecutor_RestoresTenantContextInFreshWorkerScope()
    {
        string? observedTenantId = null;
        var config = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddHonuaTenantContext(config);
        services.AddScoped<IGeoServerImportService>(sp => new CallbackGeoServerImportService(
            () => observedTenantId = sp.GetRequiredService<ITenantContext>().TenantId));
        await using var sp = services.BuildServiceProvider();

        var progressStore = new InMemoryProgressStore();
        var jobManager = new GeoServerImportJobManager(
            progressStore,
            NullLogger<GeoServerImportJobManager>.Instance);

        var env = new StubHostEnvironment();
        var executor = new GeoServerImportJobExecutor(
            config,
            env,
            sp.GetRequiredService<IServiceScopeFactory>(),
            jobManager,
            NullLogger<GeoServerImportJobExecutor>.Instance,
            Options.Create(new MigrationUrlValidationOptions { AllowedServiceHostSuffixes = ["geoserver.example"] }));

        var request = new GeoServerImportRequest
        {
            JobId = "rimp08-job",
            GeoServerRestUrl = "https://geoserver.example/geoserver/rest",
            TargetHonuaUrl = "https://honua.example",
            TenantId = "tenant-a"
        };

        var initialProgress = GeoServerImportProgress.CreateInitial(request.JobId, request.GeoServerRestUrl, request.TargetHonuaUrl);
        await progressStore.SetProgressAsync(request.JobId, initialProgress, TimeSpan.FromHours(1));

        var importMethod = typeof(GeoServerImportJobExecutor).GetMethod(
            "ImportAsync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        importMethod.Should().NotBeNull();

        var runType = typeof(GeoServerImportJobExecutor).GetNestedType(
            "ImportRun",
            System.Reflection.BindingFlags.NonPublic);
        runType.Should().NotBeNull();

        var now = DateTimeOffset.UtcNow;
        var dummyJob = new ExecutionJobRecord
        {
            OperationId = request.JobId,
            Status = ExecutionJobStatus.Running,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                Kind = ExecutionJobKind.GeoServerImport,
                TargetKind = BatchComputeTargetKind.KubernetesJob,
                Backend = "local",
                WorkloadName = "geoserver-import"
            }
        };
        using var progressController = new ImportJobProgressController<GeoServerImportProgress>(
            request.JobId,
            jobManager.ProgressStoreForAttempt(dummyJob),
            finalProgressTtl: TimeSpan.FromHours(1));
        var run = Activator.CreateInstance(
            runType!,
            request.JobId,
            request,
            progressController,
            new System.Diagnostics.Stopwatch(),
            CancellationToken.None,
            CancellationToken.None);

        var task = (Task<GeoServerImportResult>)importMethod!.Invoke(executor, [run, request])!;
        await task;

        observedTenantId.Should().Be("tenant-a", "GeoServerImportJobExecutor must restore RequestTenantContext in its worker scope");
    }

    [UnitTest]
    public async Task IMP10_FileImportJobExecutor_ObjectStoreArchiveWithDisguisedExecutable_RejectsBeforeInvokingImporter()
    {
        var disguisedExePayload = "MZ"u8.ToArray().Concat(Encoding.UTF8.GetBytes("<script>alert(1)</script>")).ToArray();
        var importer = new RecordingFileImportService();
        var progressStore = new InMemoryProgressStore();

        var services = new ServiceCollection();
        services.AddSingleton<IFileImportService>(importer);
        services.AddSingleton<IImportObjectStoreReader>(new StaticObjectStoreReader(disguisedExePayload));
        services.AddSingleton<IObjectStorageConnectionResolver>(
            new Honua.Server.Tests.Import.StaticConnectionResolver(Honua.Server.Tests.Import.StaticConnectionResolver.Customer));
        await using var sp = services.BuildServiceProvider();

        var executor = new FileImportJobExecutor(
            sp.GetRequiredService<IServiceScopeFactory>(),
            progressStore,
            NullLogger<FileImportJobExecutor>.Instance);

        var req = new ImportRequest
        {
            TableName = "evil_archive",
            FileName = "disguised.zip",
            ObjectStoreConnectionId = Honua.Server.Tests.Import.StaticConnectionResolver.Customer.Id.ToString(),
            ObjectStoreUri = "s3://bucket/layers/disguised.zip",
            ObjectStoreETag = "\"etag-1\"",
            SourceKind = "object-store"
        };
        var parameters = FileImportJobParameters.Build(req, disguisedExePayload.Length);
        parameters[FileImportJobParameters.Runner] = "in-process";
        var now = DateTimeOffset.UtcNow;
        var job = new ExecutionJobRecord
        {
            OperationId = "imp10-job",
            Status = ExecutionJobStatus.Running,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.AwsBatch,
                Backend = "in-process",
                Kind = ExecutionJobKind.FileImport,
                WorkloadName = "file-import",
                Parameters = parameters
            }
        };

        var result = await executor.ExecuteAsync(job, new StubJobExecutionContext(job.OperationId), CancellationToken.None);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        importer.ReceivedRequests.Should().BeEmpty("disguised executable in object-store archive must be rejected before IFileImportService.ImportFileAsync");
    }

    [UnitTest]
    public async Task IMP07_HandleCancelUpload_ScopeGovernedReadOnlyAdmin_IsDenied403()
    {
        var method = typeof(ImportEndpoints).GetMethod(
            "HandleCancelUpload",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        method.Should().NotBeNull();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<Microsoft.AspNetCore.Authentication.IAuthenticationService, ForbidStatusAuthenticationService>();
        await using var sp = services.BuildServiceProvider();

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, "ro-admin"),
            new Claim(ClaimTypes.Role, "admin"),
            new Claim("honua:oauth_scope_governed", "true"),
            new Claim("scope", "honua.mcp.read")
        ], "Bearer"));

        var httpContext = new DefaultHttpContext
        {
            RequestServices = sp,
            User = principal
        };
        httpContext.Request.Method = HttpMethods.Post;
        httpContext.Request.RouteValues["uploadId"] = "upload-1";
        httpContext.Response.Body = new MemoryStream();

        var task = (Task)method!.Invoke(null, [httpContext])!;
        await task;

        httpContext.Response.StatusCode.Should().Be(StatusCodes.Status403Forbidden);
    }

    private sealed class RecordingGeoservicesImportService : IGeoservicesImportService
    {
        public List<GeoservicesImportRequest> ReceivedRequests { get; } = [];

        public Task<GeoservicesServiceInfo> DiscoverServiceAsync(GeoservicesDiscoveryRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MigrationSourceInventoryArtifact> ScanSourceAsync(GeoservicesDiscoveryRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GeoservicesImportResult> ImportLayerAsync(GeoservicesImportRequest request, CancellationToken cancellationToken = default)
            => ImportLayerAsync(request, null, cancellationToken);

        public Task<GeoservicesImportResult> ImportLayerAsync(
            GeoservicesImportRequest request,
            IProgress<GeoservicesImportProgress>? progress,
            CancellationToken cancellationToken = default)
        {
            ReceivedRequests.Add(request);
            return Task.FromResult(new GeoservicesImportResult
            {
                Success = true,
                TableName = request.TableName,
                SourceServiceUrl = request.ServiceUrl
            });
        }

        public Task<MigrationRelationshipApplyOutcome[]> ApplyRelationshipsAsync(
            MigrationManifestArtifact manifest,
            IReadOnlyDictionary<string, int> publishedLayerMap,
            IMetadataV2GraphStore? graphStore,
            CancellationToken cancellationToken = default)
            => Task.FromResult(Array.Empty<MigrationRelationshipApplyOutcome>());
    }

    private sealed class CallbackGeoServerImportService(Action onImport) : IGeoServerImportService
    {
        public Task<GeoServerServiceInfo> DiscoverServiceAsync(GeoServerDiscoveryRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<MigrationSourceInventoryArtifact> ScanSourceAsync(GeoServerDiscoveryRequest request, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<GeoServerImportResult> ImportConfigurationAsync(GeoServerImportRequest request, CancellationToken cancellationToken = default)
            => ImportConfigurationAsync(request, null, cancellationToken);

        public Task<GeoServerImportResult> ImportConfigurationAsync(
            GeoServerImportRequest request,
            IProgress<GeoServerImportProgress>? progress,
            CancellationToken cancellationToken = default)
        {
            onImport();
            return Task.FromResult(new GeoServerImportResult
            {
                Success = true,
                SourceGeoServerUrl = request.GeoServerRestUrl,
                TargetHonuaUrl = request.TargetHonuaUrl
            });
        }
    }

    private sealed class RecordingFileImportService : IFileImportService
    {
        public List<ImportRequest> ReceivedRequests { get; } = [];
        public ImportLimits Limits { get; } = new();
        public SupportedFileFormat? DetectFormat(string fileName) => null;
        public string[] GetSupportedExtensions() => [];

        public Task<ImportResult> ImportFileAsync(ImportRequest request, CancellationToken cancellationToken = default)
            => ImportFileAsync(request, null, cancellationToken);

        public Task<ImportResult> ImportFileAsync(
            ImportRequest request,
            IProgress<ImportProgress>? progress,
            CancellationToken cancellationToken = default)
        {
            ReceivedRequests.Add(request);
            return Task.FromResult(ImportResult.CreateSuccess(request.TableName, SupportedFileFormat.GeoJson, 0));
        }

        public Task<FilePreview> PreviewFileAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class StaticObjectStoreReader(byte[] payload) : IImportObjectStoreReader
    {
        public Task<ImportObjectHead> HeadAsync(ImportObjectLocation location, CancellationToken cancellationToken)
            => Task.FromResult(new ImportObjectHead { SizeBytes = payload.Length, ETag = "\"etag-1\"", ContentType = "application/zip" });

        public Task<Stream> OpenReadAsync(ImportObjectLocation location, string expectedETag, CancellationToken cancellationToken)
            => Task.FromResult<Stream>(new MemoryStream(payload, writable: false));
    }

    private sealed class InMemoryProgressStore : IUniversalProgressStore
    {
        private readonly Dictionary<string, IOperationProgress> _items = new(StringComparer.Ordinal);

        public Task SetProgressAsync(string operationId, IOperationProgress progress, TimeSpan? ttl = null, CancellationToken cancellationToken = default)
        {
            _items[operationId] = progress;
            return Task.CompletedTask;
        }

        public Task<ProgressCompareAndSetResult> TrySetProgressAsync(OperationProgressWrite write, OperationStatus expectedStatus, CancellationToken cancellationToken = default)
        {
            _items[write.OperationId] = write.Progress;
            return Task.FromResult(ProgressCompareAndSetResult.Updated);
        }

        public Task<ProgressCompareAndSetResult> TryReplaceProgressAsync(OperationProgressWrite write, IOperationProgress? expectedProgress, CancellationToken cancellationToken = default)
        {
            _items[write.OperationId] = write.Progress;
            return Task.FromResult(ProgressCompareAndSetResult.Updated);
        }

        public Task<TProgress?> GetProgressAsync<TProgress>(string operationId, CancellationToken cancellationToken = default)
            where TProgress : class, IOperationProgress
            => Task.FromResult(_items.TryGetValue(operationId, out var val) ? val as TProgress : null);

        public Task<IOperationProgress?> GetProgressAsync(string operationId, CancellationToken cancellationToken = default)
            => Task.FromResult(_items.TryGetValue(operationId, out var val) ? val : null);

        public Task DeleteProgressAsync(string operationId, CancellationToken cancellationToken = default)
        {
            _items.Remove(operationId);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> GetActiveOperationIdsAsync(OperationType? operationType = null, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>(_items.Keys.ToList());

        public Task<IReadOnlyList<TProgress>> GetActiveOperationsAsync<TProgress>(OperationType operationType, CancellationToken cancellationToken = default)
            where TProgress : class, IOperationProgress
            => Task.FromResult<IReadOnlyList<TProgress>>(_items.Values.OfType<TProgress>().ToList());
    }

    private sealed class StubJobExecutionContext(string operationId) : IJobExecutionContext
    {
        public string OperationId => operationId;
        public Task ReportProgressAsync(double? percentComplete, string? phase, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task AppendLogAsync(ExecutionLogEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task PublishArtifactAsync(string artifactReference, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ForbidStatusAuthenticationService : Microsoft.AspNetCore.Authentication.IAuthenticationService
    {
        public Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme)
            => Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, Microsoft.AspNetCore.Authentication.AuthenticationProperties? properties)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }
        public Task ForbidAsync(HttpContext context, string? scheme, Microsoft.AspNetCore.Authentication.AuthenticationProperties? properties)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        }
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, Microsoft.AspNetCore.Authentication.AuthenticationProperties? properties)
            => Task.CompletedTask;
        public Task SignOutAsync(HttpContext context, string? scheme, Microsoft.AspNetCore.Authentication.AuthenticationProperties? properties)
            => Task.CompletedTask;
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Honua.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
