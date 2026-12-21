// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;

namespace Honua.Geoprocessing.UnitTests;

public sealed class ProcessPlanValidatorWave3Tests
{
    private static readonly string StubRasterBase64 = Convert.ToBase64String([0x49, 0x49, 42, 0]);

    [UnitTest]
    public void Gdal5_Validate_RasterReclassifyExceedingMaxRemapEntries_IsRejected()
    {
        var remap = string.Join(
            ';',
            Enumerable.Range(1, 257).Select(i => string.Create(CultureInfo.InvariantCulture, $"{i}:{i}")));

        var (violations, _) = ProcessPlanValidator.Validate(ReclassifyPlan(remap), new BuiltInProcessCatalog());

        violations.Should().Contain(violation =>
            violation.FieldPath == "steps[s1].inputs.remap"
            && violation.Message.Contains("256", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Gdal5_Validate_RasterReclassifyExceedingMaxRemapLength_IsRejected()
    {
        var remap = new string(' ', 16_385) + "1:2";

        var (violations, _) = ProcessPlanValidator.Validate(ReclassifyPlan(remap), new BuiltInProcessCatalog());

        violations.Should().Contain(violation =>
            violation.FieldPath == "steps[s1].inputs.remap"
            && violation.Message.Contains("16384", StringComparison.Ordinal));
    }

    [UnitTest]
    public void Gdal5_Validate_RasterReclassifyWithinRemapBounds_IsAccepted()
    {
        var remap = string.Join(
            ';',
            Enumerable.Range(1, 256).Select(i => string.Create(CultureInfo.InvariantCulture, $"{i}:{i}")));

        var (violations, _) = ProcessPlanValidator.Validate(ReclassifyPlan(remap), new BuiltInProcessCatalog());

        violations.Should().NotContain(violation => violation.FieldPath == "steps[s1].inputs.remap");
    }

    [Theory]
    [InlineData("transform.spatial-filter", "170,-25,-170,-10")]
    [InlineData("transform.clip", "170,-25,-170,-10")]
    [Trait("Tier", "Fast")]
    public void Validate_InvertedRegionBboxCrossingTheAntimeridian_IsAccepted(string processId, string bbox)
        => RegionBboxViolations(processId, bbox).Should().BeEmpty();

    [Theory]
    [InlineData("transform.clip", "0,10,10,0")]
    [InlineData("transform.spatial-filter", "500000,0,400000,10")]
    [Trait("Tier", "Fast")]
    public void Validate_InvertedRegionBboxAwayFromTheAntimeridian_IsRejected(string processId, string bbox)
        => RegionBboxViolations(processId, bbox).Should().NotBeEmpty();

    private static List<string?> RegionBboxViolations(string processId, string bbox)
    {
        var plan = new AnalysisPlan
        {
            PlanId = "plan-region",
            IntentId = "intent-region",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = processId,
                    Inputs = new Dictionary<string, string> { ["bbox"] = bbox },
                },
            ],
        };

        var (violations, _) = ProcessPlanValidator.Validate(plan, new BuiltInProcessCatalog());

        return violations
            .Where(violation => violation.FieldPath == "steps[s1].inputs.bbox")
            .Select(violation => violation.FieldPath)
            .ToList();
    }

    private static AnalysisPlan ReclassifyPlan(string remap) => new()
    {
        PlanId = "plan-reclassify-wave3",
        IntentId = "intent-reclassify-wave3",
        Steps =
        [
            new AnalysisPlanStep
            {
                StepId = "s1",
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = "raster.reclassify",
                Inputs = new Dictionary<string, string>
                {
                    ["source"] = StubRasterBase64,
                    ["remap"] = remap,
                },
            },
        ],
    };
}
