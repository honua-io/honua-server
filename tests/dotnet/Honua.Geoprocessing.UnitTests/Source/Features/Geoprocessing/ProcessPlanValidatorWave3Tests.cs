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
