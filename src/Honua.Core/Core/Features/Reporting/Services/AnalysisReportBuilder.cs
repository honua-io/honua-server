// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Reporting.Domain;
using Honua.Core.Features.Reporting.Templates;
using Microsoft.Extensions.Options;

namespace Honua.Core.Features.Reporting.Services;

public sealed class AnalysisReportBuilder
{
    private readonly AnalysisReportTemplateRegistry _templates;
    private readonly ReportingConfiguration _configuration;
    private readonly TimeProvider _timeProvider;

    public AnalysisReportBuilder(
        AnalysisReportTemplateRegistry templates,
        IOptions<ReportingConfiguration> configuration,
        TimeProvider timeProvider)
    {
        _templates = templates;
        _configuration = configuration.Value;
        _timeProvider = timeProvider;
    }

    public AnalysisReport Build(string jobId, AnalysisResultPackage package)
    {
        ArgumentException.ThrowIfNullOrEmpty(jobId);
        ArgumentNullException.ThrowIfNull(package);

        var template = _templates.ResolveOrFallback(ResolveProcessId(package));
        var draft = template.Build(package);
        var generatedAt = _timeProvider.GetUtcNow();
        var sections = ComposeSections(draft, TemplateBuildHelpers.BuildProvenanceFooter(jobId, package, generatedAt), _configuration.MaxTableRows);

        return new AnalysisReport
        {
            ReportId = BuildReportId(jobId, package),
            ReportContractVersion = ReportingConstants.ContractVersionV1,
            JobId = jobId,
            ResultPackageId = package.ResultPackageId,
            ProcessId = draft.ProcessId,
            ProcessFamily = draft.ProcessFamily,
            TemplateId = draft.TemplateId,
            TemplateVersion = draft.TemplateVersion,
            Summary = package.Summary,
            Sections = sections,
            NarrativeMode = NarrativeMode.Deterministic,
            Provenance = package.Provenance,
            GeneratedAt = generatedAt,
            Assumptions = package.Assumptions
        };
    }

    private static List<AnalysisReportSection> ComposeSections(
        AnalysisReportDraft draft, AnalysisReportSection provenanceFooter, int maxTableRows)
    {
        var sections = new List<AnalysisReportSection>(draft.Sections.Count + draft.NarrativeSlots.Count + 1);
        foreach (var section in draft.Sections)
        {
            sections.Add(EnforceTableRowCap(section, maxTableRows));
        }

        foreach (var slot in draft.NarrativeSlots)
        {
            if (!string.IsNullOrEmpty(slot.Heading))
            {
                sections.Add(new HeadingSection { Text = slot.Heading, Level = 2 });
            }

            sections.Add(new NarrativeSection
            {
                SlotId = slot.SlotId,
                DeterministicText = slot.DeterministicText,
                Mode = NarrativeMode.Deterministic
            });
        }

        sections.Add(provenanceFooter);
        return sections;
    }

    private static AnalysisReportSection EnforceTableRowCap(AnalysisReportSection section, int maxRows)
    {
        if (section is not TableSection table || table.Rows.Count <= maxRows)
        {
            return section;
        }

        var trimmed = new List<IReadOnlyList<string>>(maxRows);
        for (var i = 0; i < maxRows; i++)
        {
            trimmed.Add(table.Rows[i]);
        }

        return table with
        {
            Rows = trimmed,
            TruncatedRowCount = table.TruncatedRowCount + (table.Rows.Count - maxRows)
        };
    }

    private static string BuildReportId(string jobId, AnalysisResultPackage package)
    {
        var input = string.Create(
            CultureInfo.InvariantCulture,
            $"{jobId}|{ReportingConstants.ContractVersionV1}|{package.ResultPackageId}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        var fingerprint = Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
        return $"report-{jobId}-{fingerprint}";
    }

    private static string ResolveProcessId(AnalysisResultPackage package)
    {
        if (package.Provenance.ProcessDefinitions.Count > 0)
        {
            return package.Provenance.ProcessDefinitions[0];
        }
        return string.Empty;
    }
}
