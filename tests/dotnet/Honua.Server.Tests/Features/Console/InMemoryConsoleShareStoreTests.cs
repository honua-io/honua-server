// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Console.Domain;
using Honua.Server.Features.Console.Services;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Console;

public sealed class InMemoryConsoleShareStoreTests
{
    [UnitTest]
    public async Task MintPublicLinkAndEmbedTokens_StoresHashesOnlyAndResolvesExactBearerTokens()
    {
        var store = new InMemoryConsoleShareStore(TimeProvider.System);
        await store.UpdateAccessTierAsync("item-1", ConsoleShareAccessTier.PublicLink, "admin");
        await store.SetEmbedAsync("item-1", ConsoleShareAccessTier.PublicLink, enabled: true, ConsoleEmbedAudience.Map, "admin");

        var publicLink = await store.MintPublicLinkAsync("item-1", ConsoleShareAccessTier.PublicLink, expiresAt: null, "admin");
        var embedToken = await store.MintEmbedTokenAsync("item-1", ConsoleShareAccessTier.PublicLink, ConsoleEmbedAudience.Map, TimeSpan.FromMinutes(5), "admin");

        Assert.False(string.IsNullOrEmpty(publicLink.Token));
        Assert.False(string.IsNullOrEmpty(embedToken.Token));

        var state = await store.GetAsync("item-1");
        Assert.NotNull(state);
        Assert.Null(Assert.Single(state!.PublicLinkTokens).Token);
        Assert.Null(Assert.Single(state.EmbedTokens).Token);

        var resolvedLink = await store.ResolvePublicLinkAsync(publicLink.Token!);
        Assert.NotNull(resolvedLink);
        Assert.Equal("item-1", resolvedLink!.ItemId);
        Assert.Equal(publicLink.TokenId, resolvedLink.TokenId);
        Assert.Null(await store.ResolvePublicLinkAsync(publicLink.Token + "x"));
        Assert.Null(await store.ResolvePublicLinkAsync(publicLink.Token![..^1]));

        var redeemedEmbed = await store.RedeemEmbedTokenAsync(embedToken.Token!);
        Assert.NotNull(redeemedEmbed);
        Assert.Equal("item-1", redeemedEmbed!.ItemId);
        Assert.Equal(embedToken.TokenId, redeemedEmbed.TokenId);
        Assert.Null(await store.RedeemEmbedTokenAsync(embedToken.Token + "x"));
        Assert.Null(await store.RedeemEmbedTokenAsync(embedToken.Token![..^1]));
    }
}
