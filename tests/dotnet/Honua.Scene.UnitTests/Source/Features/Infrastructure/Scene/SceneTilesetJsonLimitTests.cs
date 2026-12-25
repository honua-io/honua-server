// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Scene.Domain;
using Honua.Scene;
using Honua.Scene.Assets;
using Honua.TestKit.Attributes;
using Honua.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed class SceneTilesetJsonLimitTests : IDisposable
{
    private const long Mebibyte = 1024 * 1024;
    private const string TokenLimit = "The JSON of a scene can hold at most 2,000,000 names, values and brackets.";

    private const int CityTiles = 200_000;
    private const string RootRegion = "\"boundingVolume\":{\"region\":[-2.2,0.6,-2.1,0.7,-5,120]}";

    private static readonly TilesetVerticalRange RootRange = new(-5, 120);

    private readonly RecordingLogger<TilesetVerticalRange> _logger = new();
    private readonly string _root = Directory.CreateTempSubdirectory("honua-tileset-json-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [UnitTest]
    public void Parse_DocumentsOverTheLimitTogether_AreRefused()
    {
        var budget = new SceneJsonBudget(CancellationToken.None);
        var half = Encoding.UTF8.GetBytes("[" + string.Join(',', Enumerable.Repeat("1", (SceneJsonBudget.MaxTokens / 2) - 2)) + "]");

        budget.Parse(half).Dispose();
        budget.Parse(half).Dispose();
        var act = () => budget.Parse("[1,2,3]"u8.ToArray());

        act.Should().Throw<InvalidDataException>().WithMessage(TokenLimit);
    }

    [UnitTest]
    public void Parse_Cancelled_StopsCounting()
    {
        var json = Encoding.UTF8.GetBytes("[" + string.Join(',', Enumerable.Repeat("1", 10_000)) + "]");

        var act = () => new SceneJsonBudget(new CancellationToken(canceled: true)).Parse(json);

        act.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public void ReadFile_OverTheSizeLimit_IsRefusedBeforeItIsRead()
    {
        var path = Path.Join(_root, "large.json");
        using (var file = File.Create(path))
        {
            file.SetLength(SceneJsonBudget.MaxFileBytes + 1L);
        }

        var before = GC.GetAllocatedBytesForCurrentThread();
        var act = () => SceneJsonBudget.ReadFile(path);

        act.Should().Throw<InvalidDataException>().WithMessage("*at most 32 MiB*");
        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(Mebibyte);
    }

    [UnitTest]
    public async Task TryReadAsync_CityOf200000Tiles_ReadsTheRootRegion()
    {
        WriteCityTileset($"{RootRegion},{Children(CityTiles)}");

        (await ReadRangeAsync()).Should().Be(RootRange);
    }

    [UnitTest]
    public async Task TryReadAsync_ChildrenBeforeTheRootRegion_ReadsTheRootRegion()
    {
        WriteCityTileset($"{Children(CityTiles)},{RootRegion}");

        (await ReadRangeAsync()).Should().Be(RootRange);
    }

    [UnitTest]
    public void RootRegionReader_FileSplitAtAnyByte_FindsTheRootRegion()
    {
        var json = """{"asset":{"version":"1.1"},"r\u006fot":{"children":[{}],"boundingVolume":{"region":[-2.2,0.6,-2.1,0.7,-5,120]}}}"""u8;
        for (var split = 0; split <= json.Length; split++)
        {
            var reader = new RootRegionReader();
            var consumed = reader.Read(json[..split]);
            reader.ReadLast(json[consumed..]);

            reader.Range.Should().Be(RootRange, "the file is split at byte {0}", split);
        }
    }

    [UnitTest]
    public async Task TryReadAsync_ValueLongerThanOneBlock_ReadsTheRootRegion()
    {
        WriteTileset("\uFEFF" + $$$"""{"extras":"{{{new string('x', 300_000)}}}","root":{{{{RootRegion}}}}}""");

        (await ReadRangeAsync()).Should().Be(RootRange);
    }

    [UnitTest]
    public async Task TryReadAsync_ValueOverTheLimit_HasNoRangeAndLogsTheLimit()
    {
        WriteTileset($$$"""{"extras":"{{{new string('x', TilesetVerticalRange.MaxTokenBytes)}}}","root":{{{{RootRegion}}}}}""");

        (await ReadRangeAsync()).Should().BeNull();
        _logger.Messages.Should().ContainSingle().Which.Should().Contain("scene-1").And.Contain("at most 1 MiB");
    }

    [UnitTest]
    public async Task TryReadAsync_FileOverTheLimit_HasNoRangeAndLogsTheLimit()
    {
        WriteTileset($$$"""{"root":{{{{RootRegion}}}}}""");
        using (var file = File.OpenWrite(TilesetPath))
        {
            file.SetLength(TilesetVerticalRange.MaxFileBytes + 1);
        }

        (await ReadRangeAsync()).Should().BeNull();
        _logger.Messages.Should().ContainSingle().Which.Should().Contain("scene-1").And.Contain("at most 128 MiB");
    }

    [UnitTest]
    public async Task TryReadAsync_Cancelled_Stops()
    {
        WriteTileset($$$"""{"root":{{{{RootRegion}}}}}""");

        var act = () => TilesetVerticalRange.TryReadAsync(Scene, _logger, new CancellationToken(canceled: true));

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTheory]
    [InlineData("""{"root":{"boundingVolume":{"region":[0,0,1,1,9,2]}}}""")]
    [InlineData("""{"root":{"boundingVolume":{"region":[0,0,1,1]}}}""")]
    [InlineData("""{"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]}}}""")]
    [InlineData("""{"root":{"boundingVolume":{"region":"none"}}}""")]
    [InlineData("""{"root":{"children":[{"boundingVolume":{"region":[0,0,1,1,2,9]}}]},"boundingVolume":{"region":[0,0,1,1,2,9]}}""")]
    [InlineData("""{"asset":{"root":{"boundingVolume":{"region":[0,0,1,1,2,9]}}}}""")]
    [InlineData("""{"ro\ud800":1,"root":{"boundingVolume":{"region":[0,0,1,1,2,9]}}}""")]
    [InlineData("[]")]
    [InlineData("{")]
    public async Task TryReadAsync_NoUsableRegion_HasNoRange(string tileset)
    {
        WriteTileset(tileset);

        (await ReadRangeAsync()).Should().BeNull();
    }

    [UnitTest]
    public void ReadNodePages_TilesetOverTheJsonLimit_IsRefusedBeforeItIsParsed()
    {
        WriteTilesetWithChildren(SceneJsonBudget.MaxTokens / 2);
        var before = GC.GetAllocatedBytesForCurrentThread();

        I3sNodeStore.ReadNodePages(Scene, CancellationToken.None).Should().Be(new I3sNodePages([], TokenLimit));

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(10 * Mebibyte);
    }

    [UnitTest]
    public void ReadNodePages_Cancelled_Stops()
    {
        WriteTilesetWithChildren(10_000);

        var act = () => I3sNodeStore.ReadNodePages(Scene, new CancellationToken(canceled: true));

        act.Should().Throw<OperationCanceledException>();
    }

    [UnitTest]
    public async Task GetResourcesAsync_TilesetOverTheJsonLimit_NamesTheLimit()
    {
        WriteTilesetWithChildren(SceneJsonBudget.MaxTokens / 2);
        using var provider = new HostedI3sSceneResourceProvider(
            TimeProvider.System, NullLogger<HostedI3sSceneResourceProvider>.Instance);

        var availability = await provider.GetResourcesAsync(Scene, CancellationToken.None);

        availability.UnavailableReason.Should().Be(TokenLimit);
    }

    private SceneDataset Scene => new() { Id = "scene-1", Name = "Scene 1", AssetRoot = _root, TilesetFileName = "tileset.json" };

    private string TilesetPath => Path.Join(_root, "tileset.json");

    private Task<TilesetVerticalRange?> ReadRangeAsync()
        => TilesetVerticalRange.TryReadAsync(Scene, _logger, CancellationToken.None);

    private void WriteTileset(string json) => File.WriteAllText(TilesetPath, json);

    private void WriteCityTileset(string rootMembers)
        => WriteTileset($$$"""{"asset":{"version":"1.1"},"geometricError":500,"root":{"geometricError":100,"refine":"REPLACE",{{{rootMembers}}}}}""");

    private static string Children(int tiles)
        => "\"children\":[" + string.Join(',', Enumerable.Range(0, tiles).Select(tile => string.Create(CultureInfo.InvariantCulture,
            $$$"""{"boundingVolume":{"box":[{{{tile * 0.75}}},{{{tile * 0.5}}},21.5,48.25,0,0,0,51.75,0,0,0,21.5]},"geometricError":0,"content":{"uri":"tiles/{{{tile}}}.glb"}}"""))) + "]";

    private void WriteTilesetWithChildren(int children)
        => WriteTileset("""{"asset":{"version":"1.1"},"root":{"boundingVolume":{"region":[-2.2,0.6,-2.1,0.7,-5,120]},"children":["""
            + string.Join(',', Enumerable.Repeat("{}", children)) + "]}}");
}
