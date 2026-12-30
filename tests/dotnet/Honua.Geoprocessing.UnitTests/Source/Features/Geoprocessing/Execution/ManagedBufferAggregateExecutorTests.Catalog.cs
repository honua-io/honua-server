// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.AgentNotes;
using Honua.Geoprocessing;
using Honua.Geoprocessing.Execution;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Geoprocessing.Execution;

public sealed partial class ManagedBufferAggregateExecutorTests
{
    [UnitTheory]
    [InlineData("true")]
    [InlineData("false")]
    public void ProcessPlanValidator_BufferAggregateManagedWithGeodesicFlag_AcceptsBooleanValues(string geodesic)
    {
        var plan = new AnalysisPlan
        {
            PlanId = "plan-buffer-geodesic",
            IntentId = "intent-buffer-geodesic",
            Steps =
            [
                new AnalysisPlanStep
                {
                    StepId = "s1",
                    Kind = AnalysisPlanStepKind.Geoprocess,
                    ProcessId = ManagedBufferAggregateExecutor.HandledProcessId,
                    Inputs = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["input"] = InCrs(4326, Feature(PointIn(4326, 0, 0))),
                        ["distance"] = "500",
                        ["unit"] = "meters",
                        ["geodesic"] = geodesic,
                    },
                },
            ],
        };

        var (violations, _) = ProcessPlanValidator.Validate(plan, new BuiltInProcessCatalog());

        violations.Should().BeEmpty();
    }

    [UnitTest]
    public async Task WithGeodesicTrue_UnlabelledWgs84Point_ExecutesGeodesicBuffer()
    {
        var (status, uri) = await RunAsync(
            new ManagedBufferAggregateExecutor(Options()),
            ManagedBufferAggregateExecutor.HandledProcessId,
            ("input", InCrs(0, Feature(PointIn(0, 0, 0)))),
            ("distance", "1000"),
            ("unit", "meters"),
            ("geodesic", "true"));

        status.Should().Be(ExecutionJobStatus.Succeeded);
        ReadFeatures(uri!).Should().ContainSingle().Subject.Geometry.EnvelopeInternal.Width
            .Should().BeApproximately(2 * 1000d / MetersPerDegreeAtEquator, 1e-5);
    }

    [UnitTheory]
    [InlineData("enrichment.enrich")]
    [InlineData("analytics.cluster")]
    [InlineData("analytics.spatial-join")]
    [InlineData("analytics.buffer-aggregate")]
    [InlineData("analytics.density")]
    public void BuiltInProcessCatalog_EntitlementGatedProcesses_ReportProEditionInAgentNotes(string processId)
    {
        var catalog = new BuiltInProcessCatalog();
        var process = catalog.GetProcess(processId);
        process.Should().NotBeNull();

        var note = OperationAgentNoteGenerator.Generate(process!, BuiltInProcessCatalog.CatalogVersion);

        note.OperationDetails!.Edition.Should().Be("Pro");
    }

    [UnitTest]
    public void BuiltInProcessCatalog_UngatedProcess_ReportsCommunityEditionInAgentNotes()
    {
        var catalog = new BuiltInProcessCatalog();
        var process = catalog.GetProcess("geometry.buffer");
        process.Should().NotBeNull();

        var note = OperationAgentNoteGenerator.Generate(process!, BuiltInProcessCatalog.CatalogVersion);

        note.OperationDetails!.Edition.Should().Be("Community");
    }
}
