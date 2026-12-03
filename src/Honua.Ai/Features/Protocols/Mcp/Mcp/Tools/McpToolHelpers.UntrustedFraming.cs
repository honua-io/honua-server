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
        var originalRaw = originalStructured?.GetRawText();
        var framedStructured = originalStructured is { ValueKind: JsonValueKind.Object } structured
            ? AttachUntrustedDataTrust(structured)
            : originalStructured;
        var payload = new FramedPayload(originalRaw, framedStructured?.GetRawText());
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
        var blocks = new List<McpContentBlock>(content.Count + 1);
        var firstTextIndex = -1;
        var firstTextIsMirroredJson = false;
        var alreadyNoticed = false;

        for (var i = 0; i < content.Count; i++)
        {
            var block = content[i];
            var isText = string.Equals(block.Type, "text", StringComparison.Ordinal);
            var isMirroredJson = isText
                && payload.OriginalRaw is not null
                && string.Equals(block.Text, payload.OriginalRaw, StringComparison.Ordinal);

            if (isText && firstTextIndex < 0)
            {
                firstTextIndex = i;
                firstTextIsMirroredJson = isMirroredJson;
                alreadyNoticed = block.Text is not null
                    && block.Text.StartsWith(UntrustedDataNotice, StringComparison.Ordinal);
            }

            if (isMirroredJson && payload.Changed && payload.FramedRaw is not null)
            {
                blocks.Add(new McpContentBlock { Type = "text", Text = payload.FramedRaw });
            }
            else
            {
                blocks.Add(block);
            }
        }

        if (alreadyNoticed)
        {
            return payload.Changed ? blocks : content;
        }

        if (firstTextIndex >= 0 && !firstTextIsMirroredJson)
        {
            var summaryBlock = blocks[firstTextIndex];
            blocks[firstTextIndex] = new McpContentBlock
            {
                Type = "text",
                Text = FrameUntrustedDataSummary(summaryBlock.Text ?? string.Empty),
            };
            return blocks;
        }

        blocks.Insert(0, new McpContentBlock { Type = "text", Text = UntrustedDataNotice });
        return blocks;
    }

    private readonly record struct FramedPayload(string? OriginalRaw, string? FramedRaw)
    {
        public bool Changed => FramedRaw is not null && !string.Equals(FramedRaw, OriginalRaw, StringComparison.Ordinal);
    }
}
