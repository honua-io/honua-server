// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Geoprocessing;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Geoprocessing;

// An approved plan pins the catalog default of every parameter it leaves out, so a default a worker applies
// must be declared in the catalog, or the approver never sees the value that runs.
public sealed class ProcessCatalogDefaultsTests
{
    // Defaults computed from the data or the run, or meaning "no filter", rather than a fixed value.
    private static readonly HashSet<string> ComputedDefaults = new(StringComparer.Ordinal)
    {
        "enrichment.enrich.outputFields",
        "raster.resample.cellSizeY",
        "raster.interpolate-kriging.sill",
        "raster.interpolate-kriging.range",
        "import.dataset.targetSchema",
        "transform.attribute-join.rightKeys",
        "source.honua-layer.outFields",
        "source.esri-featureserver.where",
        "source.esri-featureserver.outFields",
        "sink.quarantine.batchId",
        "sink.external-postgis.batchId",
        "sink.honua-layer.targetSrid",
        "sink.honua-layer.geometryColumn",
        "sink.honua-layer.batchId",
    };

    private readonly BuiltInProcessCatalog _catalog = new();

    [UnitTest]
    public void EveryFixedDefaultAWorkerApplies_IsDeclaredInTheCatalog()
    {
        var undeclared = _catalog.ListProcesses()
            .SelectMany(process => process.Parameters.Select(parameter => (process.ProcessId, Parameter: parameter)))
            .Where(entry => entry.Parameter.Description.Contains("Defaults to ", StringComparison.Ordinal)
                && entry.Parameter.DefaultValue is null
                && !ComputedDefaults.Contains($"{entry.ProcessId}.{entry.Parameter.Name}"))
            .Select(entry => $"{entry.ProcessId}.{entry.Parameter.Name}");

        undeclared.Should().BeEmpty("the approval pins only catalog defaults");
    }

    [UnitTheory]
    [InlineData("geometry.buffer", "unit", "meters")]
    [InlineData("geometry.area", "unit", "square-meters")]
    [InlineData("geometry.length", "unit", "meters")]
    [InlineData("analytics.cluster", "algorithm", "dbscan")]
    [InlineData("analytics.density", "mode", "hex")]
    [InlineData("raster.interpolate-kriging", "width", "256")]
    [InlineData("raster.interpolate-kriging", "height", "256")]
    [InlineData("source.csv", "delimiter", ",")]
    [InlineData("source.esri-featureserver", "esriLayerId", "0")]
    [InlineData("source.postgis", "outSrid", "4326")]
    [InlineData("import.dataset", "serviceName", "default")]
    public void OmittedParameter_IsPinnedWithTheValueTheWorkerUses(string processId, string parameterName, string workerDefault)
    {
        var plan = new AnalysisPlan
        {
            PlanId = "plan-defaults",
            IntentId = "intent-defaults",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "step-only",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = processId,
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal),
                },
            ],
        };

        var pins = ApprovedProcessDefaults.Pin(plan, _catalog);

        pins.Should().Contain($"approved-default.0.{parameterName}", workerDefault);
    }
}
