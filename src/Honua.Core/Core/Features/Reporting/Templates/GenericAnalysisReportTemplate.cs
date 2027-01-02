// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Reporting.Abstractions;
using Honua.Core.Features.Reporting.Domain;

namespace Honua.Core.Features.Reporting.Templates;

internal sealed class GenericAnalysisReportTemplate : IAnalysisReportTemplate
{
    public string ProcessId => "*";

    public string TemplateId => ReportingConstants.GenericTemplateId;

    public string TemplateVersion => "1.0.0";

    public AnalysisReportDraft Build(AnalysisResultPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);

        var processId = package.Provenance.ProcessDefinitions.Count > 0
            ? package.Provenance.ProcessDefinitions[0]
            : "unknown";
        var family = TemplateBuildHelpers.ResolveProcessFamily(processId);

        var sections = new List<AnalysisReportSection>();
        sections.AddRange(TemplateBuildHelpers.BuildHeader(package));
        sections.AddRange(TemplateBuildHelpers.BuildErrorsSection(package));

        sections.AddRange(TemplateBuildHelpers.BuildArtifactsSection(package, int.MaxValue));
        sections.AddRange(TemplateBuildHelpers.BuildAssumptionsSection(package, int.MaxValue));

        var narrative = new NarrativeSlot
        {
            SlotId = "summary",
            Heading = "Summary",
            DeterministicText = package.Status == GeoprocessingWorkflowStatus.Completed
                ? BuildDeterministicSummary(package, processId)
                : TemplateBuildHelpers.BuildIncompleteSummary($"Process '{processId}'", package)
        };

        return new AnalysisReportDraft
        {
            TemplateId = TemplateId,
            TemplateVersion = TemplateVersion,
            ProcessId = processId,
            ProcessFamily = family,
            Sections = sections,
            NarrativeSlots = new[] { narrative },
            SourcePackage = package
        };
    }

    private static string BuildDeterministicSummary(AnalysisResultPackage package, string processId)
    {
        var artifactCount = package.Artifacts.Count;
        var summaryDescription = string.IsNullOrWhiteSpace(package.Summary.Description)
            ? package.Summary.Title
            : package.Summary.Description;

        var artifactPhrase = artifactCount switch
        {
            0 => "no output artifacts",
            1 => "1 output artifact",
            _ => $"{artifactCount} output artifacts"
        };

        return $"Process '{processId}' completed with status {package.Status} and produced {artifactPhrase}. {summaryDescription}".Trim();
    }
}
