// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.FeatureStore.Domain;

public sealed class FeatureVersionTokenTests
{
    private static byte[] SampleWkb(byte marker) => [0x01, 0x01, 0x00, 0x00, marker];

    [UnitTest]
    public void Compute_SameFeature_ReturnsStrongQuotedToken()
    {
        var feature = Feature.Create(7, SampleWkb(1), ImmutableDictionary<string, object?>.Empty
            .Add("name", "alpha")
            .Add("count", 5L));

        var first = FeatureVersionToken.Compute(feature);
        var second = FeatureVersionToken.Compute(feature);

        first.Should().Be(second);
        first.Should().StartWith("\"").And.EndWith("\"");
        first.Should().NotEndWith("=\"");
    }

    [UnitTest]
    public void Compute_TopLevelNullAndAbsentAttribute_ProduceSameToken()
    {
        var sparse = Feature.Create(1, SampleWkb(1), ImmutableDictionary<string, object?>.Empty
            .Add("name", "alpha"));
        var projected = Feature.Create(1, SampleWkb(1), ImmutableDictionary<string, object?>.Empty
            .Add("name", "alpha")
            .Add("optional", null));

        FeatureVersionToken.Compute(sparse).Should().Be(FeatureVersionToken.Compute(projected));
    }

    [UnitTest]
    public void Compute_NestedJsonNullAndAbsentProperty_ProduceDifferentTokens()
    {
        using var absentDoc = JsonDocument.Parse("{}");
        using var nullDoc = JsonDocument.Parse("""{"nested": null}""");

        var absent = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty
            .Add("meta", absentDoc.RootElement.Clone()));
        var explicitNull = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty
            .Add("meta", nullDoc.RootElement.Clone()));

        FeatureVersionToken.Compute(absent).Should().NotBe(FeatureVersionToken.Compute(explicitNull));
    }

    [UnitTest]
    public void Compute_IgnoresUnmaskedReadStateToken()
    {
        var first = Feature.Create(1, SampleWkb(1), ImmutableDictionary<string, object?>.Empty
            .Add("name", "alpha")) with
        {
            ReadStateToken = "hidden-state-a"
        };
        var second = first with { ReadStateToken = "hidden-state-b" };

        FeatureVersionToken.Compute(first).Should().Be(FeatureVersionToken.Compute(second));
    }

    [UnitTest]
    public void Compute_HiddenFieldMutation_ProducesSameToken()
    {
        var hiddenFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "secret" };
        var ordinalHiddenFields = new HashSet<string>(StringComparer.Ordinal) { "Secret" };
        var first = Feature.Create(1, SampleWkb(1), ImmutableDictionary<string, object?>.Empty
            .Add("name", "alpha")
            .Add("secret", "value-1"));
        var second = Feature.Create(1, SampleWkb(1), ImmutableDictionary<string, object?>.Empty
            .Add("name", "alpha")
            .Add("secret", "value-2"));

        FeatureVersionToken.Compute(first, hiddenFields)
            .Should().Be(FeatureVersionToken.Compute(second, hiddenFields));
        FeatureVersionToken.Compute(first, ordinalHiddenFields)
            .Should().Be(FeatureVersionToken.Compute(second, ordinalHiddenFields));
        FeatureVersionToken.Compute(first, hiddenFields)
            .Should().NotBe(FeatureVersionToken.Compute(first));
    }

    [UnitTest]
    public void Compute_AttributeOrGeometryChange_ChangesToken()
    {
        var original = Feature.Create(1, SampleWkb(1), ImmutableDictionary<string, object?>.Empty
            .Add("status", "open"));
        var changedAttr = Feature.Create(1, SampleWkb(1), ImmutableDictionary<string, object?>.Empty
            .Add("status", "closed"));
        var changedGeom = Feature.Create(1, SampleWkb(2), ImmutableDictionary<string, object?>.Empty
            .Add("status", "open"));

        var token = FeatureVersionToken.Compute(original);
        token.Should().NotBe(FeatureVersionToken.Compute(changedAttr));
        token.Should().NotBe(FeatureVersionToken.Compute(changedGeom));
    }

    [UnitTest]
    public void Compute_IsIndependentOfAttributeInsertionOrderAndMatchesJsonElement()
    {
        using var doc = JsonDocument.Parse("""{"count": 5}""");
        var first = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty
            .Add("a", "x")
            .Add("count", doc.RootElement.GetProperty("count").Clone()));
        var second = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty
            .Add("count", 5L)
            .Add("a", "x"));

        FeatureVersionToken.Compute(first).Should().Be(FeatureVersionToken.Compute(second));
    }
}
