// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Server.Features.Protocols.Zarr;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.Zarr;

[Protocol(TestProtocols.Zarr)]
[Operation(Operations.ZarrAdmin)]
public sealed class InMemoryZarrStoreTests
{
    [UnitTest]
    public async Task InvalidateMetadataIfRootVersionChangedAsync_VersionSequence_DropsMetadataOnlyOnChange()
    {
        var store = new InMemoryZarrStore();
        var created = await store.RegisterAsync(new ZarrRegistrationRequest
        {
            LayerId = 1,
            Name = "versioned",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            RootPath = "cube.zarr"
        });

        (await store.InvalidateMetadataIfRootVersionChangedAsync(created.Id, "v1")).Should().BeTrue();
        await store.UpdateMetadataAsync(created.Id, CreateMetadata());

        (await store.InvalidateMetadataIfRootVersionChangedAsync(created.Id, "v1")).Should().BeFalse();
        var unchanged = await store.GetAsync(created.Id);
        unchanged!.Metadata.Should().NotBeNull();
        unchanged.RootVersion.Should().Be("v1");

        (await store.InvalidateMetadataIfRootVersionChangedAsync(created.Id, "v2")).Should().BeTrue();
        var invalidated = await store.GetAsync(created.Id);
        invalidated!.Metadata.Should().BeNull();
        invalidated.MetadataScannedAt.Should().BeNull();
        invalidated.RootVersion.Should().Be("v2");
    }

    [UnitTest]
    public async Task InvalidateMetadataIfRootVersionChangedAsync_UnknownId_ReturnsFalse()
    {
        var store = new InMemoryZarrStore();

        (await store.InvalidateMetadataIfRootVersionChangedAsync(404, "v1")).Should().BeFalse();
    }

    [UnitTest]
    public async Task UpdateMetadataAsync_WithStaleRootVersion_ReturnsFalseAndPreservesNewerMetadata()
    {
        var store = new InMemoryZarrStore();
        var created = await store.RegisterAsync(new ZarrRegistrationRequest
        {
            LayerId = 1,
            Name = "guarded",
            Provider = CloudStorageProvider.AwsS3,
            Bucket = "bucket",
            RootPath = "guarded.zarr"
        });
        var stale = CreateMetadata() with { PrimaryVariable = "v1" };
        var newer = CreateMetadata() with { PrimaryVariable = "v2" };

        await store.InvalidateMetadataIfRootVersionChangedAsync(created.Id, "v1");
        await store.InvalidateMetadataIfRootVersionChangedAsync(created.Id, "v2");
        (await store.UpdateMetadataAsync(new ZarrMetadataUpdate(created.Id, newer, "v2"))).Should().BeTrue();

        (await store.UpdateMetadataAsync(new ZarrMetadataUpdate(created.Id, stale, "v1"))).Should().BeFalse();
        var loaded = await store.GetAsync(created.Id);
        loaded!.RootVersion.Should().Be("v2");
        loaded.Metadata!.PrimaryVariable.Should().Be("v2");
    }

    private static ZarrStoreMetadata CreateMetadata() => new(
        ZarrFormatVersion.V2,
        4326,
        new RasterExtent { XMin = -180, YMin = -90, XMax = 180, YMax = 90, Srid = 4326 },
        [],
        null,
        "x",
        "y",
        null);
}
