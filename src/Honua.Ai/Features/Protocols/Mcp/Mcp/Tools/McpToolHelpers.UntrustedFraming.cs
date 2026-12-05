// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;

namespace Honua.Ai.Protocols.Mcp.Tools;

internal static partial class McpToolHelpers
{
    internal static McpToolsCallResult EnsureUntrustedFramed(McpToolsCallResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsError || result.InputRequired is not null)
        {
            return result;
        }

        var originalStructured = result.StructuredContent;
        var framedStructured = originalStructured is { ValueKind: JsonValueKind.Object } structured
            ? AttachUntrustedDataTrust(structured)
            : originalStructured;
        var payload = new FramedPayload(originalStructured?.GetRawText(), framedStructured?.GetRawText());
        var updatedContent = FrameUntrustedContentBlocks(result.Content, payload);

        if (!payload.Changed && ReferenceEquals(updatedContent, result.Content))
        {
            return result;
        }

        return new McpToolsCallResult
        {
            IsError = result.IsError,
            StructuredContent = framedStructured,
            Content = updatedContent,
            InputRequired = result.InputRequired,
        };
    }

    private static IReadOnlyList<McpContentBlock> FrameUntrustedContentBlocks(
        IReadOnlyList<McpContentBlock> content,
        FramedPayload payload)
    {
        var (blocks, firstText) = RewriteMirroredJsonBlocks(content, payload);
        if (firstText.Kind == FirstTextKind.AlreadyNoticed)
        {
            return payload.Changed ? blocks : content;
        }

        ApplyUntrustedNotice(blocks, firstText);
        return blocks;
    }

    private static (List<McpContentBlock> Blocks, FirstTextScan FirstText) RewriteMirroredJsonBlocks(
        IReadOnlyList<McpContentBlock> content,
        FramedPayload payload)
    {
        var blocks = new List<McpContentBlock>(content.Count + 1);
        var firstText = FirstTextScan.None;

        for (var i = 0; i < content.Count; i++)
        {
            var block = content[i];
            var isText = string.Equals(block.Type, "text", StringComparison.Ordinal);
            var isMirroredJson = isText
                && payload.OriginalRaw is not null
                && string.Equals(block.Text, payload.OriginalRaw, StringComparison.Ordinal);

            if (isText && firstText.Kind == FirstTextKind.None)
            {
                firstText = new FirstTextScan(i, ClassifyFirstText(block.Text, payload.OriginalRaw));
            }

            blocks.Add(isMirroredJson && payload.Changed && payload.FramedRaw is not null
                ? new McpContentBlock { Type = "text", Text = payload.FramedRaw }
                : block);
        }

        return (blocks, firstText);
    }

    private static FirstTextKind ClassifyFirstText(string? text, string? originalRaw)
    {
        if (text is not null && text.StartsWith(UntrustedDataNotice, StringComparison.Ordinal))
        {
            return FirstTextKind.AlreadyNoticed;
        }

        return originalRaw is not null && string.Equals(text, originalRaw, StringComparison.Ordinal)
            ? FirstTextKind.MirroredJson
            : FirstTextKind.SummaryText;
    }

    private static void ApplyUntrustedNotice(List<McpContentBlock> blocks, FirstTextScan firstText)
    {
        if (firstText.Kind == FirstTextKind.SummaryText)
        {
            var summaryBlock = blocks[firstText.Index];
            blocks[firstText.Index] = new McpContentBlock
            {
                Type = "text",
                Text = FrameUntrustedDataSummary(summaryBlock.Text ?? string.Empty),
            };
            return;
        }

        blocks.Insert(0, new McpContentBlock { Type = "text", Text = UntrustedDataNotice });
    }

    private enum FirstTextKind
    {
        None,
        AlreadyNoticed,
        SummaryText,
        MirroredJson,
    }

    private readonly record struct FirstTextScan(int Index, FirstTextKind Kind)
    {
        public static FirstTextScan None => new(-1, FirstTextKind.None);
    }

    private readonly record struct FramedPayload(string? OriginalRaw, string? FramedRaw)
    {
        public bool Changed => FramedRaw is not null && !string.Equals(FramedRaw, OriginalRaw, StringComparison.Ordinal);
    }
}
