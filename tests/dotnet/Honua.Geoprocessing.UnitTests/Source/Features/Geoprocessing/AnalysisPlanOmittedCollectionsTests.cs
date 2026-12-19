// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.AnalysisContent;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Geoprocessing.UnitTests.Features.Geoprocessing;

[Protocol(TestProtocols.GPServer)]
[Operation(Operations.Validation)]
public sealed class AnalysisPlanOmittedCollectionsTests
{
    private const string MinimalPlanJson = """
        {
          "planId": "plan-1",
          "intentId": "intent-1",
          "steps": [
            {
              "stepId": "step-1",
              "kind": "Geoprocess",
              "processId": "buffer"
            }
          ]
        }
        """;

    private const string ExplicitNullPlanJson = """
        {
          "planId": "plan-1",
          "intentId": "intent-1",
          "outputs": null,
          "warnings": null,
          "steps": [
            {
              "stepId": "step-1",
              "kind": "Geoprocess",
              "processId": "buffer",
              "inputs": null,
              "dependsOn": null
            }
          ]
        }
        """;

    [UnitTheory]
    [InlineData(MinimalPlanJson)]
    [InlineData(ExplicitNullPlanJson)]
    public void AnalysisPlan_OmittedOrNullCollections_ValidateAndProjectWithoutCrashing(string json)
    {
        var plan = JsonSerializer.Deserialize(json, AnalysisContentJsonContext.Default.AnalysisPlan)!;

        Assert.NotNull(plan.Outputs);
        Assert.NotNull(plan.Warnings);
        var step = Assert.Single(plan.Steps);
        Assert.NotNull(step.Inputs);
        Assert.NotNull(step.DependsOn);

        AnalysisPlanGraphValidator.Validate(plan);
        var projected = GeoprocessingSpecBuilder.ProjectPlanParameters(plan, new Dictionary<string, string>());
        Assert.Equal("plan-1", projected["honua.geoprocessing.plan_id"]);
    }
}
