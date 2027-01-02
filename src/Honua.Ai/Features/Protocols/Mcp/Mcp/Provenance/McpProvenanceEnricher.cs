// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Honua.Ai.Protocols.Mcp.Models;
using Honua.Core.Features.Mcp.Provenance;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Ai.Protocols.Mcp.Provenance;

internal sealed record McpProvenanceEnrichRequest
{
    public required string ToolName { get; init; }

    public required McpToolsCallResult Result { get; init; }

    public required McpProvenanceScope Scope { get; init; }
}

internal static class McpProvenanceEnricher
{
    public const int EnvelopeBudgetReserveBytes =
        2048 + McpReplayableRequestSanitizer.MaxCanonicalQueryLength;

    public static readonly TimeSpan DefaultReceiptTtl = TimeSpan.FromDays(30);

    public static async Task<McpToolsCallResult> EnrichAsync(
        HttpContext httpContext,
        McpProvenanceEnrichRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentNullException.ThrowIfNull(request);

        if (request.Result.IsError
            || request.Result.InputRequired is not null
            || !request.Scope.HasData
            || request.Result.StructuredContent is not { ValueKind: JsonValueKind.Object } payload)
        {
            return request.Result;
        }

        var envelope = BuildEnvelope(httpContext, request.Scope, payload);
        McpProvenanceEnvelopeValidator.EnsureValid(envelope, payload);
        await PersistReceiptIfConfiguredAsync(
                httpContext,
                new ReceiptSaveInput(request.ToolName, envelope),
                cancellationToken)
            .ConfigureAwait(false);

        return AttachEnvelope(request.Result, payload, envelope);
    }

    private static McpAnswerProvenanceEnvelope BuildEnvelope(
        HttpContext httpContext,
        McpProvenanceScope scope,
        JsonElement payload)
    {
        var timeProvider = httpContext.RequestServices?.GetService<TimeProvider>() ?? TimeProvider.System;
        var candidateProvider = httpContext.RequestServices?.GetService<IMcpCandidateIdentityProvider>()
            ?? DefaultMcpCandidateIdentityProvider.Instance;
        var candidate = candidateProvider.GetCurrentCandidate();
        var executedAt = ResolveExecutedAt(timeProvider, candidate);
        return new McpAnswerProvenanceEnvelope
        {
            Schema = McpAnswerProvenanceConstants.Schema,
            Candidate = candidate,
            Layers = scope.Layers.ToArray(),
            ExecutedRequests = scope.ExecutedRequests.ToArray(),
            ResultDigest = McpCanonicalDigest.Compute(payload),
            ReceiptId = MintReceiptId(executedAt),
            EvidenceReceiptSchema = McpAnswerProvenanceConstants.EvidenceReceiptSchema,
            ExecutedAt = executedAt,
            Geoprocessing = scope.Geoprocessing,
            LegacyProvenanceUri = scope.LegacyProvenanceUri,
        };
    }

    private static DateTimeOffset ResolveExecutedAt(TimeProvider timeProvider, McpProvenanceCandidate candidate)
    {
        var now = timeProvider.GetUtcNow();
        return candidate.CandidateCutAt is { } cutAt && now < cutAt ? cutAt : now;
    }

    private static string MintReceiptId(DateTimeOffset executedAt)
    {
        var stamp = executedAt.ToUniversalTime().ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var suffix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        return $"rcpt_{stamp}_{suffix}";
    }

    private readonly record struct ReceiptSaveInput(string ToolName, McpAnswerProvenanceEnvelope Envelope);

    private static async Task PersistReceiptIfConfiguredAsync(
        HttpContext httpContext,
        ReceiptSaveInput input,
        CancellationToken cancellationToken)
    {
        var store = httpContext.RequestServices?.GetService<IMcpProvenanceReceiptStore>();
        if (store is null)
        {
            return;
        }

        var caller = McpProvenanceCallerContext.TryResolve(httpContext);
        if (caller is null)
        {
            return;
        }

        var envelope = input.Envelope;
        var record = new McpProvenanceReceiptRecord
        {
            ReceiptId = envelope.ReceiptId,
            TenantId = caller.TenantId,
            ActorId = caller.ActorId,
            ToolName = input.ToolName,
            CandidateDigest = envelope.Candidate.ImageDigest,
            ResultDigest = envelope.ResultDigest,
            RlsPolicyFingerprint = McpProvenanceCallerContext.ResolveRlsPolicyFingerprint(httpContext),
            Envelope = envelope,
            CreatedAt = envelope.ExecutedAt,
            ExpiresAt = envelope.ExecutedAt + DefaultReceiptTtl,
        };

        await store.SaveAsync(record, cancellationToken).ConfigureAwait(false);
    }

    private static McpToolsCallResult AttachEnvelope(
        McpToolsCallResult result,
        JsonElement payload,
        McpAnswerProvenanceEnvelope envelope)
    {
        var enrichedPayload = WriteWithProvenance(payload, envelope);
        var originalText = payload.GetRawText();
        var enrichedText = enrichedPayload.GetRawText();

        var blocks = new List<McpContentBlock>(result.Content.Count);
        for (var i = 0; i < result.Content.Count; i++)
        {
            var block = result.Content[i];
            if (string.Equals(block.Type, "text", StringComparison.Ordinal)
                && string.Equals(block.Text, originalText, StringComparison.Ordinal))
            {
                blocks.Add(new McpContentBlock { Type = block.Type, Text = enrichedText });
            }
            else
            {
                blocks.Add(block);
            }
        }

        return new McpToolsCallResult
        {
            IsError = result.IsError,
            StructuredContent = enrichedPayload,
            Content = blocks,
            Meta = result.Meta,
            InputRequired = result.InputRequired,
        };
    }

    private static JsonElement WriteWithProvenance(JsonElement payload, McpAnswerProvenanceEnvelope envelope)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var property in payload.EnumerateObject())
            {
                if (property.NameEquals(McpAnswerProvenanceConstants.PropertyName))
                {
                    continue;
                }

                property.WriteTo(writer);
            }

            writer.WritePropertyName(McpAnswerProvenanceConstants.PropertyName);
            JsonSerializer.Serialize(writer, envelope, McpProvenanceJsonContext.Default.McpAnswerProvenanceEnvelope);
            writer.WriteEndObject();
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}
