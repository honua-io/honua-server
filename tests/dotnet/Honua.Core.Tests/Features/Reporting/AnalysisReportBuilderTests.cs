// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Reporting.Abstractions;
using Honua.Core.Features.Reporting.Domain;
using Honua.Core.Features.Reporting.Services;
using Honua.Core.Features.Reporting.Templates;
using Honua.Core.Features.Reporting;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Options;

namespace Honua.Core.Tests.Features.Reporting;

[Protocol(ProtocolNames.TestQuality)]
public sealed class AnalysisReportBuilderTests
{
    private static readonly DateTimeOffset _fixedInstant = DateTimeOffset.Parse("2026-04-24T10:00:00Z", CultureInfo.InvariantCulture);

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void Build_DeterministicOnly_StampsContractAndTemplateMetadata()
    {
        var builder = CreateBuilder(out _);
        var package = BuildBufferPackage();

        var report = builder.Build("job-123", package);

        report.ReportContractVersion.Should().Be(ReportingConstants.ContractVersionV1);
        report.JobId.Should().Be("job-123");
        report.ResultPackageId.Should().Be("pkg-1");
        report.TemplateId.Should().Be("analysis-report.analytics-buffer-aggregate");
        report.TemplateVersion.Should().Be("1.0.0");
        report.NarrativeMode.Should().Be(NarrativeMode.Deterministic);
        report.ProcessFamily.Should().Be("analytics");
        report.Sections.Should().ContainItemsAssignableTo<AnalysisReportSection>();
        report.Sections.OfType<ProvenanceFooterSection>().Should().HaveCount(1);
        report.Sections.OfType<NarrativeSection>().Single().LlmText.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void Build_BufferAggregateWithoutDissolvedMetadata_DoesNotClaimWithoutDissolution()
    {
        var builder = CreateBuilder(out _);
        var package = AnalysisResultPackage.CreateCompleted(
            resultPackageId: "pkg-buf-empty",
            summary: new ResultSummary { Title = "Buffer result" },
            artifacts: [new ArtifactRef { ArtifactId = "a-1", Kind = ArtifactKind.FeatureLayer, Label = "out", Metadata = new Dictionary<string, string>() }],
            workspaceRefs: [],
            provenance: new ProvenanceRecord { Sources = [], ProcessDefinitions = ["analytics.buffer-aggregate"] });

        var report = builder.Build("job-buf-empty", package);

        var summary = report.Sections.OfType<NarrativeSection>().Single().DeterministicText;
        summary.Should().NotContain("without dissolution");
        summary.Should().Contain("not recorded");
    }

    [UnitTheory]
    [InlineData("analytics.density", "Bin mode", "hex")]
    [InlineData("generalization.dissolve", "Geometry union", "Enabled")]
    [InlineData("surface.slope", "Units", "degrees")]
    [Operation(Operations.Metadata)]
    public void Build_TemplateWithoutParameterMetadata_DoesNotFabricateDefaultValues(
        string processId,
        string metricLabel,
        string fabricatedDefault)
    {
        var builder = CreateBuilder(out _);
        var package = AnalysisResultPackage.CreateCompleted(
            resultPackageId: $"pkg-{processId}",
            summary: new ResultSummary { Title = "Analysis result" },
            artifacts: [new ArtifactRef { ArtifactId = "a-1", Kind = ArtifactKind.File, Label = "out", Metadata = new Dictionary<string, string>() }],
            workspaceRefs: [],
            provenance: new ProvenanceRecord { Sources = [], ProcessDefinitions = [processId] });

        var report = builder.Build($"job-{processId}", package);

        var metric = report.Sections.OfType<KeyMetricSection>().Single(section => section.Label == metricLabel);
        metric.Value.Should().NotBe(fabricatedDefault);
        metric.Value.Should().Be("Not recorded");
    }

    [UnitTheory]
    [InlineData("analytics.buffer-aggregate", GeoprocessingWorkflowStatus.Failed)]
    [InlineData("analytics.buffer-aggregate", GeoprocessingWorkflowStatus.Cancelled)]
    [InlineData("analytics.density", GeoprocessingWorkflowStatus.Failed)]
    [InlineData("analytics.density", GeoprocessingWorkflowStatus.Cancelled)]
    [InlineData("generalization.dissolve", GeoprocessingWorkflowStatus.Failed)]
    [InlineData("generalization.dissolve", GeoprocessingWorkflowStatus.Cancelled)]
    [InlineData("surface.slope", GeoprocessingWorkflowStatus.Failed)]
    [InlineData("surface.slope", GeoprocessingWorkflowStatus.Cancelled)]
    [InlineData("tooling.unknown", GeoprocessingWorkflowStatus.Failed)]
    [InlineData("tooling.unknown", GeoprocessingWorkflowStatus.Cancelled)]
    [Operation(Operations.Metadata)]
    public void Build_IncompleteAnalysis_DoesNotClaimCompletion(
        string processId,
        GeoprocessingWorkflowStatus status)
    {
        var builder = CreateBuilder(out _);
        var error = status == GeoprocessingWorkflowStatus.Failed
            ? new GeoprocessingError { Kind = GeoprocessingErrorKind.ExecutionFailed, Message = "worker crashed" }
            : new GeoprocessingError { Kind = GeoprocessingErrorKind.Cancelled, Message = "cancelled by operator" };
        var package = BuildIncompletePackage(processId, status, error);

        var report = builder.Build($"job-{processId}-{status}", package);

        var summary = report.Sections.OfType<NarrativeSection>().Single().DeterministicText;
        summary.Should().Contain("did not complete");
        summary.Should().Contain(status.ToString());
        summary.Should().Contain(error.Message);
        summary.Should().NotContain("completed", "incomplete runs must not claim completion");
        summary.Should().NotContain("was computed", "incomplete slope runs must not claim slope was computed");
        summary.Should().NotContain("This run applied", "incomplete buffer runs must not claim success");
        summary.Should().NotContain("Density binning ran", "incomplete density runs must not claim success");
        var errorsTable = report.Sections.OfType<TableSection>()
            .Should().ContainSingle(table => table.Columns.SequenceEqual(new[] { "Kind", "Message" })).Subject;
        errorsTable.Rows.Should().ContainSingle(row =>
            row.SequenceEqual(new[] { error.Kind.ToString(), error.Message }));
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void Build_InlineDataUriArtifact_RendersShortDescriptionInsteadOfEncodedData()
    {
        var builder = CreateBuilder(out _);
        const string encodedPayload = "eyJ0eXBlIjoiRmVhdHVyZUNvbGxlY3Rpb24iLCJmZWF0dXJlcyI6W119";
        var package = AnalysisResultPackage.CreateCompleted(
            resultPackageId: "pkg-inline",
            summary: new ResultSummary { Title = "Inline result" },
            artifacts:
            [
                new ArtifactRef
                {
                    ArtifactId = "a-inline",
                    Kind = ArtifactKind.File,
                    Label = "geojson output",
                    Uri = $"data:application/geo+json;base64,{encodedPayload}",
                    ContentType = "application/geo+json"
                }
            ],
            workspaceRefs: [],
            provenance: new ProvenanceRecord { Sources = [], ProcessDefinitions = ["tooling.inline"] });

        var report = builder.Build("job-inline", package);

        var artifactsTable = report.Sections.OfType<TableSection>().Single();
        var uriCell = artifactsTable.Rows.Single()[3];
        uriCell.Should().Be("Inline application/geo+json (42 B)");
        uriCell.Should().NotContain(encodedPayload);
        uriCell.Should().NotStartWith("data:");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void Build_UnknownProcess_UsesGenericTemplate()
    {
        var builder = CreateBuilder(out _);
        var package = AnalysisResultPackage.CreateCompleted(
            resultPackageId: "pkg-generic",
            summary: new ResultSummary { Title = "Unknown process" },
            artifacts: Array.Empty<ArtifactRef>(),
            workspaceRefs: Array.Empty<WorkspaceRef>(),
            provenance: new ProvenanceRecord
            {
                Sources = Array.Empty<ProvenanceSource>(),
                ProcessDefinitions = new[] { "tooling.unknown" }
            });

        var report = builder.Build("job-unknown", package);

        report.TemplateId.Should().Be(ReportingConstants.GenericTemplateId);
        report.ProcessId.Should().Be("tooling.unknown");
        report.ProcessFamily.Should().Be("tooling");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void Build_StableReportId_IsIdempotentForSamePackage()
    {
        var builder = CreateBuilder(out _);
        var package = BuildBufferPackage();

        var first = builder.Build("job-123", package);
        var second = builder.Build("job-123", package);

        first.ReportId.Should().Be(second.ReportId);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void Build_AppliesMaxTableRowsCapAcrossArtifactAssumptionAndErrorTables()
    {
        var builder = CreateBuilder(out _, maxTableRows: 1);
        var package = BuildFailedGenericPackage();

        var report = builder.Build("job-cap", package);

        var tables = report.Sections.OfType<TableSection>().ToList();
        tables.Should().HaveCountGreaterThanOrEqualTo(3,
            "the failed generic package should produce errors, artifacts, and assumptions tables");

        foreach (var table in tables)
        {
            table.Rows.Should().HaveCount(1, "MaxTableRows=1 should bind every TableSection");
            table.TruncatedRowCount.Should().BeGreaterThan(0, "rows beyond the cap must be reflected in TruncatedRowCount");
        }
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void Build_AllowsMaxTableRowsAboveTwoHundred()
    {
        // Use more than 200 rows and a configured cap of 250: artifact and assumption
        // tables must retain all 250 rows inside the cap and truncate the overflow.
        const int packageRows = 280;
        const int configuredCap = 250;

        var builder = CreateBuilder(out _, maxTableRows: configuredCap);
        var package = BuildLargeGenericPackage(packageRows);

        var report = builder.Build("job-large", package);

        var tables = report.Sections.OfType<TableSection>().ToList();
        var artifactsTable = tables.Single(table =>
            table.Columns.SequenceEqual(new[] { "Artifact ID", "Kind", "Label", "URI", "Content Type" }));
        var assumptionsTable = tables.Single(table =>
            table.Columns.SequenceEqual(new[] { "Assumption" }));

        foreach (var table in new[] { artifactsTable, assumptionsTable })
        {
            table.Rows.Should().HaveCount(configuredCap,
                "operator-configured MaxTableRows above 200 must override any legacy template-local 200-row clamp");
            table.TruncatedRowCount.Should().Be(packageRows - configuredCap,
                "the truncation count must reflect rows trimmed at the configured cap");
        }
    }

    private static AnalysisReportBuilder CreateBuilder(
        out AnalysisReportTemplateRegistry registry,
        int? maxTableRows = null)
    {
        var templates = new IAnalysisReportTemplate[]
        {
            new GenericAnalysisReportTemplate(),
            new AnalyticsBufferAggregateReportTemplate(),
            new AnalyticsDensityReportTemplate(),
            new SurfaceSlopeReportTemplate(),
            new GeneralizationDissolveReportTemplate()
        };
        registry = new AnalysisReportTemplateRegistry(templates);
        var configuration = new ReportingConfiguration();
        if (maxTableRows is int cap)
        {
            configuration.MaxTableRows = cap;
        }
        var options = Options.Create(configuration);
        return new AnalysisReportBuilder(
            registry,
            options,
            new FixedTimeProvider(_fixedInstant));
    }

    private static AnalysisResultPackage BuildBufferPackage()
    {
        var artifact = new ArtifactRef
        {
            ArtifactId = "artifact-1",
            Kind = ArtifactKind.FeatureLayer,
            Label = "Buffered places",
            Metadata = new Dictionary<string, string>
            {
                ["distance"] = "500",
                ["unit"] = "meters",
                ["bufferedFeatureCount"] = "42",
                ["dissolvedFeatureCount"] = "7",
                ["totalAreaSquareMeters"] = "123456.789"
            }
        };

        return AnalysisResultPackage.CreateCompleted(
            resultPackageId: "pkg-1",
            summary: new ResultSummary
            {
                Title = "Buffered places",
                Description = "500m buffers applied to seed places, dissolved per group."
            },
            artifacts: new[] { artifact },
            workspaceRefs: Array.Empty<WorkspaceRef>(),
            provenance: new ProvenanceRecord
            {
                Sources = new[]
                {
                    new ProvenanceSource { SourceId = "places", Description = "Seed places layer" }
                },
                ProcessDefinitions = new[] { "analytics.buffer-aggregate" },
                ExecutedAt = DateTimeOffset.Parse("2026-04-24T09:55:00Z", CultureInfo.InvariantCulture),
                GeneratedArtifactIds = new[] { "artifact-1" }
            },
            assumptions: new[] { "Input places are in EPSG:4326." });
    }

    private static AnalysisResultPackage BuildIncompletePackage(
        string processId,
        GeoprocessingWorkflowStatus status,
        GeoprocessingError error)
    {
        var provenance = new ProvenanceRecord { Sources = [], ProcessDefinitions = [processId] };
        return status == GeoprocessingWorkflowStatus.Failed
            ? AnalysisResultPackage.CreateFailed($"pkg-{processId}-{status}", new ResultSummary { Title = "Incomplete analysis" }, [error], provenance)
            : AnalysisResultPackage.CreateCompleted($"pkg-{processId}-{status}", new ResultSummary { Title = "Cancelled analysis" }, [], [], provenance) with
            {
                Status = GeoprocessingWorkflowStatus.Cancelled,
                Errors = [error]
            };
    }

    private static AnalysisResultPackage BuildFailedGenericPackage()
    {
        var artifacts = new[]
        {
            new ArtifactRef { ArtifactId = "a1", Kind = ArtifactKind.FeatureLayer, Label = "L1" },
            new ArtifactRef { ArtifactId = "a2", Kind = ArtifactKind.FeatureLayer, Label = "L2" },
            new ArtifactRef { ArtifactId = "a3", Kind = ArtifactKind.FeatureLayer, Label = "L3" }
        };
        var package = AnalysisResultPackage.CreateFailed(
            resultPackageId: "pkg-cap",
            summary: new ResultSummary { Title = "Failed run" },
            errors: new[]
            {
                new GeoprocessingError { Kind = GeoprocessingErrorKind.ValidationFailed, Message = "e1" },
                new GeoprocessingError { Kind = GeoprocessingErrorKind.ValidationFailed, Message = "e2" },
                new GeoprocessingError { Kind = GeoprocessingErrorKind.ValidationFailed, Message = "e3" }
            },
            provenance: new ProvenanceRecord
            {
                Sources = Array.Empty<ProvenanceSource>(),
                ProcessDefinitions = new[] { "tooling.unknown" },
                Assumptions = new[] { "p1", "p2", "p3" }
            });
        return package with
        {
            Artifacts = artifacts,
            Assumptions = new[] { "u1", "u2", "u3" }
        };
    }

    private static AnalysisResultPackage BuildLargeGenericPackage(int rowCount)
    {
        var artifacts = Enumerable
            .Range(0, rowCount)
            .Select(i => new ArtifactRef
            {
                ArtifactId = $"a{i}",
                Kind = ArtifactKind.FeatureLayer,
                Label = $"L{i}"
            })
            .ToArray();
        var assumptions = Enumerable
            .Range(0, rowCount)
            .Select(i => $"u{i}")
            .ToArray();
        var package = AnalysisResultPackage.CreateCompleted(
            resultPackageId: "pkg-large",
            summary: new ResultSummary { Title = "Large run" },
            artifacts: artifacts,
            workspaceRefs: Array.Empty<WorkspaceRef>(),
            provenance: new ProvenanceRecord
            {
                Sources = Array.Empty<ProvenanceSource>(),
                ProcessDefinitions = new[] { "tooling.large" }
            },
            assumptions: assumptions);
        return package;
    }

    private sealed class FixedTimeProvider : TimeProvider
    {
        private readonly DateTimeOffset _now;

        public FixedTimeProvider(DateTimeOffset now)
        {
            _now = now;
        }

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
