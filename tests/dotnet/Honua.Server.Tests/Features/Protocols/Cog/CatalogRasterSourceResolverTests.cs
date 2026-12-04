// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Server.Features.Protocols.Cog;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Cog;

public sealed class CatalogRasterSourceResolverTests
{
    [UnitTest]
    public async Task ResolveLayerIdAsync_RasterIdOnly_ReturnsOwningLayerWithoutCloudReader()
    {
        var store = Substitute.For<ICogStore>();
        store.GetAsync(91, Arg.Any<CancellationToken>()).Returns(CreateRegistration(91, layerId: 900));
        await using var services = BuildServices(store, BuildSnapshot((42, 900)));
        var resolver = CreateResolver(services);

        var result = await resolver.ResolveLayerIdAsync(new RasterSourceReference(null, 91));

        result.Should().Be(RasterSourceLayerResolution.Success(900));
    }

    [UnitTest]
    public async Task ResolveLayerIdAsync_MismatchedHintAndUnknownRaster_AreIndistinguishable()
    {
        var store = Substitute.For<ICogStore>();
        store.GetAsync(91, Arg.Any<CancellationToken>()).Returns(CreateRegistration(91, layerId: 900));
        store.GetAsync(404, Arg.Any<CancellationToken>()).Returns((CogRegistration?)null);
        await using var services = BuildServices(store, BuildSnapshot((42, 900)));
        var resolver = CreateResolver(services);

        var mismatched = await resolver.ResolveLayerIdAsync(new RasterSourceReference(7, 91));
        var unknown = await resolver.ResolveLayerIdAsync(new RasterSourceReference(null, 404));

        mismatched.Should().Be(RasterSourceLayerResolution.NotFound());
        unknown.Should().Be(mismatched);
    }

    [UnitTest]
    public async Task ResolveAsync_ProjectsImmutableReferenceWithBoundedHeaderProbe()
    {
        var store = Substitute.For<ICogStore>();
        store.GetAsync(91, Arg.Any<CancellationToken>()).Returns(CreateRegistration(91, layerId: 900));
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);
        reader.GetObjectMetadataAsync("test-bucket", "test.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata
            {
                SizeBytes = 9_876_543_210,
                Version = "s3-version-9",
                ETag = "etag-9",
            });
        reader.ReadRangeAsync(
                "test-bucket",
                "test.tif",
                0,
                4096,
                "etag-9",
                Arg.Any<CancellationToken>())
            .Returns(BuildMinimalTiffHeader(width: 4096, height: 2048, bands: 3, bitsPerSample: 16));
        await using var services = BuildServices(store, BuildSnapshot((42, 900)), reader);
        var resolver = CreateResolver(services);

        var result = await resolver.ResolveAsync(new RasterSourceReference(900, 91));

        result.Found.Should().BeTrue();
        var descriptor = result.Descriptor.Should().BeOfType<ObjectStoreCogRasterSourceDescriptor>().Subject;
        descriptor.Provider.Should().Be(CloudStorageProvider.AwsS3);
        descriptor.StoreReference.Should().Be("test-bucket");
        descriptor.ObjectKey.Should().Be("test.tif");
        descriptor.Version.Should().Be("s3-version-9");
        descriptor.Content.SizeBytes.Should().Be(9_876_543_210);
        descriptor.DeclaredDimensions.Should().Be(new RasterSourceDimensions(4096, 2048, 3, 16));
        descriptor.DeclaredPixelScale.Should().Be(new RasterSourcePixelScale(1d, 1d));
        await reader.Received(1).ReadRangeAsync(
            "test-bucket",
            "test.tif",
            0,
            4096,
            "etag-9",
            Arg.Any<CancellationToken>());
        await reader.DidNotReceiveWithAnyArgs().ReadRangeAsync(
            default!, default!, default, default, default(CancellationToken));
        await reader.DidNotReceiveWithAnyArgs().ReadRangeStreamAsync(default!, default!, default, default, default);
    }

    [UnitTest]
    public async Task ResolveAsync_HeaderExceedingProbeCap_FailsClosedWithoutObjectStream()
    {
        var store = Substitute.For<ICogStore>();
        store.GetAsync(91, Arg.Any<CancellationToken>()).Returns(CreateRegistration(91, layerId: 900));
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);
        reader.GetObjectMetadataAsync("test-bucket", "test.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata
            {
                SizeBytes = 9_876_543_210,
                Version = "s3-version-9",
                ETag = "etag-9",
            });
        reader.ReadRangeAsync(
                "test-bucket",
                "test.tif",
                0,
                4096,
                "etag-9",
                Arg.Any<CancellationToken>())
            .Returns(BuildOversizedIfdHeader());
        await using var services = BuildServices(store, BuildSnapshot((42, 900)), reader);
        var resolver = CreateResolver(services);

        var result = await resolver.ResolveAsync(new RasterSourceReference(900, 91));

        result.Found.Should().BeFalse();
        result.FailureReason.Should().Contain("could not be bounded");
        await reader.Received(1).ReadRangeAsync(
            "test-bucket",
            "test.tif",
            0,
            4096,
            "etag-9",
            Arg.Any<CancellationToken>());
        await reader.DidNotReceiveWithAnyArgs().ReadRangeAsync(
            default!, default!, default, default, default(CancellationToken));
        await reader.DidNotReceiveWithAnyArgs().ReadRangeStreamAsync(default!, default!, default, default, default);
    }

    [UnitTest]
    public async Task ResolveAsync_ObjectChangedAfterMetadataRead_FailsClosed()
    {
        var store = Substitute.For<ICogStore>();
        store.GetAsync(91, Arg.Any<CancellationToken>()).Returns(CreateRegistration(91, layerId: 900));
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);
        reader.GetObjectMetadataAsync("test-bucket", "test.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata
            {
                SizeBytes = 9_876_543_210,
                Version = "s3-version-9",
                ETag = "etag-9",
            });
        reader.ReadRangeAsync(
                "test-bucket",
                "test.tif",
                0,
                4096,
                "etag-9",
                Arg.Any<CancellationToken>())
            .Returns(Task.FromException<byte[]>(
                new InvalidOperationException("object precondition failed")));
        await using var services = BuildServices(store, BuildSnapshot((42, 900)), reader);
        var resolver = CreateResolver(services);

        var result = await resolver.ResolveAsync(new RasterSourceReference(900, 91));

        result.Found.Should().BeFalse();
        result.FailureReason.Should().Contain("could not be bounded");
        await reader.Received(1).ReadRangeAsync(
            "test-bucket",
            "test.tif",
            0,
            4096,
            "etag-9",
            Arg.Any<CancellationToken>());
        await reader.DidNotReceiveWithAnyArgs().ReadRangeAsync(
            default!, default!, default, default, default(CancellationToken));
    }

    [UnitTest]
    public async Task ResolveAsync_DeclaredHugeDecodedGrid_FailsClosedWithoutMaterializing()
    {
        var store = Substitute.For<ICogStore>();
        store.GetAsync(91, Arg.Any<CancellationToken>()).Returns(CreateRegistration(91, layerId: 900));
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);
        reader.GetObjectMetadataAsync("test-bucket", "test.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata
            {
                SizeBytes = 4_096,
                Version = "s3-version-9",
                ETag = "etag-9",
            });
        reader.ReadRangeAsync(
                "test-bucket",
                "test.tif",
                0,
                4096,
                "etag-9",
                Arg.Any<CancellationToken>())
            // 50000 x 50000 x 1 band x 8 bits declares a ~2.3 GiB decoded grid from a tiny object.
            .Returns(BuildMinimalTiffHeader(width: 50_000, height: 50_000, bands: 1, bitsPerSample: 8));
        await using var services = BuildServices(store, BuildSnapshot((42, 900)), reader);
        var resolver = CreateResolver(services, maxDecodedRasterBytes: 64L * 1024 * 1024);

        var result = await resolver.ResolveAsync(new RasterSourceReference(900, 91));

        result.Found.Should().BeFalse();
        result.Descriptor.Should().BeNull();
        result.FailureReason.Should().Contain("decoded size");
        // Only the bounded ETag-conditional header probe ran: no unconditional range read and
        // no object stream was ever requested, so nothing was materialized in the web process.
        await reader.DidNotReceiveWithAnyArgs().ReadRangeAsync(
            default!, default!, default, default, default(CancellationToken));
        await reader.DidNotReceiveWithAnyArgs().ReadRangeStreamAsync(default!, default!, default, default, default);
    }

    [UnitTest]
    public async Task ResolveAsync_DecodedSizeProductOverflowsLong_FailsClosed()
    {
        var store = Substitute.For<ICogStore>();
        store.GetAsync(91, Arg.Any<CancellationToken>()).Returns(CreateRegistration(91, layerId: 900));
        var reader = Substitute.For<ICloudRangeReader>();
        reader.Provider.Returns(CloudStorageProvider.AwsS3);
        reader.GetObjectMetadataAsync("test-bucket", "test.tif", Arg.Any<CancellationToken>())
            .Returns(new CloudObjectMetadata
            {
                SizeBytes = 4_096,
                Version = "s3-version-10",
                ETag = "etag-10",
            });
        reader.ReadRangeAsync(
                "test-bucket",
                "test.tif",
                0,
                4096,
                "etag-10",
                Arg.Any<CancellationToken>())
            // 3e9 x 3e9 x 4 bands x 8 bits = ~3.6e19 decoded bytes: the unchecked product wraps
            // 64-bit math negative, which would sail under MaxDecodedRasterBytes and defeat the
            // decompression-bomb gate.
            .Returns(BuildMinimalTiffHeader(width: 3_000_000_000, height: 3_000_000_000, bands: 4, bitsPerSample: 8));
        await using var services = BuildServices(store, BuildSnapshot((42, 900)), reader);
        var resolver = CreateResolver(services, maxDecodedRasterBytes: 64L * 1024 * 1024);

        var result = await resolver.ResolveAsync(new RasterSourceReference(900, 91));

        result.Found.Should().BeFalse();
        result.Descriptor.Should().BeNull();
        result.FailureReason.Should().Contain("decoded size");
        await reader.DidNotReceiveWithAnyArgs().ReadRangeStreamAsync(default!, default!, default, default, default);
    }

    [UnitTest]
    public async Task ResolveLayerIdAsync_StorageLayerSelector_QueriesOnlyTheStorageLayer()
    {
        var store = Substitute.For<ICogStore>();
        store.ListByLayerAsync(900, Arg.Any<CancellationToken>())
            .Returns([CreateRegistration(91, layerId: 900)]);
        await using var services = BuildServices(store, BuildSnapshot((42, 900)));
        var resolver = CreateResolver(services);

        var result = await resolver.ResolveLayerIdAsync(new RasterSourceReference(900, null));

        result.Should().Be(RasterSourceLayerResolution.Success(900));
        await store.Received(1).ListByLayerAsync(900, Arg.Any<CancellationToken>());
        await store.DidNotReceive().ListByLayerAsync(42, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ResolveLayerIdAsync_RegistrationKeyedByServiceLayerIndex_IsNotServed()
    {
        var store = Substitute.For<ICogStore>();
        store.GetAsync(91, Arg.Any<CancellationToken>()).Returns(CreateRegistration(91, layerId: 42));
        await using var services = BuildServices(store, BuildSnapshot((42, 900)));
        var resolver = CreateResolver(services);

        var result = await resolver.ResolveLayerIdAsync(new RasterSourceReference(null, 91));

        result.Should().Be(RasterSourceLayerResolution.NotFound());
    }

    [UnitTest]
    public async Task ResolveLayerIdAsync_TwoServicesWithLayerZero_ResolvesByStorageLayerId()
    {
        var store = Substitute.For<ICogStore>();
        store.ListByLayerAsync(900, Arg.Any<CancellationToken>())
            .Returns([CreateRegistration(91, layerId: 900)]);
        await using var services = BuildServices(store, BuildSnapshot((0, 900), (0, 901)));
        var resolver = CreateResolver(services);

        var result = await resolver.ResolveLayerIdAsync(new RasterSourceReference(900, null));

        result.Should().Be(RasterSourceLayerResolution.Success(900));
        await store.Received(1).ListByLayerAsync(900, Arg.Any<CancellationToken>());
        await store.DidNotReceive().ListByLayerAsync(0, Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task ResolveLayerIdAsync_StoragePublishedTwice_FailsClosed()
    {
        var store = Substitute.For<ICogStore>();
        store.GetAsync(91, Arg.Any<CancellationToken>()).Returns(CreateRegistration(91, layerId: 900));
        await using var services = BuildServices(store, BuildSnapshot((42, 900), (43, 900)));
        var resolver = CreateResolver(services);

        var result = await resolver.ResolveLayerIdAsync(new RasterSourceReference(null, 91));

        result.Should().Be(RasterSourceLayerResolution.NotFound());
    }

    [UnitTest]
    public async Task ResolveLayerIdAsync_PublicationIndexSharedWithUnboundLayer_ResolvesByStorageLayer()
    {
        var store = Substitute.For<ICogStore>();
        store.GetAsync(91, Arg.Any<CancellationToken>()).Returns(CreateRegistration(91, layerId: 900));
        await using var services = BuildServices(
            store,
            BuildSnapshot((42, 900), (42, (int?)null)));
        var resolver = CreateResolver(services);

        var result = await resolver.ResolveLayerIdAsync(new RasterSourceReference(null, 91));

        result.Should().Be(RasterSourceLayerResolution.Success(900));
    }

    private static ServiceProvider BuildServices(
        ICogStore store,
        MetadataV2GraphSnapshot snapshot,
        params ICloudRangeReader[] readers)
    {
        var services = new ServiceCollection()
            .AddSingleton(store)
            .AddSingleton<IMetadataV2GraphProvider>(new StubGraphProvider(snapshot));
        foreach (var reader in readers)
        {
            services.AddSingleton(reader);
        }

        return services.BuildServiceProvider();
    }

    private static CatalogRasterSourceResolver CreateResolver(
        ServiceProvider services,
        long? maxDecodedRasterBytes = null)
    {
        var resolverOptions = new CatalogRasterSourceOptions();
        if (maxDecodedRasterBytes is { } cap)
        {
            resolverOptions.MaxDecodedRasterBytes = cap;
        }

        return new CatalogRasterSourceResolver(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(resolverOptions));
    }

    private static MetadataV2GraphSnapshot BuildSnapshot(
        params (int PublicationLayerId, int? StorageLayerId)[] layers)
    {
        var services = layers.Select((_, index) => new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"service-{index}", Name = $"service-{index}" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        }).ToArray();
        var resources = layers.Select((_, index) => new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"resource-{index}", Name = $"resource-{index}" },
            StorageBindingIds = [$"binding-{index}"],
            PrimaryStorageBindingId = $"binding-{index}",
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        }).ToArray();
        var bindings = layers.Select((layer, index) => new MetadataV2StorageBinding
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"binding-{index}", Name = $"binding-{index}" },
            ResourceId = resources[index].Metadata.Id,
            StorageLayerId = layer.StorageLayerId,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        }).ToArray();
        var publications = layers.Select((layer, index) => new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = $"publication-{index}", Name = $"publication-{index}" },
            ServiceId = services[index].Metadata.Id,
            ResourceId = resources[index].Metadata.Id,
            StorageBindingId = bindings[index].Metadata.Id,
            LayerIndex = layer.PublicationLayerId,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
        }).ToArray();

        return new MetadataV2GraphSnapshot(
            new MetadataV2Graph
            {
                Revision = 1,
                Services = services,
                Resources = resources,
                StorageBindings = bindings,
                Publications = publications,
            },
            "\"cog-resolver-tests\"",
            DateTimeOffset.UnixEpoch);
    }

    private static CogRegistration CreateRegistration(long rasterId, int layerId) => new()
    {
        Id = rasterId,
        LayerId = layerId,
        Name = "test-raster",
        Provider = CloudStorageProvider.AwsS3,
        Bucket = "test-bucket",
        ObjectKey = "test.tif",
        CreatedAt = DateTimeOffset.UtcNow,
    };

    private static byte[] BuildMinimalTiffHeader(
        uint width,
        uint height,
        ushort bands,
        ushort bitsPerSample)
    {
        const int ifdOffset = 8;
        const ushort entryCount = 4;
        var bytes = new byte[ifdOffset + 2 + (entryCount * 12) + 4];
        bytes[0] = (byte)'I';
        bytes[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), ifdOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(ifdOffset), entryCount);

        var entryOffset = ifdOffset + 2;
        WriteClassicTiffEntry(bytes, entryOffset, tag: 256, type: 4, value: width);
        WriteClassicTiffEntry(bytes, entryOffset + 12, tag: 257, type: 4, value: height);
        WriteClassicTiffEntry(bytes, entryOffset + 24, tag: 258, type: 3, value: bitsPerSample);
        WriteClassicTiffEntry(bytes, entryOffset + 36, tag: 277, type: 3, value: bands);
        return bytes;
    }

    private static byte[] BuildOversizedIfdHeader()
    {
        const int ifdOffset = 8;
        var bytes = new byte[ifdOffset + sizeof(ushort)];
        bytes[0] = (byte)'I';
        bytes[1] = (byte)'I';
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4), ifdOffset);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(ifdOffset), 6_000);
        return bytes;
    }

    private static void WriteClassicTiffEntry(
        byte[] bytes,
        int offset,
        ushort tag,
        ushort type,
        uint value)
    {
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset), tag);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset + 2), type);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 4), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset + 8), value);
    }

    private sealed class StubGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(
            long revision,
            CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(
                revision == snapshot.Revision ? snapshot : null);
    }
}
