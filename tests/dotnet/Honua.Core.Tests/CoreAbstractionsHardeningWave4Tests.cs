// Copyright (c) 2026 Honua Project Contributors
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.

using Honua.Core.Features.Console.Domain;
using Honua.Core.Features.Infrastructure.Internal;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests;

public sealed class CoreAbstractionsHardeningWave4Tests
{
    [UnitTest]
    public void TokenAndConnectionRecords_ToStringRedactsSecrets()
    {
        var target = new ConnectionTarget("db.local", 5432, "app", "user", "top-secret-pw", SslMode.Require);
        target.ToString().Should().NotContain("top-secret-pw").And.Contain("[REDACTED]");

        var publicToken = new ConsolePublicLinkToken
        {
            TokenId = "t1",
            Token = "secret-link",
            ItemId = "i1",
        };
        publicToken.ToString().Should().NotContain("secret-link").And.Contain("[REDACTED]");

        var embedToken = new ConsoleEmbedToken
        {
            TokenId = "t2",
            Token = "secret-embed",
            ItemId = "i1",
            Audience = ConsoleEmbedAudience.Map,
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        };
        embedToken.ToString().Should().NotContain("secret-embed").And.Contain("[REDACTED]");

        var projection = new ConsoleShareProjection
        {
            ItemId = "i1",
            ItemName = "n1",
            ItemType = ConsoleContentItemType.Map,
            AccessTier = ConsoleShareAccessTier.PublicLink,
            PublicLinkTokens = [publicToken],
        };
        projection.PublicLinkTokens.Single().Token.Should().BeNull();
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ConsoleContentItem_IsPersonalTo_RejectsEmptyIdentity(string? identity)
    {
        var item = new ConsoleContentItem
        {
            Id = "i1",
            Name = "n1",
            ItemType = ConsoleContentItemType.Map,
            Visibility = ConsoleVisibility.Personal,
            OwnerId = identity,
        };
        item.IsPersonalTo(identity!).Should().BeFalse();
    }

    [UnitTest]
    public void SceneCatalogEntry_AllowAnonymousPolicyDoesNotRequireAuth()
    {
        var entry = new SceneCatalogEntry
        {
            Id = "s1",
            Name = "S1",
            ServingFormat = SceneServingFormat.ThreeDTiles,
            ContentKind = SceneContentKind.Mesh,
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
        };
        entry.RequiresAuthentication.Should().BeFalse();
    }

    [UnitTest]
    public void SceneByteRange_SaturatesEndWithoutOverflow()
    {
        var range = new SceneByteRange(long.MaxValue, 10);
        range.End.Should().Be(long.MaxValue);
    }

    [UnitTest]
    public void FilterTranslationContext_DefaultsWgs84ToGeographicAndGuardsDefault()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "r1", Name = "layer" },
        };
        FilterTranslationContext.FromResource(resource).IsGeographic.Should().BeTrue();
        default(FilterTranslationContext).TryGetField("id").Should().BeNull();
    }
}
