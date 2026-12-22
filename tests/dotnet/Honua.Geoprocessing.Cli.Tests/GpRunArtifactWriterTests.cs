// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Geoprocessing.Execution;
using NetTopologySuite.Features;
using NetTopologySuite.Geometries;
using Xunit;

namespace Honua.Geoprocessing.Cli.Tests;

[Trait("Tier", "Fast")]
public sealed class GpRunArtifactWriterTests
{
    private const int WebMercator = 3857;
    private const int Utm10North = 32610;

    [Fact]
    public async Task WriteAsync_ProjectedFeatureStream_KeepsItsSpatialReference()
    {
        var written = await WriteStreamAndReadBackAsync(WebMercator, WebMercator);

        written.Select(feature => feature.Geometry.SRID).Should().Equal(WebMercator, WebMercator);
    }

    [Fact]
    public async Task WriteAsync_FeatureStreamWithMixedSpatialReferences_KeepsEachFeaturesOwn()
    {
        var written = await WriteStreamAndReadBackAsync(WebMercator, Utm10North);

        written.Select(feature => feature.Geometry.SRID).Should().Equal(WebMercator, Utm10North);
    }

    [Theory]
    [InlineData("data:text/plain,test", "test")]
    [InlineData("data:text/plain,hello%20world", "hello world")]
    [InlineData("data:text/plain;charset=base64-foo,test", "test")]
    [InlineData("data:text/plain;base64,dGVzdA==", "test")]
    [InlineData("DATA:text/plain;BASE64,dGVzdA==", "test")]
    [InlineData("data:text/plain;charset=utf-8; base64,dGVzdA==", "test")]
    public void DecodeInlineArtifact_RespectsDataUriBase64Parameter(string artifact, string expected)
    {
        var bytes = GpRunArtifactWriter.DecodeInlineArtifact(artifact);

        System.Text.Encoding.UTF8.GetString(bytes).Should().Be(expected);
    }

    [Fact]
    public void DecodeInlineArtifact_InvalidBase64_FallsBackToRawUtf8()
    {
        const string malformed = "data:text/plain;base64,not-valid-base64!!!";

        var bytes = GpRunArtifactWriter.DecodeInlineArtifact(malformed);

        System.Text.Encoding.UTF8.GetString(bytes).Should().Be(malformed);
    }

    private static async Task<FeatureCollection> WriteStreamAndReadBackAsync(params int[] srids)
    {
        var root = Path.Join(Path.GetTempPath(), $"gp-cli-stream-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var features = srids.Select(IFeature (srid) => new Feature(
                new Point(500_000, 4_000_000) { SRID = srid }, new AttributesTable { { "srid", srid } }));
            var reference = await FeatureStreamArtifact.WriteStreamAsync(
                FeatureStreamArtifact.AllocateSpillPath(root, "operation", "process"),
                FeatureStreamArtifact.ToAsync(features),
                CancellationToken.None);
            var outPath = Path.Join(root, "out.geojson");

            var outcome = await GpRunArtifactWriter.WriteAsync(reference, outPath, root);

            outcome.Error.Should().BeNull();
            FeatureCollectionArtifact.TryParseJson(await File.ReadAllTextAsync(outPath), out var written, out var error)
                .Should().BeTrue(error);
            return written;
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
