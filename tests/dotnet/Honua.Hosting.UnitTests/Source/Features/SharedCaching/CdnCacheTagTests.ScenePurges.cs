// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.SharedCaching;
using Honua.TestKit.Attributes;

namespace Honua.Hosting.UnitTests.Features.SharedCaching;

public sealed partial class CdnCacheTagTests
{
    [UnitTheory]
    [InlineData("/scenes/Downtown/tileset.json", true)]
    [InlineData("/scenes/downtown/tiles/deep/0.b3dm", true)]
    [InlineData("/scenes/downtown/copc", true)]
    [InlineData("/scenes/downtown/SceneServer/layers/0", true)]
    [InlineData("/rest/services/downtown/SceneServer", true)]
    [InlineData("/REST/services/Downtown/SceneServer/layers/0/nodePages/0", true)]
    [InlineData("/rest/services", true)]
    [InlineData("/rest/services/", true)]
    [InlineData("/scenes/downtown-east/tileset.json", false)]
    [InlineData("/rest/services/harbour/SceneServer", false)]
    public async Task InvalidateSceneAsync_TagsEnabled_PurgesEveryAddressOfThatSceneOnly(string path, bool purged)
    {
        var context = SharedCacheTestContexts.GrantedTile(new SharedCacheOptions { CacheTagHeader = TagHeader });
        context.Request.Path = path;
        SharedCacheResponse.Apply(context);
        var tags = context.Response.Headers[TagHeader].ToString().Split(',').Select(tag => CdnCacheTags.InvalidationPrefix + tag);

        await Invalidation(Service(new SharedLeases(_time))).InvalidateSceneAsync("Downtown", CancellationToken.None);

        _cloudFront.Accepted.Should().ContainSingle();
        _cloudFront.Accepted.SelectMany(static paths => paths).Intersect(tags).Any().Should().Be(purged);
        _cloudFront.WildcardPathsInProgress.Should().Be(0);
    }

    [UnitTest]
    public async Task InvalidateSceneAsync_RequestAlreadyEnded_StillPurgesTheSceneAndReportsTheEnd()
    {
        using var requestAborted = new CancellationTokenSource();
        await requestAborted.CancelAsync();
        var invalidation = Invalidation(Service(new SharedLeases(_time)));

        var act = () => invalidation.InvalidateSceneAsync("Downtown", requestAborted.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _cloudFront.Accepted.SelectMany(static paths => paths).Should().Equal(CdnCacheTags.InvalidationsForScene("Downtown"));
    }

    [UnitTheory]
    [InlineData("downtown", false)]
    [InlineData(null, true)]
    public async Task InvalidateSceneAsync_WithoutTagsOrSceneId_PurgesEverything(string? sceneId, bool tagsEnabled)
    {
        var options = new SharedCacheOptions { CacheTagHeader = tagsEnabled ? TagHeader : null };

        await Invalidation(Service(new SharedLeases(_time), options)).InvalidateSceneAsync(sceneId, CancellationToken.None);

        _cloudFront.Accepted.SelectMany(static paths => paths).Should().Equal(CdnPaths.Everything);
    }
}
