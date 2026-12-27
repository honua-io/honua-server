// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;

namespace Honua.Core.Features.Metadata.AgentNotes;

public static class AgentNoteMarkdownRenderer
{
    public static string Render(AgentNoteDocument note)
    {
        ArgumentNullException.ThrowIfNull(note);
        AgentNoteValidator.EnsureValid(note);

        var safeTitle = AgentNoteUntrustedTextSanitizer.EscapeMarkdownInline(note.Title, 256);
        var builder = new StringBuilder(1024);
        builder.Append("# ").Append(safeTitle).Append(" (`").Append(note.Id).Append("`)\n\n");
        builder.Append("- Kind: `").Append(note.Kind).Append("`\n");
        builder.Append("- Source catalog: `").Append(note.SourceCatalog.Path)
            .Append("` (`").Append(note.SourceCatalog.Sha256).Append("`)\n");
        builder.Append("- Metadata path: `").Append(note.StableUrls.Metadata).Append("`\n");
        builder.Append("- MCP resource: `").Append(note.StableUrls.McpResource).Append("`\n");

        AppendCapabilities(builder, note.DeclaredCapabilities);
        AppendLayerDetails(builder, note.LayerDetails);
        AppendOperationDetails(builder, note.OperationDetails);
        AppendQueryPatterns(builder, note.QueryPatterns);
        AppendCaveats(builder, note.Caveats);

        return builder.ToString();
    }

    private static void AppendCapabilities(StringBuilder builder, IReadOnlyList<string> capabilities)
    {
        builder.Append("\n## Declared capabilities\n\n");
        for (var i = 0; i < capabilities.Count; i++)
        {
            builder.Append("- `").Append(capabilities[i]).Append("`\n");
        }
    }

    private static void AppendLayerDetails(StringBuilder builder, AgentNoteLayerDetails? details)
    {
        if (details is null)
        {
            return;
        }

        builder.Append("\n## Layer details\n\n");
        builder.Append("- Storage SRID: `EPSG:")
            .Append(details.StorageSrid.ToString(CultureInfo.InvariantCulture)).Append("`\n");
        builder.Append("- Reprojection policy: ")
            .Append(AgentNoteUntrustedTextSanitizer.EscapeMarkdownInline(details.ReprojectionPolicy, 256)).Append('\n');
        builder.Append("- ID allocation: `").Append(details.IdAllocation).Append("`\n");

        if (!string.IsNullOrWhiteSpace(details.License))
        {
            builder.Append("- License (untrusted metadata): ")
                .Append(AgentNoteUntrustedTextSanitizer.EscapeMarkdownInline(details.License, 256)).Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(details.Attribution))
        {
            builder.Append("- Attribution (untrusted metadata): ")
                .Append(AgentNoteUntrustedTextSanitizer.EscapeMarkdownInline(details.Attribution, 512)).Append('\n');
        }

        if (details.Fields.Count > 0)
        {
            builder.Append("\n### Visible fields\n\n");
            builder.Append("| Name | Type | Nullable |\n| --- | --- | --- |\n");
            for (var i = 0; i < details.Fields.Count; i++)
            {
                var field = details.Fields[i];
                builder.Append("| `")
                    .Append(AgentNoteUntrustedTextSanitizer.EscapeMarkdownInline(field.Name, 128))
                    .Append("` | `").Append(field.Type).Append("` | ")
                    .Append(field.Nullable ? "yes" : "no").Append(" |\n");
            }
        }
    }

    private static void AppendOperationDetails(StringBuilder builder, AgentNoteOperationDetails? details)
    {
        if (details is null)
        {
            return;
        }

        builder.Append("\n## Operation details\n\n");
        builder.Append("- Capability key: `").Append(details.CapabilityKey).Append("`\n");
        builder.Append("- Category: `").Append(details.Category).Append("`\n");
        builder.Append("- Edition: `").Append(details.Edition).Append("`\n");
        if (!string.IsNullOrWhiteSpace(details.Status))
        {
            builder.Append("- Status: `").Append(details.Status).Append("`\n");
        }

        builder.Append("- Parameters: ")
            .Append(details.EntryCount.ToString(CultureInfo.InvariantCulture)).Append('\n');
    }

    private static void AppendQueryPatterns(StringBuilder builder, IReadOnlyList<AgentNoteQueryPattern> patterns)
    {
        if (patterns.Count == 0)
        {
            return;
        }

        builder.Append("\n## Query patterns\n\n");
        for (var i = 0; i < patterns.Count; i++)
        {
            var pattern = patterns[i];
            builder.Append("- [").Append(pattern.Protocol).Append("] ")
                .Append(AgentNoteUntrustedTextSanitizer.EscapeMarkdownInline(pattern.Description, 256))
                .Append(": `").Append(pattern.Command).Append("`\n");
        }
    }

    private static void AppendCaveats(StringBuilder builder, IReadOnlyList<string> caveats)
    {
        if (caveats.Count == 0)
        {
            return;
        }

        builder.Append("\n## Caveats\n\n");
        for (var i = 0; i < caveats.Count; i++)
        {
            builder.Append("- ")
                .Append(AgentNoteUntrustedTextSanitizer.EscapeMarkdownInline(caveats[i], 512))
                .Append('\n');
        }
    }
}
