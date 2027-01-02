// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Reporting.Abstractions;
using Honua.Core.Features.Reporting.Domain;

namespace Honua.Core.Features.Reporting.Templates;

internal sealed class AnalyticsBufferAggregateReportTemplate : IAnalysisReportTemplate
{
    private const string ProcessIdentifier = "analytics.buffer-aggregate";

    public string ProcessId => ProcessIdentifier;

    public string TemplateId => "analysis-report.analytics-buffer-aggregate";

    public string TemplateVersion => "1.0.0";

    public AnalysisReportDraft Build(AnalysisResultPackage package)
    {
        ArgumentNullException.ThrowIfNull(package);

        var sections = new List<AnalysisReportSection>();
        sections.AddRange(TemplateBuildHelpers.BuildHeader(package));
        sections.AddRange(TemplateBuildHelpers.BuildErrorsSection(package));

        var distance = TemplateBuildHelpers.TryGetMetadataDouble(package, "distance");
        var unit = TemplateBuildHelpers.FirstArtifactMetadata(package, "unit");
        var dissolve = TemplateBuildHelpers.FirstArtifactMetadata(package, "dissolve");
        var bufferedCount = TemplateBuildHelpers.TryGetMetadataDouble(package, "bufferedFeatureCount");
        var dissolvedCount = TemplateBuildHelpers.TryGetMetadataDouble(package, "dissolvedFeatureCount");
        var totalArea = TemplateBuildHelpers.TryGetMetadataDouble(package, "totalAreaSquareMeters");

        sections.Add(new HeadingSection { Text = "Buffer Parameters", Level = 2 });

        if (distance is { } d)
        {
            sections.Add(new KeyMetricSection
            {
                Label = "Buffer distance",
                Value = TemplateBuildHelpers.FormatNumber(d),
                Unit = unit
            });
        }
        else
        {
            var unitClause = unit is null ? string.Empty : $" (unit declared as {unit})";
            sections.Add(new ParagraphSection
            {
                Text = $"Buffer distance was not recorded on the result package{unitClause}."
            });
        }

        if (bufferedCount is { } bc)
        {
            sections.Add(new KeyMetricSection
            {
                Label = "Buffered features",
                Value = bc.ToString("N0", CultureInfo.InvariantCulture)
            });
        }

        if (dissolvedCount is { } dc)
        {
            sections.Add(new KeyMetricSection
            {
                Label = "Dissolved groups",
                Value = dc.ToString("N0", CultureInfo.InvariantCulture)
            });
        }

        if (totalArea is { } area)
        {
            sections.Add(new KeyMetricSection
            {
                Label = "Total buffered area",
                Value = TemplateBuildHelpers.FormatNumber(area),
                Unit = "m²"
            });
        }

        sections.AddRange(TemplateBuildHelpers.BuildArtifactsSection(package, int.MaxValue));
        sections.AddRange(TemplateBuildHelpers.BuildAssumptionsSection(package, int.MaxValue));

        var narrative = new NarrativeSlot
        {
            SlotId = "summary",
            Heading = "Summary",
            DeterministicText = package.Status == GeoprocessingWorkflowStatus.Completed
                ? BuildDeterministicSummary(new() { Distance = distance, Unit = unit, Dissolve = dissolve, BufferedCount = bufferedCount, DissolvedCount = dissolvedCount, TotalArea = totalArea })
                : TemplateBuildHelpers.BuildIncompleteSummary("Buffer aggregate analysis", package)
        };

        return new AnalysisReportDraft
        {
            TemplateId = TemplateId,
            TemplateVersion = TemplateVersion,
            ProcessId = ProcessIdentifier,
            ProcessFamily = "analytics",
            Sections = sections,
            NarrativeSlots = new[] { narrative },
            SourcePackage = package
        };
    }

    private sealed record BufferSummaryMetrics
    {
        public double? Distance { get; init; }
        public string? Unit { get; init; }
        public string? Dissolve { get; init; }
        public double? BufferedCount { get; init; }
        public double? DissolvedCount { get; init; }
        public double? TotalArea { get; init; }
    }

    private static string BuildDeterministicSummary(BufferSummaryMetrics metrics)
    {
        var unitLabel = metrics.Unit ?? "not recorded";
        var distancePhrase = metrics.Distance is { } d
            ? (metrics.Unit is null
                ? $"a buffer of {TemplateBuildHelpers.FormatNumber(d)} (unit not recorded)"
                : $"a buffer of {TemplateBuildHelpers.FormatNumber(d)} {metrics.Unit}")
            : $"a buffer (distance unrecorded; unit {unitLabel})";

        var bufferedPhrase = metrics.BufferedCount is { } bc
            ? $"buffered {bc.ToString("N0", CultureInfo.InvariantCulture)} feature(s)"
            : "buffered the input features";

        var dissolvedPhrase = metrics.DissolvedCount is { } dc
            ? $"and dissolved them into {dc.ToString("N0", CultureInfo.InvariantCulture)} group(s)"
            : bool.TryParse(metrics.Dissolve, out var dissolveFlag)
                ? (dissolveFlag ? "with dissolution enabled (group count not recorded)" : "without dissolution")
                : "(dissolution status not recorded)";

        var areaPhrase = metrics.TotalArea is { } area
            ? $"covering {TemplateBuildHelpers.FormatNumber(area)} m²"
            : null;

        var sentence = $"This run applied {distancePhrase}, {bufferedPhrase} {dissolvedPhrase}";
        return areaPhrase is null ? sentence + "." : sentence + " " + areaPhrase + ".";
    }
}
