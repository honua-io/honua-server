// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.MultiTenancy;
using Honua.Server.Features.Protocols.Rasters.CogArtifacts;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Export)]
[SecurityTest]
public sealed class CogArtifactTenantIsolationTests
{
    private const int SharedLayerId = 1;
    private const long SharedRasterId = 1;

    [UnitTest]
    public async Task PublishAsync_SchemaPerTenantCollidingIds_UsesDistinctKeysAndPreventsCrossTenantRead()
    {
        var objects = new Dictionary<string, (CloudFile File, byte[] Bytes)>(StringComparer.Ordinal);
        var storage = CreateInMemoryStorage(objects);
        var bytesA = Encoding.UTF8.GetBytes("II*\0tenant-a-cog-bytes");
        var bytesB = Encoding.UTF8.GetBytes("II*\0tenant-b-cog-bytes");
        var graph = BuildGraph(tenantId: null);

        var serviceA = CreateService(new CogServiceSetup(storage, graph, bytesA) { TenantId = "tenant-a", SchemaName = "tenant_a", SchemaRoutingEnabled = true });
        var serviceB = CreateService(new CogServiceSetup(storage, graph, bytesB) { TenantId = "tenant-b", SchemaName = "tenant_b", SchemaRoutingEnabled = true });

        var sourceA = await serviceA.ResolveSourceAsync(SharedLayerId, CancellationToken.None);
        var sourceB = await serviceB.ResolveSourceAsync(SharedLayerId, CancellationToken.None);
        sourceA.Should().NotBeNull();
        sourceB.Should().NotBeNull();

        var publishedA = await serviceA.PublishAsync(sourceA!, CancellationToken.None);
        var publishedB = await serviceB.PublishAsync(sourceB!, CancellationToken.None);

        publishedA.Status.Should().Be(CogArtifactPublishStatus.Published);
        publishedB.Status.Should().Be(CogArtifactPublishStatus.Published);
        publishedA.Descriptor!.ArtifactId.Should().StartWith("cog/scoped/");
        publishedB.Descriptor!.ArtifactId.Should().StartWith("cog/scoped/");
        publishedA.Descriptor.ArtifactId.Should().NotBe(publishedB.Descriptor.ArtifactId);

        objects[publishedA.Descriptor.ArtifactId].Bytes.Should().Equal(bytesA);
        objects[publishedB.Descriptor.ArtifactId].Bytes.Should().Equal(bytesB);

        (await serviceA.ResolvePublishedAsync(publishedA.Descriptor.ArtifactId, CancellationToken.None)).Should().NotBeNull();
        (await serviceB.ResolvePublishedAsync(publishedB.Descriptor.ArtifactId, CancellationToken.None)).Should().NotBeNull();
        (await serviceB.ResolvePublishedAsync(publishedA.Descriptor.ArtifactId, CancellationToken.None)).Should().BeNull();
        (await serviceA.ResolvePublishedAsync(publishedB.Descriptor.ArtifactId, CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public async Task ResolveSourceAndLegacyKey_SharedSchemaMultiTenant_IsolatesTenantsWhilePreservingLegacyReadCompat()
    {
        var storage = CreateInMemoryStorage(new Dictionary<string, (CloudFile File, byte[] Bytes)>(StringComparer.Ordinal));
        var bytesA = Encoding.UTF8.GetBytes("II*\0legacy-tenant-a-cog");
        var graph = BuildGraph(tenantId: "tenant-a");

        var singleTenantPublisher = CreateService(new CogServiceSetup(storage, BuildGraph(tenantId: null), bytesA)
        { MultiTenancyEnabled = false });
        var legacySource = await singleTenantPublisher.ResolveSourceAsync(SharedLayerId, CancellationToken.None);
        var legacyPublished = await singleTenantPublisher.PublishAsync(legacySource!, CancellationToken.None);
        legacyPublished.Descriptor!.ArtifactId.Should().Be($"cog/{SharedLayerId}/{SharedRasterId}.tif");

        var tenantAService = CreateService(new CogServiceSetup(storage, graph, bytesA) { TenantId = "tenant-a" });
        var tenantBService = CreateService(new CogServiceSetup(storage, graph, bytesA) { TenantId = "tenant-b" });

        (await tenantBService.ResolveSourceAsync(SharedLayerId, CancellationToken.None)).Should().BeNull();
        (await tenantBService.ResolvePublishedAsync(legacyPublished.Descriptor.ArtifactId, CancellationToken.None)).Should().BeNull();
        (await tenantAService.ResolvePublishedAsync(legacyPublished.Descriptor.ArtifactId, CancellationToken.None)).Should().NotBeNull();

        var locatorA = new CogArtifactLocator(tenantAService, CreateRasterStore(bytesA));
        var located = await locatorA.TryResolveAsync(SharedLayerId, CancellationToken.None);
        located.Should().NotBeNull();
        located!.Href.Should().Be(CogArtifactService.ProxyRoutePrefix + legacyPublished.Descriptor.ArtifactId);
    }

    [UnitTest]
    public async Task ResolvePublishedAsync_SchemaRoutingEnabled_RejectsUnscopedLegacyKey()
    {
        var storage = CreateInMemoryStorage(new Dictionary<string, (CloudFile File, byte[] Bytes)>(StringComparer.Ordinal));
        var bytes = Encoding.UTF8.GetBytes("II*\0unscoped-legacy-cog");
        var graph = BuildGraph(tenantId: null);

        var singleTenant = CreateService(new CogServiceSetup(storage, graph, bytes) { MultiTenancyEnabled = false });
        var source = await singleTenant.ResolveSourceAsync(SharedLayerId, CancellationToken.None);
        var legacy = await singleTenant.PublishAsync(source!, CancellationToken.None);

        var routedService = CreateService(new CogServiceSetup(storage, graph, bytes) { TenantId = "tenant-a", SchemaName = "tenant_a", SchemaRoutingEnabled = true });

        (await routedService.ResolvePublishedAsync(legacy.Descriptor!.ArtifactId, CancellationToken.None)).Should().BeNull();
    }

    private sealed record CogServiceSetup(
        ICloudFileStorage Storage,
        MetadataV2Graph Graph,
        byte[] CogBytes)
    {
        public string? TenantId { get; init; }
        public string? SchemaName { get; init; }
        public bool MultiTenancyEnabled { get; init; } = true;
        public bool SchemaRoutingEnabled { get; init; }
    }

    private static CogArtifactService CreateService(CogServiceSetup setup)
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.TenantId.Returns(setup.TenantId);
        var schemaContext = Substitute.For<ISchemaContext>();
        schemaContext.CurrentSchema.Returns(setup.SchemaName);
        var services = new ServiceCollection()
            .AddSingleton(CreateRasterStore(setup.CogBytes))
            .AddSingleton(setup.Storage)
            .AddSingleton<Honua.Core.Features.Metadata.Abstractions.IMetadataV2GraphProvider>(new TestMetadataV2GraphProvider(setup.Graph))
            .AddSingleton<Microsoft.Extensions.Logging.ILogger<CogArtifactService>>(NullLogger<CogArtifactService>.Instance)
            .AddSingleton(tenantContext)
            .AddSingleton(schemaContext)
            .AddSingleton(Options.Create(new TenantContextOptions { Enabled = setup.MultiTenancyEnabled }))
            .AddSingleton(Options.Create(new TenantSchemaOptions { Enabled = setup.SchemaRoutingEnabled }))
            .BuildServiceProvider();
        return new CogArtifactService(services);
    }

    private static IRasterStore CreateRasterStore(byte[] bytes)
    {
        var store = Substitute.For<IRasterStore>();
        store.GetPrimaryRasterInfoAsync(SharedLayerId, Arg.Any<CancellationToken>())
            .Returns(new RasterInfo
            {
                Id = SharedRasterId,
                LayerId = SharedLayerId,
                Name = "primary",
                Width = 16,
                Height = 16,
                BandCount = 1,
                Srid = 4326,
                PixelType = "32BF",
            });
        store.ExportImageAsync(SharedLayerId, SharedRasterId, Arg.Any<RasterQuery>(), Arg.Any<CancellationToken>())
            .Returns(new RasterResult
            {
                Data = bytes,
                ContentType = "image/tiff",
                Width = 16,
                Height = 16,
                Srid = 4326,
                BandCount = 1,
            });
        return store;
    }

    private static MetadataV2Graph BuildGraph(string? tenantId)
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var allowAnon = new AccessPolicy { AllowAnonymous = true };
        return new MetadataV2Graph
        {
            Revision = 1,
            Services = [new MetadataV2Service { Metadata = new() { Id = "svc-cog", Name = "svc-cog", Tenant = tenantId }, Protocols = [ServiceProtocols.OgcApiMaps], AccessPolicy = allowAnon, Status = active }],
            Resources = [new MetadataV2Object { Metadata = new() { Id = "res-cog", Name = "cog_layer", Tenant = tenantId }, Type = MetadataV2ObjectType.RasterDataset, AccessPolicy = allowAnon, Status = active, StorageBindingIds = ["bind-cog"], PrimaryStorageBindingId = "bind-cog" }],
            StorageBindings = [new MetadataV2StorageBinding { Metadata = new() { Id = "bind-cog", Name = "bind-cog" }, ObjectId = "res-cog", StorageType = MetadataV2StorageType.RelationalTable, Locator = "cog.primary", StorageLayerId = SharedLayerId, Status = active }],
            Publications = [new MetadataV2Layer { Metadata = new() { Id = "pub-cog", Name = "0", Tenant = tenantId }, ServiceId = "svc-cog", ObjectId = "res-cog", StorageBindingId = "bind-cog", LayerTypeValue = MetadataV2LayerType.OgcCollection, LayerIndex = 0, IsPrimary = true, Status = active }],
        };
    }

    private static ICloudFileStorage CreateInMemoryStorage(Dictionary<string, (CloudFile File, byte[] Bytes)> objects)
    {
        var storage = Substitute.For<ICloudFileStorage>();
        storage.Provider.Returns(CloudStorageProvider.Local);
        storage.UploadAsync(Arg.Any<FileUploadRequest>(), Arg.Any<CancellationToken>())
            .Returns(call => StoreInMemoryUploadAsync(objects, call.Arg<FileUploadRequest>(), call.Arg<CancellationToken>()));
        storage.GetMetadataAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(objects.TryGetValue(call.Arg<string>(), out var entry) ? entry.File : null));
        storage.ExistsAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(objects.ContainsKey(call.Arg<string>())));
        storage.DownloadAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<Stream?>(objects.TryGetValue(call.Arg<string>(), out var entry) ? new MemoryStream(entry.Bytes, writable: false) : null));
        storage.DownloadBytesAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult<byte[]?>(objects.TryGetValue(call.Arg<string>(), out var entry) ? entry.Bytes : null));
        storage.DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(objects.Remove(call.Arg<string>())));
        return storage;
    }

    private static async Task<UploadResult> StoreInMemoryUploadAsync(
        Dictionary<string, (CloudFile File, byte[] Bytes)> objects, FileUploadRequest request, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        await request.Content.CopyToAsync(ms, ct).ConfigureAwait(false);
        var bytes = ms.ToArray();
        var key = request.ObjectKeyOverride ?? request.FileName;
        var file = new CloudFile
        {
            FileId = key,
            FileName = request.FileName,
            ContentType = request.ContentType,
            SizeBytes = bytes.LongLength,
            StoragePath = key,
            Provider = CloudStorageProvider.Local,
            UploadedAt = DateTimeOffset.UtcNow,
            Metadata = request.Metadata ?? ImmutableDictionary<string, string>.Empty,
        };
        objects[key] = (file, bytes);
        return UploadResult.CreateSuccess(file);
    }
}
