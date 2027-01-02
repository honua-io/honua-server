// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Honua.Core.Features.Mcp.Provenance;

public sealed record McpProvenanceReceiptRecord
{
    public required string ReceiptId { get; init; }

    public required string TenantId { get; init; }

    public required string ActorId { get; init; }

    public required string ToolName { get; init; }

    public required string CandidateDigest { get; init; }

    public required string ResultDigest { get; init; }

    public string? RlsPolicyFingerprint { get; init; }

    public required McpAnswerProvenanceEnvelope Envelope { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public McpProvenanceReceiptView ToView() => new()
    {
        ReceiptId = ReceiptId,
        ToolName = ToolName,
        CandidateDigest = CandidateDigest,
        ResultDigest = ResultDigest,
        RlsPolicyFingerprint = RlsPolicyFingerprint,
        CreatedAt = CreatedAt,
        ExpiresAt = ExpiresAt,
        Provenance = Envelope,
    };

    public void EnsureValidForStorage()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ReceiptId);
        ArgumentNullException.ThrowIfNull(TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ActorId);
        ArgumentException.ThrowIfNullOrWhiteSpace(ToolName);
        McpProvenanceEnvelopeValidator.EnsureValid(Envelope);
        if (!string.Equals(ReceiptId, Envelope.ReceiptId, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"ReceiptId '{ReceiptId}' must match envelope receipt_id '{Envelope.ReceiptId}'.",
                nameof(ReceiptId));
        }
    }
}

public sealed record McpProvenanceReceiptAccessContext
{
    public required string TenantId { get; init; }

    public required string ActorId { get; init; }

    public bool IsPlatformAdmin { get; init; }

    public bool CanRead(McpProvenanceReceiptRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (!string.Equals(record.TenantId, TenantId, StringComparison.Ordinal))
        {
            return false;
        }

        return IsPlatformAdmin
            || string.Equals(record.ActorId, ActorId, StringComparison.Ordinal);
    }
}

public interface IMcpProvenanceReceiptStore
{
    Task SaveAsync(McpProvenanceReceiptRecord record, CancellationToken cancellationToken = default);

    Task<McpProvenanceReceiptRecord?> TryGetAuthorizedAsync(
        string receiptId,
        McpProvenanceReceiptAccessContext caller,
        CancellationToken cancellationToken = default);

    Task<int> SweepExpiredAsync(DateTimeOffset asOf, CancellationToken cancellationToken = default);
}

public interface IMcpCandidateIdentityProvider
{
    McpProvenanceCandidate GetCurrentCandidate();
}

public sealed partial class DefaultMcpCandidateIdentityProvider : IMcpCandidateIdentityProvider
{
    public static readonly DefaultMcpCandidateIdentityProvider Instance = new(
        Environment.GetEnvironmentVariable);

    private readonly McpProvenanceCandidate _candidate;

    public DefaultMcpCandidateIdentityProvider(
        Func<string, string?> environmentReader,
        ILogger? logger = null,
        Func<string?>? assemblySourceShaReader = null)
    {
        ArgumentNullException.ThrowIfNull(environmentReader);
        _candidate = ResolveCandidate(environmentReader, logger, assemblySourceShaReader ?? ReadAssemblyBuildSourceSha);
    }

    public DefaultMcpCandidateIdentityProvider(McpProvenanceCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        _candidate = candidate;
    }

    public McpProvenanceCandidate GetCurrentCandidate() => _candidate;

    private static McpProvenanceCandidate ResolveCandidate(
        Func<string, string?> readEnv,
        ILogger? logger,
        Func<string?> readAssemblySourceSha)
    {
        var sourceSha = ResolveSourceSha(readEnv, logger, readAssemblySourceSha);
        var imageDigest = ResolveImageDigest(readEnv, logger);

        DateTimeOffset? cutAt = null;
        var rawCutAt = readEnv("HONUA_CANDIDATE_CUT_AT")?.Trim();
        if (!string.IsNullOrEmpty(rawCutAt)
            && DateTimeOffset.TryParse(rawCutAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            cutAt = parsed.ToUniversalTime();
        }

        return new McpProvenanceCandidate
        {
            SourceSha = sourceSha,
            ImageDigest = imageDigest,
            CandidateCutAt = cutAt,
        };
    }

    private static string ResolveSourceSha(
        Func<string, string?> readEnv,
        ILogger? logger,
        Func<string?> readAssemblySourceSha)
    {
        var rawSha = readEnv("HONUA_CANDIDATE_SOURCE_SHA")?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(rawSha) && Sha40Regex().IsMatch(rawSha))
        {
            return rawSha;
        }

        var malformed = !string.IsNullOrEmpty(rawSha);
        var assemblySha = readAssemblySourceSha()?.Trim().ToLowerInvariant();
        var hasValidAssemblySha = !string.IsNullOrEmpty(assemblySha) && Sha40Regex().IsMatch(assemblySha);
        if (malformed && logger is not null)
        {
            LogCandidateSourceShaMalformed(logger, hasValidAssemblySha ? "assembly build metadata" : "all-zero fallback");
        }
        else if (!malformed && !hasValidAssemblySha && logger is not null)
        {
            LogCandidateSourceShaMissing(logger);
        }

        return hasValidAssemblySha
            ? assemblySha!
            : McpAnswerProvenanceConstants.DefaultFallbackSourceSha;
    }

    private static string ResolveImageDigest(Func<string, string?> readEnv, ILogger? logger)
    {
        var rawDigest = readEnv("HONUA_CANDIDATE_IMAGE_DIGEST")?.Trim().ToLowerInvariant();
        if (!string.IsNullOrEmpty(rawDigest) && Sha256DigestRegex().IsMatch(rawDigest))
        {
            return rawDigest;
        }

        if (logger is not null)
        {
            if (string.IsNullOrEmpty(rawDigest))
            {
                LogCandidateImageDigestMissing(logger);
            }
            else
            {
                LogCandidateImageDigestMalformed(logger);
            }
        }

        return McpAnswerProvenanceConstants.DefaultFallbackImageDigest;
    }

    private static string? ReadAssemblyBuildSourceSha()
        => TryReadBuildSourceSha(Assembly.GetEntryAssembly())
            ?? TryReadBuildSourceSha(typeof(DefaultMcpCandidateIdentityProvider).Assembly);

    private static string? TryReadBuildSourceSha(Assembly? assembly)
    {
        var informational = assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(informational))
        {
            return null;
        }

        var plus = informational.IndexOf('+', StringComparison.Ordinal);
        if (plus < 0 || plus == informational.Length - 1)
        {
            return null;
        }

        var candidate = informational[(plus + 1)..].Trim().ToLowerInvariant();
        return Sha40Regex().IsMatch(candidate) ? candidate : null;
    }

    [LoggerMessage(7980, LogLevel.Warning,
        "HONUA_CANDIDATE_SOURCE_SHA is malformed (expected 40 lowercase hex characters); using {FallbackSource} for MCP answer provenance.")]
    private static partial void LogCandidateSourceShaMalformed(ILogger logger, string fallbackSource);

    [LoggerMessage(7981, LogLevel.Warning,
        "HONUA_CANDIDATE_SOURCE_SHA is unset and assembly build metadata carries no commit SHA; using all-zero fallback for MCP answer provenance.")]
    private static partial void LogCandidateSourceShaMissing(ILogger logger);

    [LoggerMessage(7982, LogLevel.Warning,
        "HONUA_CANDIDATE_IMAGE_DIGEST is unset; using all-zero fallback for MCP answer provenance.")]
    private static partial void LogCandidateImageDigestMissing(ILogger logger);

    [LoggerMessage(7983, LogLevel.Warning,
        "HONUA_CANDIDATE_IMAGE_DIGEST is malformed (expected sha256:<64 lowercase hex characters>); using all-zero fallback for MCP answer provenance.")]
    private static partial void LogCandidateImageDigestMalformed(ILogger logger);

    [GeneratedRegex("^[0-9a-f]{40}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha40Regex();

    [GeneratedRegex("^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256DigestRegex();
}

public sealed class InMemoryMcpProvenanceReceiptStore : IMcpProvenanceReceiptStore
{
    public const int DefaultMaxEntries = 4096;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, LinkedListNode<McpProvenanceReceiptRecord>> _entries = new(StringComparer.Ordinal);
    private readonly LinkedList<McpProvenanceReceiptRecord> _order = new();
    private readonly int _maxEntries;
    private readonly TimeProvider _timeProvider;

    public InMemoryMcpProvenanceReceiptStore(
        int maxEntries = DefaultMaxEntries,
        TimeProvider? timeProvider = null)
    {
        if (maxEntries <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxEntries), "maxEntries must be positive.");
        }

        _maxEntries = maxEntries;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _entries.Count;
            }
        }
    }

    public Task SaveAsync(McpProvenanceReceiptRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        cancellationToken.ThrowIfCancellationRequested();
        record.EnsureValidForStorage();

        lock (_gate)
        {
            if (_entries.TryGetValue(record.ReceiptId, out var existing))
            {
                _order.Remove(existing);
            }

            var node = _order.AddLast(record);
            _entries[record.ReceiptId] = node;
            EvictOverflowLocked();
        }

        return Task.CompletedTask;
    }

    public Task<McpProvenanceReceiptRecord?> TryGetAuthorizedAsync(
        string receiptId,
        McpProvenanceReceiptAccessContext caller,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptId);
        ArgumentNullException.ThrowIfNull(caller);
        cancellationToken.ThrowIfCancellationRequested();

        var now = _timeProvider.GetUtcNow();
        lock (_gate)
        {
            if (!_entries.TryGetValue(receiptId, out var node))
            {
                return Task.FromResult<McpProvenanceReceiptRecord?>(null);
            }

            var record = node.Value;
            if (record.ExpiresAt <= now)
            {
                _order.Remove(node);
                _entries.Remove(receiptId);
                return Task.FromResult<McpProvenanceReceiptRecord?>(null);
            }

            return Task.FromResult(caller.CanRead(record) ? record : null);
        }
    }

    public Task<int> SweepExpiredAsync(DateTimeOffset asOf, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var removed = 0;

        lock (_gate)
        {
            var current = _order.First;
            while (current is not null)
            {
                var next = current.Next;
                if (current.Value.ExpiresAt <= asOf)
                {
                    _entries.Remove(current.Value.ReceiptId);
                    _order.Remove(current);
                    removed++;
                }

                current = next;
            }
        }

        return Task.FromResult(removed);
    }

    private void EvictOverflowLocked()
    {
        while (_entries.Count > _maxEntries && _order.First is { } oldest)
        {
            _entries.Remove(oldest.Value.ReceiptId);
            _order.RemoveFirst();
        }
    }
}
