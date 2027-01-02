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

    [UnitTheory]
    [InlineData("raster.reclassify")]
    [InlineData("raster.map-algebra")]
    public void Validate_RasterCalcExplicitNoDataOutOfDataTypeRange_IsRejected(string processId)
    {
        var (sourceKey, secondKey, secondValue) = processId == "raster.reclassify"
            ? ("source", "remap", "1:2")
            : ("sources", "expression", "A+1");
        var plan = new AnalysisPlan
        {
            PlanId = "plan-calc-nodata",
            IntentId = "intent-calc-nodata",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = processId,
                    Inputs = new Dictionary<string, string>
                    {
                        [sourceKey] = StubRasterBase64,
                        [secondKey] = secondValue,
                        ["dataType"] = "Byte",
                        ["noData"] = "-9999",
                    },
                },
            ],
        };

        var (violations, _) = ProcessPlanValidator.Validate(plan, new BuiltInProcessCatalog());

        violations.Should().Contain(v => v.FieldPath == "steps[s1].inputs.noData");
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

    [UnitTest]
    public void Validate_ComputedFieldWithExplicitExpressionOp_IsAccepted()
    {
        var plan = new AnalysisPlan
        {
            PlanId = "plan-computed-expression",
            IntentId = "intent-computed-expression",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "transform.computed-field",
                    Inputs = new Dictionary<string, string>
                    {
                        ["input"] = "data:application/geo+json;base64,e30=",
                        ["target"] = "out_val",
                        ["op"] = "expression",
                        ["expression"] = "a + b",
                    },
                },
            ],
        };

        var (violations, _) = ProcessPlanValidator.Validate(plan, new BuiltInProcessCatalog());

        violations.Should().BeEmpty();
    }

    [UnitTest]
    public void Validate_ComputedFieldWithExplicitExpressionOpAndMissingExpression_IsRejected()
    {
        var plan = new AnalysisPlan
        {
            PlanId = "plan-computed-expression-missing",
            IntentId = "intent-computed-expression-missing",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "transform.computed-field",
                    Inputs = new Dictionary<string, string>
                    {
                        ["input"] = "data:application/geo+json;base64,e30=",
                        ["target"] = "out_val",
                        ["op"] = "expression",
                    },
                },
            ],
        };

        var (violations, _) = ProcessPlanValidator.Validate(plan, new BuiltInProcessCatalog());

        violations.Should().Contain(v =>
            v.FieldPath == "steps[s1].inputs.expression"
            && v.Code == "MISSING_REQUIRED_PARAMETER");
    }

    [UnitTest]
    public void Validate_ExceedingMaxSteps_ReturnsSingleTooManyStepsViolation()
    {
        var steps = Enumerable.Range(0, ProcessPlanValidator.MaxSteps + 1)
            .Select(i => new AnalysisPlanStep
            {
                StepId = string.Create(CultureInfo.InvariantCulture, $"s{i}"),
                Kind = AnalysisPlanStepKind.Geoprocess,
                ProcessId = "import.dataset",
                Inputs = new Dictionary<string, string>(),
            })
            .ToArray();
        var plan = new AnalysisPlan { PlanId = "p-many", IntentId = "i-many", Steps = steps };

        var (violations, _) = ProcessPlanValidator.Validate(plan, new BuiltInProcessCatalog());

        violations.Should().ContainSingle().Which.Code.Should().Be("TOO_MANY_STEPS");
    }

    [UnitTest]
    public void Validate_UnknownInputsWithLongStepId_TruncatesStepIdAndCapsViolations()
    {
        var longStepId = new string('s', 10_000);
        var inputs = Enumerable.Range(0, ProcessPlanValidator.MaxViolations + 20)
            .ToDictionary(i => string.Create(CultureInfo.InvariantCulture, $"bad_{i}"), _ => "x");
        var plan = new AnalysisPlan
        {
            PlanId = "p-long",
            IntentId = "i-long",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = longStepId,
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "geometry.buffer",
                    Inputs = inputs,
                },
            ],
        };

        var (violations, _) = ProcessPlanValidator.Validate(plan, new BuiltInProcessCatalog());

        violations.Count.Should().Be(ProcessPlanValidator.MaxViolations);
        violations.Should().OnlyContain(v => v.Message.Length < 400 && v.FieldPath!.Length < 300);
    }

    [UnitTest]
    public void Validate_ExceedingMaxInputsPerStep_ReturnsTooManyInputsViolation()
    {
        var inputs = Enumerable.Range(0, ProcessPlanValidator.MaxInputsPerStep + 1)
            .ToDictionary(i => string.Create(CultureInfo.InvariantCulture, $"k_{i}"), _ => "x");
        var plan = new AnalysisPlan
        {
            PlanId = "p-inputs",
            IntentId = "i-inputs",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = "geometry.buffer",
                    Inputs = inputs,
                },
            ],
        };

        var (violations, _) = ProcessPlanValidator.Validate(plan, new BuiltInProcessCatalog());

        violations.Should().ContainSingle().Which.Code.Should().Be("TOO_MANY_INPUTS");
    }
}
