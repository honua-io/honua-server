// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Server.Features.DataEnrichment;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Server.Tests.Features.DataEnrichment;

public sealed class EnrichmentDatasetValidationTests
{
    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("ne-admin-0-countries", true)]
    [InlineData("countries", true)]
    [InlineData("a1", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("-leading-hyphen", false)]
    [InlineData("Has Spaces", false)]
    [InlineData("UpperCase", false)]
    public void TryValidateId_EnforcesSlugRules(string id, bool expectedValid)
    {
        var valid = EnrichmentDatasetValidation.TryValidateId(id, out var error);

        valid.Should().Be(expectedValid);
        if (!expectedValid)
        {
            error.Should().NotBeNullOrEmpty();
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("boundary", true)]
    [InlineData("demographic", true)]
    [InlineData("poi", true)]
    [InlineData("BOUNDARY", true)]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("nonsense", false)]
    public void TryValidateCategory_AcceptsKnownCategories(string? category, bool expectedValid)
    {
        var valid = EnrichmentDatasetValidation.TryValidateCategory(category, out var normalized, out _);

        valid.Should().Be(expectedValid);
        if (valid && !string.IsNullOrWhiteSpace(category))
        {
            normalized.Should().Be(category.ToLowerInvariant());
        }
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData("intersects", true)]
    [InlineData("contains", true)]
    [InlineData("within", true)]
    [InlineData("dwithin", true)]
    [InlineData(null, true)]
    [InlineData("touches", false)]
    public void TryValidatePredicate_AcceptsKnownPredicates(string? predicate, bool expectedValid)
    {
        var valid = EnrichmentDatasetValidation.TryValidatePredicate(predicate, out var normalized, out _);

        valid.Should().Be(expectedValid);
        if (valid && string.IsNullOrWhiteSpace(predicate))
        {
            normalized.Should().Be("intersects");
        }
    }

    [UnitTest]
    public void TryValidateMinimumEdition_ParsesEdition()
    {
        EnrichmentDatasetValidation.TryValidateMinimumEdition("Community", out var community, out _).Should().BeTrue();
        community.Should().Be(HonuaEdition.Community);

        EnrichmentDatasetValidation.TryValidateMinimumEdition(null, out var defaulted, out _).Should().BeTrue();
        defaulted.Should().Be(HonuaEdition.Pro);

        EnrichmentDatasetValidation.TryValidateMinimumEdition("Gold", out _, out var error).Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
    }

    [Theory]
    [Trait("Category", "Unit")]
    [InlineData(0, true)]
    [InlineData(5, true)]
    [InlineData(-1, false)]
    [InlineData(null, false)]
    public void TryValidateLayerId_RequiresNonNegative(int? layerId, bool expectedValid)
        => EnrichmentDatasetValidation.TryValidateLayerId(layerId, out _).Should().Be(expectedValid);

    [UnitTheory]
    [InlineData("5")]
    [InlineData("-1")]
    [InlineData("1")]
    [InlineData("Pro,Enterprise")]
    [InlineData("Community,Enterprise")]
    public void TryValidateMinimumEdition_NumericOrCombinedValue_IsRejected(string minimumEdition)
    {
        var valid = EnrichmentDatasetValidation.TryValidateMinimumEdition(minimumEdition, out var edition, out var error);

        valid.Should().BeFalse();
        error.Should().NotBeNullOrEmpty();
        edition.Should().Be(HonuaEdition.Pro);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData(250.5)]
    public void DistanceMetersError_AbsentOrPositive_IsNull(double? distanceMeters)
        => EnrichmentDatasetValidation.DistanceMetersError(distanceMeters).Should().BeNull();

    [UnitTheory]
    [InlineData(0d)]
    [InlineData(-10d)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void DistanceMetersError_ZeroNegativeOrNotFinite_NamesTheRule(double distanceMeters)
        => EnrichmentDatasetValidation.DistanceMetersError(distanceMeters)
            .Should().Be("distanceMeters must be a positive number of meters.");

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Made with Natural Earth")]
    [InlineData("© 2026 Honua — Natural Earth")]
    public void AttributionError_AbsentOrPrintableSingleLine_IsNull(string? attribution)
        => EnrichmentDatasetValidation.AttributionError(attribution).Should().BeNull();

    [UnitTheory]
    [InlineData("Line 1\nLine 2")]
    [InlineData("Line 1\r\nX-Injected: true")]
    [InlineData("Null\0Byte")]
    [InlineData("Tab\tValue")]
    [InlineData("Del\u007fValue")]
    [InlineData("Line\u2028Separator")]
    [InlineData("Paragraph\u2029Separator")]
    public void AttributionError_ControlOrLineSeparator_IsRejected(string attribution)
        => EnrichmentDatasetValidation.AttributionError(attribution)
            .Should().Be("attribution must be a single line of printable characters without control characters.");

    [UnitTest]
    public void FormatAttributionHeaderValue_SanitizesControlAndEncodesNonAscii()
    {
        EnrichmentDatasetValidation.FormatAttributionHeaderValue("Made with Natural Earth")
            .Should().Be("Made with Natural Earth");

        var unicode = EnrichmentDatasetValidation.FormatAttributionHeaderValue("© 2026 Honua — Natural Earth");
        unicode.Should().Be("%C2%A9 2026 Honua %E2%80%94 Natural Earth");
        unicode!.All(static c => c is >= ' ' and <= '~').Should().BeTrue();
        Uri.UnescapeDataString(unicode).Should().Be("© 2026 Honua — Natural Earth");

        var literalPercent = EnrichmentDatasetValidation.FormatAttributionHeaderValue("100% open — %C2%A9");
        literalPercent.Should().Be("100%25 open %E2%80%94 %25C2%25A9");
        Uri.UnescapeDataString(literalPercent!).Should().Be("100% open — %C2%A9");

        var legacy = EnrichmentDatasetValidation.FormatAttributionHeaderValue("Legacy\r\nInjected ©");
        legacy.Should().Be("Legacy Injected %C2%A9");
        legacy!.All(static c => c is >= ' ' and <= '~').Should().BeTrue();

        EnrichmentDatasetValidation.FormatAttributionHeaderValue("\r\n\t\0").Should().BeNull();
    }
}
