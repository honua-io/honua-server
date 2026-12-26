// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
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

    // protects=one row has one token whichever reader loaded it; fails_when=repeating the feature id under the published key's name changes the token, or a public id that differs from the row key stops counting; no_claim=keys that are not integers
    [UnitTest]
    public void Compute_KeyThatRepeatsTheFeatureId_DoesNotChangeTheToken()
    {
        var resource = ResourceKeyedBy("parcel_id");
        var withoutKey = Feature.Create(9, null, ImmutableDictionary<string, object?>.Empty.Add("name", "alpha"));
        var repeatedKey = withoutKey with { Attributes = withoutKey.Attributes.Add("parcel_id", 9L) };
        var otherKey = withoutKey with { Attributes = withoutKey.Attributes.Add("parcel_id", 77L) };

        var token = FeatureVersionToken.Compute(withoutKey, resource);

        FeatureVersionToken.Compute(repeatedKey, resource).Should().Be(token);
        FeatureVersionToken.Compute(otherKey, resource).Should().NotBe(token);
    }

    // protects=a decimal has one token whether the reader returned text or a number; fails_when=the token follows the value's type or trailing zeros, or ignores a changed digit; no_claim=more digits than a reader that returns doubles keeps
    [UnitTest]
    public void Compute_DecimalAsTextOrNumber_HashesTheValue()
    {
        var resource = new MetadataV2Object { SchemaFields = [new MetadataV2Field { Name = "area", Type = MetadataV2FieldType.Decimal }] };

        var token = TokenFor("12.5");

        TokenFor(12.5d).Should().Be(token);
        TokenFor(12.50m).Should().Be(token);
        TokenFor("12.500").Should().Be(token);
        TokenFor("12.50001").Should().NotBe(token);
        TokenFor("0.1234567890123456789012345678901").Should().NotBe(TokenFor("0.1234567890123456789012345678902"));

        TokenFor(1E-30d).Should().NotBe(TokenFor(2E-30d));
        TokenFor(1.2345678901234567E-15d).Should().NotBe(TokenFor(1.2345678901234577E-15d));
        TokenFor("1.25E1 ").Should().Be(token);
        TokenFor("1E-9999999999").Should().NotBe(TokenFor("2E-9999999999"));
        TokenFor("1.5E-2147483647").Should().NotBe(TokenFor("2.5E-2147483647"));

        string TokenFor(object area) => FeatureVersionToken.Compute(
            Feature.Create(3, null, ImmutableDictionary<string, object?>.Empty.Add("area", area)), resource);
    }

    // protects=arbitrary-precision and extreme-exponent decimals hash by mathematical value across text, number and JSON encodings without rounding or DoS expansion; fails_when=trailing zeros, scientific notation or -0 diverge, >28-digit values collide, or invalid/huge exponents throw; no_claim=non-decimal schema fields
    [UnitTest]
    public void Compute_HighPrecisionAndExtremeDecimals_HashCanonicalValueWithoutRounding()
    {
        var resource = new MetadataV2Object { SchemaFields = [new MetadataV2Field { Name = "area", Type = MetadataV2FieldType.Decimal }] };
        using var highPrecDoc = JsonDocument.Parse("0.1234567890123456789012345678901");
        using var tinyDoc = JsonDocument.Parse("1e-30");

        TokenFor("12.500000000000000000000000000000").Should().Be(TokenFor(12.5d));
        TokenFor("000000000000000000000000000012.5").Should().Be(TokenFor(12.50m));
        TokenFor("0.12345678901234567890123456789010").Should().Be(TokenFor("1.234567890123456789012345678901e-1"));
        TokenFor("0.12345678901234567890123456789010").Should().Be(TokenFor(highPrecDoc.RootElement.Clone()));
        TokenFor("0.1234567890123456789012345678901").Should().NotBe(TokenFor("0.1234567890123456789012345678902"));
        TokenFor(1E-30d).Should().Be(TokenFor("0.000000000000000000000000000001"));
        TokenFor(1E-30d).Should().Be(TokenFor("1.00E-30"));
        TokenFor(1E-30d).Should().Be(TokenFor(tinyDoc.RootElement.Clone()));
        TokenFor("1E-9999999999").Should().Be(TokenFor("10E-10000000000"));
        TokenFor("1.5E-2147483647").Should().Be(TokenFor("0.15e-2147483646"));
        TokenFor("-0.0").Should().Be(TokenFor("0"));
        TokenFor("-0.000000000000000000000000000000").Should().Be(TokenFor(0m));
        TokenFor("0e99999999999999999999999").Should().Be(TokenFor("0"));
        TokenFor("8999999999999999999999999999.1").Should().NotBe(TokenFor("8999999999999999999999999999.2"));
        TokenFor("79228162514264337593543950335").Should().NotBe(TokenFor("79228162514264337593543950335.1"));
        TokenFor("NaN").Should().NotBe(TokenFor("1eabc"));
        TokenFor("1e99999999999999999999999").Should().NotBe(TokenFor("2e99999999999999999999999"));
        TokenFor("1." + new string('0', 4100) + "1").Should().NotBe(TokenFor("1." + new string('0', 4100) + "2"));

        string TokenFor(object area) => FeatureVersionToken.Compute(
            Feature.Create(3, null, ImmutableDictionary<string, object?>.Empty.Add("area", area)), resource);
    }

    // protects=WFS-private reserved GML attributes do not change feature ETags across raw and schema-projected readers; fails_when=reserved metadata keys affect the hash or non-reserved lookalikes are ignored; no_claim=declared name or description schema columns
    [UnitTest]
    public void Compute_ReservedWfsGmlAttributes_DoNotChangeToken()
    {
        var resource = new MetadataV2Object { SchemaFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }] };
        var baseline = Feature.Create(5, SampleWkb(1), ImmutableDictionary<string, object?>.Empty.Add("name", "alpha"));
        var withGml = baseline with
        {
            Attributes = baseline.Attributes
                .Add(FeatureMutationAttributes.WfsGmlNameAttributeName, "gml-name")
                .Add(FeatureMutationAttributes.WfsGmlDescriptionAttributeName, "gml-description")
                .Add(FeatureMutationAttributes.WfsGmlIdentifierAttributeName, "gml-id")
                .Add(FeatureMutationAttributes.WfsGmlIdentifierCodeSpaceAttributeName, "https://example.test/cs")
        };
        var withLookalike = baseline with
        {
            Attributes = baseline.Attributes.Add("__honua_wfs_gml_name_extra", "visible")
        };

        FeatureVersionToken.Compute(withGml).Should().Be(FeatureVersionToken.Compute(baseline));
        FeatureVersionToken.Compute(withGml, resource).Should().Be(FeatureVersionToken.Compute(baseline, resource));
        FeatureVersionToken.Compute(withLookalike, resource).Should().NotBe(FeatureVersionToken.Compute(baseline, resource));
    }

    private static MetadataV2Object ResourceKeyedBy(string keyName) => new()
    {
        SchemaFields = [new MetadataV2Field { Name = keyName, Type = MetadataV2FieldType.BigInteger, SemanticRoles = ["id.primary"] }],
    };
}
