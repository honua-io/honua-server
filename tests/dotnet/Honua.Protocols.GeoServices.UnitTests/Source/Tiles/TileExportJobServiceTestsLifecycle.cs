// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Middleware;
using Microsoft.AspNetCore.Http;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Infrastructure.Tiles;
using Honua.Infrastructure.Security;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.Tiles;

public sealed partial class TileExportJobServiceTests
{
    [UnitTest]
    [Operation(Operations.Export)]
    public async Task GetResult_Succeeded_MintsFreshPresignedUrl()
    {
        var store = new InMemoryExecutionJobStore();
        var storage = Substitute.For<ICloudFileStorage>();
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);
        storage.GetMetadataAsync("artifact-key", Arg.Any<CancellationToken>())
            .Returns(StoredArtifact("artifact-key", expiresAt, 4096));
        storage.GetPresignedUrlAsync("artifact-key", Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns("https://signed.example/artifact-key");
        var service = CreateService(store, new InMemoryJobQueue(), storage: storage);

        var job = await service.SubmitAsync(CreatePlan(), null, null, Principal(Owner), default);
        await MarkSucceededAsync(store, job.OperationId, "artifact-key");

        var result = await service.GetResultAsync(job.OperationId, ScopeFor(CreatePlan()), Principal(Owner), default);

        result.DownloadUrl.Should().Be("https://signed.example/artifact-key");
        result.ExpiresAt.Should().Be(expiresAt);
        result.SizeBytes.Should().Be(4096);
        result.Format.Should().Be(TileExportPackageFormat.Tpkx);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task GetResult_LegacyMapArtifact_RequiresResubmissionBeforeSigning()
    {
        var store = new InMemoryExecutionJobStore();
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync("artifact-key", Arg.Any<CancellationToken>())
            .Returns(StoredArtifact("artifact-key", DateTimeOffset.UtcNow.AddHours(1), 4096));
        storage.GetPresignedUrlAsync("artifact-key", Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns("https://signed.example/artifact-key");
        var service = CreateService(store, new InMemoryJobQueue(), storage: storage);
        var plan = CreatePlan();
        plan = plan with { Source = ((TileExportMapSourceDescriptor)plan.Source) with { DataWatermark = "metadata-42" } };
        var job = await service.SubmitAsync(plan, null, null, Principal(Owner), default);
        await MarkSucceededAsync(store, job.OperationId, "artifact-key");

        await FluentActions.Awaiting(() => service.GetResultAsync(job.OperationId, ScopeFor(plan), Principal(Owner), default))
            .Should().ThrowAsync<TileExportPreconditionFailedException>();
        await storage.DidNotReceive().GetPresignedUrlAsync(Arg.Any<string>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task GetResult_ExpiredArtifact_ReturnsNotFound()
    {
        var store = new InMemoryExecutionJobStore();
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync("artifact-key", Arg.Any<CancellationToken>())
            .Returns(StoredArtifact("artifact-key", DateTimeOffset.UtcNow.AddMinutes(-1), 4096));
        var service = CreateService(store, new InMemoryJobQueue(), storage: storage);

        var job = await service.SubmitAsync(CreatePlan(), null, null, Principal(Owner), default);
        await MarkSucceededAsync(store, job.OperationId, "artifact-key");

        await FluentActions.Awaiting(() => service.GetResultAsync(job.OperationId, ScopeFor(CreatePlan()), Principal(Owner), default))
            .Should().ThrowAsync<TileExportNotFoundException>();
        await storage.DidNotReceive().GetPresignedUrlAsync(Arg.Any<string>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Cancel_QueuedJob_TransitionsToCancelledAndDequeues()
    {
        var store = new InMemoryExecutionJobStore();
        var queue = new InMemoryJobQueue();
        var service = CreateService(store, queue);
        var job = await service.SubmitAsync(CreatePlan(), null, null, Principal(Owner), default);

        await service.CancelAsync(job.OperationId, ScopeFor(CreatePlan()), Principal(Owner), default);

        (await store.GetAsync(job.OperationId))!.Status.Should().Be(ExecutionJobStatus.Cancelled);
        (await queue.GetQueueDepthAsync()).Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Cancel_ClaimedJob_StampsCancellationRequest()
    {
        var store = new InMemoryExecutionJobStore();
        var service = CreateService(store, new InMemoryJobQueue());
        var job = await service.SubmitAsync(CreatePlan(), null, null, Principal(Owner), default);
        await store.SetAsync((await store.GetAsync(job.OperationId))! with
        {
            Status = ExecutionJobStatus.Running,
            ClaimedBy = "worker-1"
        });

        await service.CancelAsync(job.OperationId, ScopeFor(CreatePlan()), Principal(Owner), default);

        var updated = (await store.GetAsync(job.OperationId))!;
        updated.Status.Should().Be(ExecutionJobStatus.Running);
        updated.CancellationRequestedAt.Should().NotBeNull();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Cancel_TerminalJob_ThrowsPrecondition()
    {
        var store = new InMemoryExecutionJobStore();
        var service = CreateService(store, new InMemoryJobQueue());
        var job = await service.SubmitAsync(CreatePlan(), null, null, Principal(Owner), default);
        await MarkSucceededAsync(store, job.OperationId, "artifact-key");

        await FluentActions.Awaiting(() => service.CancelAsync(job.OperationId, ScopeFor(CreatePlan()), Principal(Owner), default))
            .Should().ThrowAsync<TileExportPreconditionFailedException>();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Cancel_AlreadyCancelled_IsIdempotent()
    {
        var store = new InMemoryExecutionJobStore();
        var service = CreateService(store, new InMemoryJobQueue());
        var job = await service.SubmitAsync(CreatePlan(), null, null, Principal(Owner), default);
        await service.CancelAsync(job.OperationId, ScopeFor(CreatePlan()), Principal(Owner), default);

        await service.CancelAsync(job.OperationId, ScopeFor(CreatePlan()), Principal(Owner), default);

        (await store.GetAsync(job.OperationId))!.Status.Should().Be(ExecutionJobStatus.Cancelled);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData("status")]
    [InlineData("cancel")]
    [InlineData("result")]
    public async Task JobAccess_DifferentApiKeyWithSameDisplayName_ReturnsNotFound(string operation)
    {
        var service = CreateService(new InMemoryExecutionJobStore(), new InMemoryJobQueue());
        var owner = ApiKeyPrincipal("11111111-1111-1111-1111-111111111111");
        var other = ApiKeyPrincipal("22222222-2222-2222-2222-222222222222");
        var job = await service.SubmitAsync(CreatePlan(), null, null, owner, default);

        Func<Task> act = operation switch
        {
            "cancel" => () => service.CancelAsync(job.OperationId, ScopeFor(CreatePlan()), other, default),
            "result" => () => service.GetResultAsync(job.OperationId, ScopeFor(CreatePlan()), other, default),
            _ => () => service.GetStatusAsync(job.OperationId, ScopeFor(CreatePlan()), other, default)
        };
        await act.Should().ThrowAsync<TileExportNotFoundException>();
        (await service.GetStatusAsync(job.OperationId, ScopeFor(CreatePlan()), owner, default))
            .OperationId.Should().Be(job.OperationId);
    }

    [Theory]
    [Trait("Category", "Unit")]
    [Trait("Tier", "Fast")]
    [InlineData(false, "tenant-a", "tenant-b")]
    [InlineData(true, "tenant-a", "tenant-b")]
    [InlineData(true, "tenant-a", null)]
    [InlineData(false, null, "tenant-b")]
    public async Task JobAccess_DifferentTenant_ReturnsNotFound(bool admin, string? submittedTenant, string? requestTenant)
    {
        var store = new InMemoryExecutionJobStore();
        var service = CreateService(store, new InMemoryJobQueue());
        var owner = TenantPrincipal(Owner, submittedTenant);
        var job = await service.SubmitAsync(CreatePlan(), null, null, owner, default);
        await store.SetAsync(job with
        {
            Audit = job.Audit with
            {
                SubmitterSecurityContext = new Honua.Core.Features.Authorization.Domain.JobSecurityContext(
                Owner, submittedTenant, [], ClaimTypes.Role)
            }
        });
        var caller = TenantPrincipal(Owner, requestTenant);
        if (admin) ((ClaimsIdentity)caller.Identity!).AddClaim(new Claim(ClaimTypes.Role, "admin"));

        Func<Task>[] operations =
        [
            () => service.GetStatusAsync(job.OperationId, ScopeFor(CreatePlan()), caller, default),
            () => service.CancelAsync(job.OperationId, ScopeFor(CreatePlan()), caller, default),
            () => service.GetResultAsync(job.OperationId, ScopeFor(CreatePlan()), caller, default)
        ];
        foreach (var operation in operations)
            await operation.Should().ThrowAsync<TileExportNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task JobAccess_SameSubjectDifferentIssuer_ReturnsNotFound()
    {
        var service = CreateService(new InMemoryExecutionJobStore(), new InMemoryJobQueue());
        var owner = Principal(Owner);
        ((ClaimsIdentity)owner.Identity!).AddClaim(new Claim("iss", "issuer-a"));
        var job = await service.SubmitAsync(CreatePlan(), null, null, owner, default);
        var caller = Principal(Owner);
        ((ClaimsIdentity)caller.Identity!).AddClaim(new Claim("iss", "issuer-b"));

        await FluentActions.Awaiting(() => service.GetStatusAsync(job.OperationId, ScopeFor(CreatePlan()), caller, default))
            .Should().ThrowAsync<TileExportNotFoundException>();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Submit_NameOnlyIdentity_RefusesSubmission()
    {
        var service = CreateService(new InMemoryExecutionJobStore(), new InMemoryJobQueue());
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "display-name")], "test"));

        await FluentActions.Awaiting(() => service.SubmitAsync(CreatePlan(), null, null, principal, default))
            .Should().ThrowAsync<TileExportValidationException>();
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task Submit_ManagedPrincipalAndSchemaContext_CapturesMarkerAndActiveSchema()
    {
        var store = new InMemoryExecutionJobStore();
        var membership = Substitute.For<IPrincipalMembershipSource>();
        membership.ResolveMembershipAsync(Owner, Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(IsActive: true, Roles: ["viewer"]));
        var schema = Substitute.For<ISchemaContext>();
        schema.CurrentSchema.Returns("tenant_schema_a");
        var service = new TileExportJobService(new TileExportJobServiceDependencies
        {
            TimeProvider = TimeProvider.System,
            StorageOptions = StorageOptions(),
            Logger = NullLogger<TileExportJobService>.Instance,
            JobStore = store,
            JobQueue = new InMemoryJobQueue(),
            PrincipalMembershipSource = membership,
            SchemaContext = schema,
        });

        var job = await service.SubmitAsync(CreatePlan(), null, null, Principal(Owner), default);

        job.Audit.SubmitterSecurityContext!.Claims.Should().Contain(c =>
            c.Type == JobSecurityContextClaimTypes.ManagedMembershipMarker);
        job.Audit.SubmitterSecurityContext.Claims.Should().Contain(c =>
            c.Type == JobSecurityContextClaimTypes.ActiveSchema && c.Value == "tenant_schema_a");
    }

    [UnitTheory]
    [Operation(Operations.Export)]
    [InlineData("raster")]
    [InlineData("features")]
    public async Task GetResult_RestrictedRasterSharesItsNumberWithReadableFeatures_IsForbidden(string firstDataset)
    {
        var store = new InMemoryExecutionJobStore();
        var storage = Substitute.For<ICloudFileStorage>();
        var service = CreateRasterService(store, storage, InOrder(firstDataset, rasterRole: "owner", featureRole: "reader"));
        var plan = CreateRasterPlan();
        var reader = Principal(Owner, "reader");
        var job = await service.SubmitAsync(plan, null, null, reader, default);
        await MarkSucceededAsync(store, job.OperationId, "artifact-key");

        await FluentActions.Awaiting(() => service.GetResultAsync(job.OperationId, ScopeFor(plan), reader, default))
            .Should().ThrowAsync<TileExportForbiddenException>();
        await storage.DidNotReceive().GetPresignedUrlAsync(Arg.Any<string>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    [UnitTheory]
    [Operation(Operations.Export)]
    [InlineData("raster")]
    [InlineData("features")]
    public async Task GetResult_ReadableRasterSharesItsNumberWithRestrictedFeatures_MintsUrl(string firstDataset)
    {
        var store = new InMemoryExecutionJobStore();
        var storage = Substitute.For<ICloudFileStorage>();
        storage.GetMetadataAsync("artifact-key", Arg.Any<CancellationToken>())
            .Returns(StoredArtifact("artifact-key", DateTimeOffset.UtcNow.AddHours(1), 2048));
        storage.GetPresignedUrlAsync("artifact-key", Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns("https://signed.example/raster-artifact");
        var service = CreateRasterService(store, storage, InOrder(firstDataset, rasterRole: "reader", featureRole: "owner"));
        var plan = CreateRasterPlan();
        var reader = Principal(Owner, "reader");
        var job = await service.SubmitAsync(plan, null, null, reader, default);
        await MarkSucceededAsync(store, job.OperationId, "artifact-key");

        var result = await service.GetResultAsync(job.OperationId, ScopeFor(plan), reader, default);

        result.DownloadUrl.Should().Be("https://signed.example/raster-artifact");
    }

    private static (string Dataset, MetadataV2ObjectType Type, string ReaderRole)[] InOrder(string firstDataset, string rasterRole, string featureRole)
    {
        var raster = ("raster", MetadataV2ObjectType.RasterDataset, rasterRole);
        var features = ("features", MetadataV2ObjectType.FeatureDataset, featureRole);
        return firstDataset == raster.Item1 ? [raster, features] : [features, raster];
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task GetResult_MapServiceAddressedByNameAmongSiblingProtocols_ResolvesMapServiceAndMintsUrl()
    {
        var store = new InMemoryExecutionJobStore();
        var storage = Substitute.For<ICloudFileStorage>();
        var expiresAt = DateTimeOffset.UtcNow.AddHours(1);
        storage.GetMetadataAsync("artifact-key", Arg.Any<CancellationToken>())
            .Returns(StoredArtifact("artifact-key", expiresAt, 2048));
        storage.GetPresignedUrlAsync("artifact-key", Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns("https://signed.example/map-artifact");
        var authorizer = Substitute.For<ILayerAccessAuthorizer>();
        authorizer.AuthorizePublicationAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<MetadataV2Layer>(),
                Arg.Any<MetadataV2Object>(),
                Arg.Is<MetadataV2Service?>(svc => svc != null && svc.Metadata.Id == "svc-map-world"),
                AuthorizationOperation.Export,
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Allowed());
        var service = CreateAuthorizedMapService(store, storage, authorizer);
        var plan = CreatePlan();
        var job = await service.SubmitAsync(plan, null, null, Principal(Owner), default);
        await MarkSucceededAsync(store, job.OperationId, "artifact-key");

        var result = await service.GetResultAsync(job.OperationId, ScopeFor(plan), Principal(Owner), default);

        result.DownloadUrl.Should().Be("https://signed.example/map-artifact");
        result.SizeBytes.Should().Be(2048);
    }

    [UnitTest]
    [Operation(Operations.Export)]
    public async Task GetResult_CallerLostMapSourceAccess_ThrowsForbiddenBeforeMintingUrl()
    {
        var store = new InMemoryExecutionJobStore();
        var storage = Substitute.For<ICloudFileStorage>();
        var authorizer = Substitute.For<ILayerAccessAuthorizer>();
        authorizer.AuthorizePublicationAsync(
                Arg.Any<ClaimsPrincipal>(),
                Arg.Any<MetadataV2Layer>(),
                Arg.Any<MetadataV2Object>(),
                Arg.Any<MetadataV2Service?>(),
                AuthorizationOperation.Export,
                Arg.Any<CancellationToken>())
            .Returns(AccessDecision.Forbidden("revoked"));
        var service = CreateAuthorizedMapService(store, storage, authorizer);
        var plan = CreatePlan();
        var job = await service.SubmitAsync(plan, null, null, Principal(Owner), default);
        await MarkSucceededAsync(store, job.OperationId, "artifact-key");

        await FluentActions.Awaiting(() => service.GetResultAsync(job.OperationId, ScopeFor(plan), Principal(Owner), default))
            .Should().ThrowAsync<TileExportForbiddenException>();
        await storage.DidNotReceive().GetPresignedUrlAsync(Arg.Any<string>(), Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
    }

    private static TileExportJobPlan CreateRasterPlan()
        => CreatePlan() with
        {
            SourceKind = TileExportSourceKind.Raster,
            ResourceId = "7",
            Source = new TileExportRasterSourceDescriptor(42, "7", "First", null, "fp-1"),
        };

    // A raster and a feature dataset that share storage layer number 7, bound in the given order.
    private static TileExportJobService CreateRasterService(
        InMemoryExecutionJobStore store,
        ICloudFileStorage storage,
        params (string Dataset, MetadataV2ObjectType Type, string ReaderRole)[] datasets)
    {
        var graph = new TestMetadataV2GraphBuilder();
        foreach (var (dataset, type, readerRole) in datasets)
        {
            graph.AddResource(dataset, dataset, type, accessPolicy: new AccessPolicy { AllowedRoles = [readerRole] })
                .AddStorageBinding($"binding-{dataset}", dataset, dataset, storageLayerId: 7);
        }

        var services = new ServiceCollection()
            .AddSingleton<IMetadataV2GraphProvider>(graph.BuildProvider())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .BuildServiceProvider();
        return new TileExportJobService(new TileExportJobServiceDependencies
        {
            TimeProvider = TimeProvider.System,
            StorageOptions = StorageOptions(),
            Logger = NullLogger<TileExportJobService>.Instance,
            JobStore = store,
            JobQueue = new InMemoryJobQueue(),
            Storage = storage,
            LayerAccessAuthorizer = new LayerAccessAuthorizer(
                new HttpContextAccessor { HttpContext = new DefaultHttpContext { RequestServices = services } },
                services.GetRequiredService<IServiceScopeFactory>()),
        });
    }

    private static TileExportJobService CreateAuthorizedMapService(
        InMemoryExecutionJobStore store,
        ICloudFileStorage storage,
        ILayerAccessAuthorizer authorizer)
        => new(new TileExportJobServiceDependencies
        {
            TimeProvider = TimeProvider.System,
            StorageOptions = StorageOptions(),
            Logger = NullLogger<TileExportJobService>.Instance,
            JobStore = store,
            JobQueue = new InMemoryJobQueue(),
            Storage = storage,
            LayerAccessAuthorizer = authorizer,
            MetadataGraphProvider = new TestMetadataV2GraphBuilder()
                .AddResource("res-layer-0", "world_layer", MetadataV2ObjectType.FeatureDataset)
                .AddStorageBinding("bind-layer-0", "res-layer-0", "public.world_layer", storageLayerId: 0)
                .AddService("svc-image-world", "world-basemap", protocols: [ServiceProtocols.ImageServer])
                .AddService("svc-map-world", "world-basemap", protocols: [ServiceProtocols.MapServer])
                .AddPublication("pub-map-0", "svc-map-world", "res-layer-0", layerIndex: 0, storageBindingId: "bind-layer-0")
                .BuildProvider(),
        });

}
