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
    [InlineData("transform.spatial-filter", "170,-25,-170,-10", true)]
    [InlineData("transform.clip", "170,-25,-170,-10", true)]
    [InlineData("transform.clip", "0,10,10,0", false)]
    [InlineData("transform.spatial-filter", "500000,0,400000,10", false)]
    [Trait("Tier", "Fast")]
    public void Validate_InvertedRegionBbox_IsAcceptedOnlyWhenItCrossesTheAntimeridian(string processId, string bbox, bool accepted)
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

        violations.Any(violation => violation.FieldPath == "steps[s1].inputs.bbox").Should().Be(!accepted);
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
