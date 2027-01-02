// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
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

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveAsync_UnconsolidatedV2Store_ChangesVersionWhenArrayZarrayOrZattrsETagChanges()
    {
        var rootAttrs = Encoding.UTF8.GetBytes("""{"variables":["temp","pressure"]}""");
        var objects = new Dictionary<string, (CloudObjectMetadata Meta, byte[]? Body)>
        {
            ["cube.zarr/.zgroup"] = (new CloudObjectMetadata { SizeBytes = 18, ETag = "\"group-static\"" }, null),
            ["cube.zarr/.zattrs"] = (new CloudObjectMetadata { SizeBytes = rootAttrs.Length, ETag = "\"root-attrs-1\"" }, rootAttrs),
            ["cube.zarr/temp/.zarray"] = (new CloudObjectMetadata { SizeBytes = 64, ETag = "\"temp-arr-1\"" }, null),
            ["cube.zarr/temp/.zattrs"] = (new CloudObjectMetadata { SizeBytes = 24, ETag = "\"temp-attrs-1\"" }, null),
            ["cube.zarr/pressure/.zarray"] = (new CloudObjectMetadata { SizeBytes = 64, ETag = "\"pres-arr-1\"" }, null),
        };
        var root = new ZarrStoreRoot("bucket", "cube.zarr");

        var initial = await ZarrRootVersion.ResolveAsync(ReaderWithBodies(objects), root);

        objects["cube.zarr/temp/.zarray"] = (new CloudObjectMetadata { SizeBytes = 64, ETag = "\"temp-arr-2\"" }, null);
        var afterArrayRewrite = await ZarrRootVersion.ResolveAsync(ReaderWithBodies(objects), root);

        objects["cube.zarr/temp/.zattrs"] = (new CloudObjectMetadata { SizeBytes = 24, ETag = "\"temp-attrs-2\"" }, null);
        var afterAttrsRewrite = await ZarrRootVersion.ResolveAsync(ReaderWithBodies(objects), root);

        initial.Should().NotBeNull();
        afterArrayRewrite.Should().NotBeNull().And.NotBe(initial);
        afterAttrsRewrite.Should().NotBeNull().And.NotBe(afterArrayRewrite).And.NotBe(initial);
        afterArrayRewrite!.Length.Should().BeLessThanOrEqualTo(MaxCatalogRootVersionLength);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveAsync_UnconsolidatedV2SingleArrayStore_ChangesVersionWhenRootZarrayChanges()
    {
        var objects = new Dictionary<string, (CloudObjectMetadata Meta, byte[]? Body)>
        {
            ["cube.zarr/.zgroup"] = (new CloudObjectMetadata { SizeBytes = 18, ETag = "\"group-static\"" }, null),
            ["cube.zarr/.zarray"] = (new CloudObjectMetadata { SizeBytes = 64, ETag = "\"single-arr-1\"" }, null),
        };
        var root = new ZarrStoreRoot("bucket", "cube.zarr");

        var initial = await ZarrRootVersion.ResolveAsync(ReaderWithBodies(objects), root);

        objects["cube.zarr/.zarray"] = (new CloudObjectMetadata { SizeBytes = 64, ETag = "\"single-arr-2\"" }, null);
        var rewritten = await ZarrRootVersion.ResolveAsync(ReaderWithBodies(objects), root);

        initial.Should().NotBeNull();
        rewritten.Should().NotBeNull().And.NotBe(initial);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveAsync_UnconsolidatedV2Multiscale_ChangesVersionWhenALevelArrayChanges()
    {
        var rootAttrs = Encoding.UTF8.GetBytes("""{"multiscales":{"layout":[{"asset":"0"},{"asset":"1"}]}}""");
        var levelAttrs = Encoding.UTF8.GetBytes("""{"variables":["temp"]}""");
        var objects = new Dictionary<string, (CloudObjectMetadata Meta, byte[]? Body)>
        {
            ["cube.zarr/.zgroup"] = (new CloudObjectMetadata { SizeBytes = 18, ETag = "\"group-static\"" }, null),
            ["cube.zarr/.zattrs"] = (new CloudObjectMetadata { SizeBytes = rootAttrs.Length, ETag = "\"root-attrs\"" }, rootAttrs),
            ["cube.zarr/0/.zattrs"] = (new CloudObjectMetadata { SizeBytes = levelAttrs.Length, ETag = "\"level-0\"" }, levelAttrs),
            ["cube.zarr/1/.zattrs"] = (new CloudObjectMetadata { SizeBytes = levelAttrs.Length, ETag = "\"level-1\"" }, levelAttrs),
            ["cube.zarr/0/temp/.zarray"] = (new CloudObjectMetadata { SizeBytes = 64, ETag = "\"temp-0\"" }, null),
            ["cube.zarr/1/temp/.zarray"] = (new CloudObjectMetadata { SizeBytes = 64, ETag = "\"temp-1\"" }, null),
        };
        var root = new ZarrStoreRoot("bucket", "cube.zarr");

        var initial = await ZarrRootVersion.ResolveAsync(ReaderWithBodies(objects), root);
        objects["cube.zarr/1/temp/.zarray"] = (new CloudObjectMetadata { SizeBytes = 64, ETag = "\"temp-1-rewritten\"" }, null);
        var rewritten = await ZarrRootVersion.ResolveAsync(ReaderWithBodies(objects), root);

        initial.Should().NotBeNull();
        rewritten.Should().NotBeNull().And.NotBe(initial);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveAsync_UnconsolidatedV2StoreAbovePathLimit_ThrowsInvalidData()
    {
        var names = string.Join(',', Enumerable.Range(0, 2081).Select(index => $"\"v{index}\""));
        var rootAttrs = Encoding.UTF8.GetBytes($$"""{"variables":[{{names}}]}""");
        var objects = new Dictionary<string, (CloudObjectMetadata Meta, byte[]? Body)>
        {
            ["cube.zarr/.zgroup"] = (new CloudObjectMetadata { SizeBytes = 18, ETag = "\"group-static\"" }, null),
            ["cube.zarr/.zattrs"] = (new CloudObjectMetadata { SizeBytes = rootAttrs.Length, ETag = "\"root-attrs\"" }, rootAttrs),
        };

        var resolve = () => ZarrRootVersion.ResolveAsync(ReaderWithBodies(objects), new ZarrStoreRoot("bucket", "cube.zarr"));

        await resolve.Should().ThrowAsync<InvalidDataException>();
    }

    private static ICloudRangeReader ReaderWith(Dictionary<string, CloudObjectMetadata> objects)
        => ReaderWithBodies(objects.ToDictionary(pair => pair.Key, pair => (pair.Value, (byte[]?)null)));

    private static ICloudRangeReader ReaderWithBodies(Dictionary<string, (CloudObjectMetadata Meta, byte[]? Body)> objects)
    {
        var reader = Substitute.For<ICloudRangeReader>();
        reader.GetObjectMetadataAsync("bucket", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => objects.TryGetValue(call.ArgAt<string>(1), out var entry)
                ? Task.FromResult(entry.Meta)
                : Task.FromException<CloudObjectMetadata>(new FileNotFoundException(call.ArgAt<string>(1))));
        reader.GetObjectSizeAsync("bucket", Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => objects.TryGetValue(call.ArgAt<string>(1), out var entry) && entry.Body is not null
                ? Task.FromResult((long)entry.Body.Length)
                : Task.FromException<long>(new FileNotFoundException(call.ArgAt<string>(1))));
        reader.ReadRangeAsync("bucket", Arg.Any<string>(), Arg.Any<long>(), Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(call => objects.TryGetValue(call.ArgAt<string>(1), out var entry) && entry.Body is not null
                ? Task.FromResult(entry.Body)
                : Task.FromException<byte[]>(new FileNotFoundException(call.ArgAt<string>(1))));
        return reader;
    }
}
