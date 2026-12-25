// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Scene.Domain;
using Honua.Scene;
using Honua.Scene.Assets;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

public sealed class SceneTilesetJsonLimitTests : IDisposable
{
    private const long Mebibyte = 1024 * 1024;
    private const string TokenLimit = "The JSON of a scene can hold at most 2,000,000 names, values and brackets.";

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
    public async Task TryReadAsync_TilesetOverTheJsonLimit_HasNoRange()
    {
        WriteTilesetWithChildren(SceneJsonBudget.MaxTokens / 2);

        (await TilesetVerticalRange.TryReadAsync(Scene, CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public async Task TryReadAsync_TilesetOfALargeCity_ReadsTheRootRegion()
    {
        WriteTilesetWithChildren(100_000);

        (await TilesetVerticalRange.TryReadAsync(Scene, CancellationToken.None)).Should().Be(new TilesetVerticalRange(-5, 120));
    }

    [UnitTheory]
    [InlineData("""{"root":{"boundingVolume":{"region":[0,0,1,1,9,2]}}}""")]
    [InlineData("""{"root":{"boundingVolume":{"region":[0,0,1,1]}}}""")]
    [InlineData("""{"root":{"boundingVolume":{"box":[0,0,0,1,0,0,0,1,0,0,0,1]}}}""")]
    [InlineData("""{"root":{"boundingVolume":{"region":"none"}}}""")]
    [InlineData("[]")]
    [InlineData("{")]
    public async Task TryReadAsync_NoUsableRegion_HasNoRange(string tileset)
    {
        WriteTileset(tileset);

        (await TilesetVerticalRange.TryReadAsync(Scene, CancellationToken.None)).Should().BeNull();
    }

    [UnitTest]
    public void TryBuildNodePages_TilesetOverTheJsonLimit_IsRefusedBeforeItIsParsed()
    {
        WriteTilesetWithChildren(SceneJsonBudget.MaxTokens / 2);
        var before = GC.GetAllocatedBytesForCurrentThread();

        I3sNodeStore.TryBuildNodePages(Scene, out _).Should().BeFalse();

        (GC.GetAllocatedBytesForCurrentThread() - before).Should().BeLessThan(10 * Mebibyte);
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

    private void WriteTileset(string json) => File.WriteAllText(Path.Join(_root, "tileset.json"), json);

    private void WriteTilesetWithChildren(int children)
        => WriteTileset("""{"asset":{"version":"1.1"},"root":{"boundingVolume":{"region":[-2.2,0.6,-2.1,0.7,-5,120]},"children":["""
            + string.Join(',', Enumerable.Repeat("{}", children)) + "]}}");
}
