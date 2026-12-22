// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using NSubstitute;
using Xunit;

namespace Honua.Core.Tests.Raster.ZarrParser;

public sealed class ZarrRootVersionTests
{
    private const int MaxCatalogRootVersionLength = 255;

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveAsync_V3Root_UsesZarrJsonIdentity()
    {
        var reader = ReaderWith(new Dictionary<string, CloudObjectMetadata>
        {
            ["cube.zarr/zarr.json"] = new() { SizeBytes = 10, ETag = "\"v3-etag\"" },
            ["cube.zarr/.zgroup"] = new() { SizeBytes = 10, ETag = "\"v2-etag\"" },
        });

        var version = await ZarrRootVersion.ResolveAsync(reader, new ZarrStoreRoot("bucket", "cube.zarr/"));

        version.Should().Be("zarr.json#" + ZarrRootVersion.Digest("|\"v3-etag\""));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveAsync_ConsolidatedV2Root_PrefersZmetadataOverZgroup()
    {
        var reader = ReaderWith(new Dictionary<string, CloudObjectMetadata>
        {
            ["cube.zarr/.zmetadata"] = new() { SizeBytes = 10, Version = "7", ETag = "\"consolidated\"" },
            ["cube.zarr/.zgroup"] = new() { SizeBytes = 10, ETag = "\"group\"" },
        });

        var version = await ZarrRootVersion.ResolveAsync(reader, new ZarrStoreRoot("bucket", "cube.zarr"));

        version.Should().Be(".zmetadata#" + ZarrRootVersion.Digest("7|\"consolidated\""));
        version!.Length.Should().BeLessThanOrEqualTo(MaxCatalogRootVersionLength);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveAsync_RootWithoutVersionOrMetadata_ReturnsNull()
    {
        var unversioned = ReaderWith(new Dictionary<string, CloudObjectMetadata>
        {
            ["cube.zarr/.zgroup"] = new() { SizeBytes = 10 },
        });
        var missing = ReaderWith([]);

        (await ZarrRootVersion.ResolveAsync(unversioned, new ZarrStoreRoot("bucket", "cube.zarr"))).Should().BeNull();
        (await ZarrRootVersion.ResolveAsync(missing, new ZarrStoreRoot("bucket", "cube.zarr"))).Should().BeNull();
    }

    private static ICloudRangeReader ReaderWith(Dictionary<string, CloudObjectMetadata> objects)
    {
        var reader = Substitute.For<ICloudRangeReader>();
        reader.GetObjectMetadataAsync("bucket", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => objects.TryGetValue(call.ArgAt<string>(1), out var metadata)
                ? Task.FromResult(metadata)
                : Task.FromException<CloudObjectMetadata>(new FileNotFoundException(call.ArgAt<string>(1))));
        return reader;
    }
}
