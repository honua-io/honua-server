// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Spec.Abstractions;
using Honua.Core.Features.Spec.Canonical;
using Honua.Core.Features.Spec.Domain;
using Honua.Core.Features.Spec.Grammar;
using Honua.Core.Features.Spec.Operators;
using Honua.Core.Features.Spec.Validation;

namespace Honua.Core.Tests.Features.Spec;

public sealed class SpecValidatorTests
{
    private static readonly SpecParser _parser = new();
    private static readonly SpecValidator _validator = new(new OperatorCatalog());

    private static SpecValidationResult Validate(string text, ISpecCatalogSnapshot? catalog = null)
    {
        var parsed = _parser.Parse(text);
        parsed.Document.Should().NotBeNull();
        return _validator.Validate(parsed.Document!, catalog);
    }

    private static StaticSpecCatalogSnapshot BuildCatalog(params (string Id, SpecTypeKind Kind)[] entries)
    {
        var dict = entries.ToDictionary(
            e => e.Id,
            e => TypeRef.Intrinsic(e.Kind),
            StringComparer.Ordinal);
        return new StaticSpecCatalogSnapshot($"test-{entries.Length}-{Guid.NewGuid()}", dict);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_HappyPath_HasNoErrors()
    {
        var catalog = BuildCatalog(
            ("hospitals", SpecTypeKind.Dataset),
            ("rivers", SpecTypeKind.Dataset));

        var result = Validate(
            """
            grammar "v1.0"
            source hospitals { type = "layer", ref = "osm:a" }
            source rivers    { type = "layer", ref = "osm:b" }
            compute river_buffer {
              op = buffer
              inputs = { input = @rivers }
              params = { distance = 500.m, crs = "EPSG:3857" }
            }
            compute near {
              op = spatial_join
              inputs = { left = @hospitals, right = @river_buffer }
              params = { crs = "EPSG:3857" }
            }
            output o { expr = @near }
            """,
            catalog);

        result.Diagnostics.Where(d => d.Severity == SpecDiagnosticSeverity.Error).Should().BeEmpty();
        result.IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_UnknownReference_Reports()
    {
        var result = Validate(
            """
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            output o { expr = @missing }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d =>
            d.Code == SpecDiagnosticCode.UnknownReference &&
            d.Severity == SpecDiagnosticSeverity.Error &&
            d.Message.Contains("@missing", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_DuplicateSourceId_Reports()
    {
        var result = Validate(
            """
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            source a { type = "layer", ref = "y" }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d => d.Code == SpecDiagnosticCode.DuplicateIdentifier);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_UnknownOperator_Reports()
    {
        var result = Validate(
            """
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            compute b { op = does_not_exist, inputs = { input = @a } }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d => d.Code == SpecDiagnosticCode.UnknownOperator);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_MissingRequiredParam_OnBuffer_Reports()
    {
        // buffer requires a distance parameter.
        var result = Validate(
            """
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            compute b { op = buffer, inputs = { input = @a } }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d =>
            d.Code == SpecDiagnosticCode.MissingRequiredParameter &&
            d.Message.Contains("distance", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_TypeMismatch_DistanceWhereStringExpected()
    {
        // filter.where expects a string but we pass a distance literal.
        var result = Validate(
            """
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            compute f { op = filter, inputs = { input = @a }, params = { where = 5.km } }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d =>
            d.Code == SpecDiagnosticCode.TypeMismatch &&
            d.Severity == SpecDiagnosticSeverity.Error);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_CrsWarning_WhenDistanceHasNoCrs()
    {
        // Buffer is CrsSensitive; when no crs is declared we expect a warning.
        var result = Validate(
            """
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            compute b { op = buffer, inputs = { input = @a }, params = { distance = 500.m } }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d =>
            d.Code == SpecDiagnosticCode.CrsUnitMismatch &&
            d.Severity == SpecDiagnosticSeverity.Warning);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_CrsError_WhenGeographicCrsPairedWithDistance()
    {
        var result = Validate(
            """
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            compute b {
              op = buffer
              inputs = { input = @a }
              params = { distance = 500.m, crs = "EPSG:4326" }
            }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d =>
            d.Code == SpecDiagnosticCode.CrsUnitMismatch &&
            d.Severity == SpecDiagnosticSeverity.Error);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_UnsupportedGrammarVersion_MajorDrift_Reports()
    {
        var result = Validate(
            """
            grammar "v2.0"
            source a { type = "layer", ref = "x" }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d =>
            d.Code == SpecDiagnosticCode.UnsupportedGrammarVersion);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_UnsupportedGrammarVersion_MinorDrift_Reports()
    {
        var result = Validate(
            """
            grammar "v1.99"
            source a { type = "layer", ref = "x" }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d =>
            d.Code == SpecDiagnosticCode.UnsupportedGrammarVersion);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_MissingGrammarDirective_Reports()
    {
        var result = Validate(
            """
            source a { type = "layer", ref = "x" }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d =>
            d.Code == SpecDiagnosticCode.UnsupportedGrammarVersion);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_CatalogUnavailable_EmitsSingleWarning()
    {
        // When no catalog is supplied, we fall back to the Empty snapshot and
        // emit a single CatalogUnavailable warning, not one per source.
        var result = Validate(
            """
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            source b { type = "layer", ref = "y" }
            """);

        result.Diagnostics
            .Where(d => d.Code == SpecDiagnosticCode.CatalogUnavailable)
            .Should().HaveCount(1, "a single warning is sufficient — per-source noise obscures real errors");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_DiagnosticsCarryLineAndColumn()
    {
        var result = Validate(
            """
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            output o { expr = @missing }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        var unknown = result.Diagnostics.Single(d => d.Code == SpecDiagnosticCode.UnknownReference);
        unknown.Span.Line.Should().BeGreaterThan(0);
        unknown.Span.Column.Should().BeGreaterThan(0);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_ChainedRasterOperators_SucceedsWithoutTypeMismatch()
    {
        var catalog = BuildCatalog(
            ("dem", SpecTypeKind.Raster),
            ("zones", SpecTypeKind.Dataset));

        var result = Validate(
            """
            grammar "v1.0"
            source dem   { type = "raster", ref = "dem:1" }
            source zones { type = "layer",  ref = "zones:1" }
            compute s1 { op = slope, inputs = { input = @dem } }
            compute s2 { op = slope, inputs = { input = @s1 } }
            compute zs { op = zonal_stats, inputs = { zones = @zones, values = @s2 } }
            output o { expr = @zs }
            """,
            catalog);

        result.Diagnostics.Should().BeEmpty();
        result.IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_ChainedReproject_ForwardsInputType()
    {
        var catalog = BuildCatalog(
            ("zones", SpecTypeKind.Dataset),
            ("dem", SpecTypeKind.Raster));

        var datasetResult = Validate(
            """
            grammar "v1.0"
            source zones { type = "layer", ref = "zones:1" }
            compute r { op = reproject, inputs = { input = @zones }, params = { crs = "EPSG:3857" } }
            compute b { op = buffer, inputs = { input = @r }, params = { distance = 100.m, crs = "EPSG:3857" } }
            """,
            catalog);

        datasetResult.Diagnostics.Should().BeEmpty();
        datasetResult.IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(
        """
        compute r { op = reproject, inputs = { input = @dem }, params = { crs = "EPSG:3857" } }
        compute s { op = slope, inputs = { input = @r } }
        """)]
    [InlineData(
        """
        compute s { op = slope, inputs = { input = @dem } }
        compute r { op = reproject, inputs = { input = @s }, params = { crs = "EPSG:3857" } }
        compute z { op = zonal_stats, inputs = { zones = @zones, values = @r } }
        """)]
    public void Validate_RasterThroughReproject_SucceedsWithoutTypeMismatch(string steps)
    {
        var result = Validate(
            $$"""
            grammar "v1.0"
            source dem   { type = "raster", ref = "dem:1" }
            source zones { type = "layer",  ref = "zones:1" }
            {{steps}}
            """,
            BuildCatalog(("dem", SpecTypeKind.Raster), ("zones", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().BeEmpty();
        result.IsValid.Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_VectorOperatorOnReprojectedRaster_ReportsTypeMismatch()
    {
        var result = Validate(
            """
            grammar "v1.0"
            source dem { type = "raster", ref = "dem:1" }
            compute r { op = reproject, inputs = { input = @dem }, params = { crs = "EPSG:3857" } }
            compute f { op = filter, inputs = { input = @r }, params = { where = "a = 1" } }
            """,
            BuildCatalog(("dem", SpecTypeKind.Raster)));

        result.Diagnostics.Should().ContainSingle(d => d.Code == SpecDiagnosticCode.TypeMismatch)
            .Which.Message.Should().Contain("expects dataset but '@r' resolves to raster");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_ReprojectOfALiteral_ReportsBothAcceptedTypes()
    {
        var result = Validate(
            """
            grammar "v1.0"
            compute r { op = reproject, inputs = { input = 5 }, params = { crs = "EPSG:3857" } }
            """,
            BuildCatalog());

        result.Diagnostics.Should().ContainSingle(d => d.Code == SpecDiagnosticCode.TypeMismatch)
            .Which.Message.Should().Contain("expects dataset or raster");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_StepAfterAnUnknownOperator_ReportsOnlyTheUnknownOperator()
    {
        var result = Validate(
            """
            grammar "v1.0"
            source zones { type = "layer", ref = "zones:1" }
            compute u { op = no_such_operator, inputs = { input = @zones } }
            compute f { op = filter, inputs = { input = @u }, params = { where = "a = 1" } }
            """,
            BuildCatalog(("zones", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().ContainSingle()
            .Which.Code.Should().Be(SpecDiagnosticCode.UnknownOperator);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_LongReprojectChainInReverseOrder_ForwardsTheSourceType()
    {
        const int stepCount = 10_000;
        var steps = Enumerable.Range(0, stepCount).Select(static index =>
            $"compute s{index} {{ op = reproject, inputs = {{ input = @s{index + 1} }}, params = {{ crs = \"EPSG:3857\" }} }}");
        var spec = string.Join(
            '\n',
            [
                "grammar \"v1.0\"",
                $"source s{stepCount} {{ type = \"raster\", ref = \"dem:1\" }}",
                .. steps,
                "compute last { op = slope, inputs = { input = @s0 } }"
            ]);

        var result = Validate(spec, BuildCatalog(($"s{stepCount}", SpecTypeKind.Raster)));

        result.Diagnostics.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Resolve_ReprojectStepsThatReferenceEachOther_LeavesTheirTypeUnknown()
    {
        var document = _parser.Parse(
            """
            grammar "v1.0"
            compute a { op = reproject, inputs = { input = @b }, params = { crs = "EPSG:3857" } }
            compute b { op = reproject, inputs = { input = @a }, params = { crs = "EPSG:3857" } }
            """).Document!;
        var resolver = new ReferenceResolver(document, BuildCatalog(), new OperatorCatalog());

        resolver.Resolve();

        resolver.Locals.Values.Should().HaveCount(2).And.OnlyContain(type => type.Kind == SpecTypeKind.Unknown);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_UnknownReferenceInScopeWhere_ReportsUnknownReference()
    {
        var result = Validate(
            """
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            scope {
              target = @a
              where  = @missing
            }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d =>
            d.Code == SpecDiagnosticCode.UnknownReference &&
            d.Severity == SpecDiagnosticSeverity.Error &&
            d.Message.Contains("@missing", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_UnknownReferenceInMapLegend_ReportsUnknownReference()
    {
        var result = Validate(
            """
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            map {
              legend = { title = @missing }
            }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d =>
            d.Code == SpecDiagnosticCode.UnknownReference &&
            d.Severity == SpecDiagnosticSeverity.Error &&
            d.Message.Contains("@missing", StringComparison.Ordinal));
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("EPSG:4269")]
    [InlineData("EPSG:4258")]
    [InlineData("EPSG:4979")]
    [InlineData("OGC:CRS84")]
    public void Validate_GeographicCrsDistance_ReportsCrsUnitMismatch(string crs)
    {
        var result = Validate(
            $$"""
            grammar "v1.0"
            source a { type = "layer", ref = "x" }
            compute b {
              op = buffer
              inputs = { input = @a }
              params = { distance = 500.m, crs = "{{crs}}" }
            }
            """,
            BuildCatalog(("a", SpecTypeKind.Dataset)));

        result.Diagnostics.Should().Contain(d =>
            d.Code == SpecDiagnosticCode.CrsUnitMismatch &&
            d.Severity == SpecDiagnosticSeverity.Error);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("""{"grammar":"v1.0","scope":[{"target":"roads","where":{"cql2":"state='CA'"}}]}""")]
    [InlineData("""{"grammar":"v1.0","compute":{"id":"c","op":"buffer"}}""")]
    [InlineData("""{"grammar":"v1.0","sources":{"id":"s"}}""")]
    [InlineData("""{"grammar":"v1.0","map":["not-an-object"]}""")]
    [InlineData("""{"grammar":"v1.0","compute":[{"id":"c","op":"buffer","params":["bad"]}]}""")]
    [InlineData("""{"grammar":"v1.0","map":{"layers":"not-an-array"}}""")]
    [InlineData("""{"grammar":123}""")]
    [InlineData("""{"grammar":"v1.0","sources":[{"id":"s","at":{"type":"geometry","crs":4326,"wkt":"POINT(1 2)"}}]}""")]
    [InlineData("""{"grammar":"v1.0","outputs":[{"id":"o"}]}""")]
    [InlineData("""{"grammar":"v1.0","meta":"not-an-object"}""")]
    [InlineData("""{"grammar":"v1.0","meta":{"comments":["not-an-object"]}}""")]
    public void SpecJsonReader_WrongKindSectionOrInvalidScopeTarget_ThrowsFormatException(string json)
    {
        var act = () => SpecJsonReader.Read(json);

        act.Should().Throw<FormatException>();
    }
}
