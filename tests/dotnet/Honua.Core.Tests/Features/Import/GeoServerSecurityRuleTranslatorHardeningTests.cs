// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Xunit;

namespace Honua.Core.Tests.Features.Import;

public sealed class GeoServerSecurityRuleTranslatorHardeningTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void TranslateForLayer_RestrictedReadWithAuthenticatedWrite_HoldsForManualReview()
    {
        var layer = Layer("demo", "roads");
        GeoServerSecurityRule[] rules =
        [
            Rule("demo.roads.r", "ROLE_VIEWER"),
            Rule("demo.roads.w", "ROLE_AUTHENTICATED")
        ];

        var result = GeoServerSecurityRuleTranslator.TranslateForLayer(layer, rules, "layer:demo:roads");

        result.RequiresManualReview.Should().BeTrue();
        result.AccessPolicy.Should().BeNull();
        result.ReviewItems.Should().Contain(item => item.Code == GeoServerSecurityRuleTranslator.UnexpressedRuleCode);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void TranslateForLayer_CaseDistinctWorkspaceRule_DoesNotMatchOrWidenLayer()
    {
        var layer = Layer("ws", "parcels");
        GeoServerSecurityRule[] rules =
        [
            Rule("WS.parcels.r", "*"),
            Rule("ws.parcels.r", "ROLE_ADMIN"),
            Rule("ws.parcels.w", "ROLE_ADMIN")
        ];

        var result = GeoServerSecurityRuleTranslator.TranslateForLayer(layer, rules, "layer:ws:parcels");

        result.RequiresManualReview.Should().BeFalse();
        result.AccessPolicy.Should().NotBeNull();
        result.AccessPolicy!.AllowAnonymous.Should().BeFalse();
        result.AccessPolicy.AllowedRoles.Should().Equal("ROLE_ADMIN");
        result.AccessPolicy.AllowedWriteRoles.Should().Equal("ROLE_ADMIN");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void TranslateForLayer_UnexpressedExactRuleWithBothModesTranslated_StillHoldsForManualReview()
    {
        var layer = Layer("demo", "roads");
        GeoServerSecurityRule[] rules =
        [
            Rule("demo.roads.r", "ROLE_VIEWER"),
            Rule("demo.roads.w", "ROLE_EDITOR"),
            Rule("demo.roads.r", "cql:1=1")
        ];

        var result = GeoServerSecurityRuleTranslator.TranslateForLayer(layer, rules, "layer:demo:roads");

        result.RequiresManualReview.Should().BeTrue();
        result.AccessPolicy.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void TranslateForLayer_DuplicateExactModeRule_HoldsForManualReview()
    {
        var layer = Layer("demo", "roads");
        GeoServerSecurityRule[] rules =
        [
            Rule("demo.roads.r", "*"),
            Rule("demo.roads.r", "ROLE_ADMIN"),
            Rule("demo.roads.w", "ROLE_ADMIN")
        ];

        var result = GeoServerSecurityRuleTranslator.TranslateForLayer(layer, rules, "layer:demo:roads");

        result.RequiresManualReview.Should().BeTrue();
        result.AccessPolicy.Should().BeNull();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ParseSecurityRuleDocument_DottedLayerAndWorkspaceNames_DoNotCollapseToWildcard()
    {
        using var doc = JsonDocument.Parse("""
            {
              "ws.roads.v2.r": "ROLE_VIEWER",
              "ws.roads.v2.w": "ROLE_EDITOR",
              "my.ws.parcels.r": "ROLE_ADMIN",
              "my.ws.parcels.w": "ROLE_ADMIN",
              "my.ws.*.r": "ROLE_SECRET",
              "*.roads.v2.r": "ROLE_AUDIT"
            }
            """);

        var rules = GeoServerRestClient.ParseSecurityRuleDocument(doc.RootElement);
        rules.Should().NotContain(rule => rule.Mode == "unknown");

        var dottedLayerResult = TranslatePrefix(Layer("ws", "roads.v2"), rules, "ws.roads.v2.");
        dottedLayerResult.RequiresManualReview.Should().BeFalse();
        dottedLayerResult.AccessPolicy!.AllowedRoles.Should().Equal("ROLE_VIEWER");
        dottedLayerResult.AccessPolicy.AllowedWriteRoles.Should().Equal("ROLE_EDITOR");

        var dottedWsResult = TranslatePrefix(Layer("my.ws", "parcels"), rules, "my.ws.parcels.");
        dottedWsResult.RequiresManualReview.Should().BeFalse();
        dottedWsResult.AccessPolicy!.AllowedRoles.Should().Equal("ROLE_ADMIN");

        GeoServerSecurityRuleTranslator.TranslateForLayer(Layer("other", "plain"), rules, "layer:other:plain")
            .Dispositions.Should().BeEmpty();
    }

    private static GeoServerLayerSecurityTranslation TranslatePrefix(
        GeoServerLayerInfo layer,
        GeoServerSecurityRule[] rules,
        string prefix)
    {
        var subset = rules.Where(rule => rule.RuleKey.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        return GeoServerSecurityRuleTranslator.TranslateForLayer(layer, subset, $"layer:{layer.WorkspaceName}:{layer.Name}");
    }

    private static GeoServerLayerInfo Layer(string workspace, string name) => new()
    {
        WorkspaceName = workspace,
        Name = name
    };

    private static GeoServerSecurityRule Rule(string key, params string[] roles)
    {
        var parts = key.Split('.');
        return new GeoServerSecurityRule
        {
            RuleKey = key,
            WorkspacePattern = parts[0],
            LayerPattern = parts[1],
            Mode = parts[2],
            Roles = roles
        };
    }
}
