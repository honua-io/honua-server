// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Reporting.Abstractions;
using Honua.Core.Features.Reporting.Domain;

namespace Honua.Core.Features.Reporting.Templates;

internal sealed class GeneralizationDissolveReportTemplate : IAnalysisReportTemplate
{
    private const string ProcessIdentifier = "generalization.dissolve";

    public string ProcessId => ProcessIdentifier;

    public string TemplateId => "analysis-report.generalization-dissolve";

    public string TemplateVersion => "1.0.0";

    public AnalysisReportDraft Build(AnalysisResultPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);

        var sections = new List<AnalysisReportSection>();
        sections.AddRange(TemplateBuildHelpers.BuildHeader(package));
        sections.AddRange(TemplateBuildHelpers.BuildErrorsSection(package));

        var inputCount = TemplateBuildHelpers.TryGetMetadataDouble(package, "inputFeatureCount");
        var outputCount = TemplateBuildHelpers.TryGetMetadataDouble(package, "outputFeatureCount");
        var groupByFields = TemplateBuildHelpers.FirstArtifactMetadata(package, "groupByFields");
        var dissolved = TemplateBuildHelpers.FirstArtifactMetadata(package, "dissolve");

        sections.Add(new HeadingSection { Text = "Dissolve Parameters", Level = 2 });
        sections.Add(new KeyMetricSection
        {
            Label = "Geometry union",
            Value = bool.TryParse(dissolved, out var dissolvedFlag)
                ? (dissolvedFlag ? "Enabled" : "Disabled")
                : "Not recorded"
        });

        if (!string.IsNullOrEmpty(groupByFields))
        {
            sections.Add(new KeyMetricSection
            {
                Label = "Group-by fields",
                Value = groupByFields
            });
        }

        if (inputCount is not null || outputCount is not null)
        {
            sections.Add(new HeadingSection { Text = "Feature Counts", Level = 2 });
            if (inputCount is { } ic)
            {
                sections.Add(new KeyMetricSection { Label = "Input features", Value = ic.ToString("N0", CultureInfo.InvariantCulture) });
            }
            if (outputCount is { } oc)
            {
                sections.Add(new KeyMetricSection { Label = "Output features", Value = oc.ToString("N0", CultureInfo.InvariantCulture) });
            }
        }

        sections.AddRange(TemplateBuildHelpers.BuildArtifactsSection(package, int.MaxValue));
        sections.AddRange(TemplateBuildHelpers.BuildAssumptionsSection(package, int.MaxValue));

        var narrative = new NarrativeSlot
        {
            SlotId = "summary",
            Heading = "Summary",
            DeterministicText = package.Status == GeoprocessingWorkflowStatus.Succeeded
                ? BuildDeterministicSummary(inputCount, outputCount, groupByFields)
                : TemplateBuildHelpers.BuildIncompleteSummary("Dissolve", package)
        };

        return new AnalysisReportDraft
        {
            TemplateId = TemplateId,
            TemplateVersion = TemplateVersion,
            ProcessId = ProcessIdentifier,
            ProcessFamily = "generalization",
            Sections = sections,
            NarrativeSlots = new[] { narrative },
            SourcePackage = package
        };
    }

    private static string BuildDeterministicSummary(double? inputCount, double? outputCount, string? groupByFields)
    {
        var groupPhrase = string.IsNullOrEmpty(groupByFields)
            ? "without explicit grouping"
            : $"grouped by {groupByFields}";

        return (inputCount, outputCount) switch
        {
            ({ } ic, { } oc) => $"Dissolve {groupPhrase} reduced {ic.ToString("N0", CultureInfo.InvariantCulture)} input feature(s) to {oc.ToString("N0", CultureInfo.InvariantCulture)} output feature(s).",
            (null, { } oc) => $"Dissolve {groupPhrase} produced {oc.ToString("N0", CultureInfo.InvariantCulture)} output feature(s).",
            ({ } ic, null) => $"Dissolve {groupPhrase} consumed {ic.ToString("N0", CultureInfo.InvariantCulture)} input feature(s); the output count was not recorded.",
            _ => $"Dissolve completed {groupPhrase}; feature counts were not recorded on the result package."
        };
    }
}
