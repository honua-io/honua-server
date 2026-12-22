// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Core.Features.Reporting.Domain;

public sealed record AnalysisReportDraft
{
    public required string TemplateId { get; init; }

    public required string TemplateVersion { get; init; }

    public required string ProcessId { get; init; }

    public required string ProcessFamily { get; init; }

    public required IReadOnlyList<AnalysisReportSection> Sections { get; init; }

    // Every narrative slot carries its own paragraph.
    public required IReadOnlyList<NarrativeSlot> NarrativeSlots { get; init; }

    public required AnalysisResultPackage SourcePackage { get; init; }
}

public sealed record NarrativeSlot
{
    public required string SlotId { get; init; }

    public string? Heading { get; init; }

    // The factual paragraph must be safe to render verbatim, apart from the renderer's own escaping.
    public required string DeterministicText { get; init; }
}
