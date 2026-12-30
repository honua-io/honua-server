// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Console.Abstractions;
using Honua.Core.Features.Console.Domain;
using Honua.Core.Features.Publishing.Content;

namespace Honua.Server.Features.Console.Services;

// Stores only SHA-256 digests of minted bearer tokens and compares digests in constant time.
internal sealed class InMemoryConsoleShareStore : IConsoleShareStore
{
    private const int TokenByteLength = 32;

    private readonly ConcurrentDictionary<string, ConsoleShareState> _states = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _publicLinkTokenHashes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte[]> _embedTokenHashes = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider;

    public InMemoryConsoleShareStore(TimeProvider timeProvider)
    {
        _timeProvider = timeProvider;
    }

    public Task<ConsoleShareState?> GetAsync(string itemId, CancellationToken cancellationToken = default)
    {
        _states.TryGetValue(itemId, out var state);
        return Task.FromResult(state);
    }

    public Task<ConsoleShareState> UpdateAccessTierAsync(string itemId, ConsoleShareAccessTier tier, string? principalId, CancellationToken cancellationToken = default)
    {
        // The mutator sets the tier explicitly, so the seed tier is equal to it.
        var updated = Mutate(itemId, tier, principalId, state => tier == ConsoleShareAccessTier.Private
            ? state with { AccessTier = tier, EmbedEnabled = false, EmbedAudience = null }
            : state with { AccessTier = tier });
        return Task.FromResult(updated);
    }

    public Task<ConsolePublicLinkToken> MintPublicLinkAsync(string itemId, ConsoleShareAccessTier seedAccessTier, DateTimeOffset? expiresAt, string? principalId, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var tokenValue = NewTokenValue();
        var token = new ConsolePublicLinkToken
        {
            TokenId = NewTokenId(),
            Token = tokenValue,
            ItemId = itemId,
            CreatedAt = now,
            ExpiresAt = expiresAt,
            CreatedById = principalId,
            IsExpired = false,
        };
        _publicLinkTokenHashes[token.TokenId] = HashToken(tokenValue);

        Mutate(itemId, seedAccessTier, principalId, state => state with
        {
            PublicLinkTokens = Append(state.PublicLinkTokens, Redact(token)),
        });

        // Return the minted token verbatim — the opaque value is disclosed once.
        return Task.FromResult(token);
    }

    public Task<IReadOnlyList<ConsolePublicLinkToken>> ListPublicLinksAsync(string itemId, CancellationToken cancellationToken = default)
    {
        if (!_states.TryGetValue(itemId, out var state))
        {
            return Task.FromResult<IReadOnlyList<ConsolePublicLinkToken>>(Array.Empty<ConsolePublicLinkToken>());
        }

        var now = _timeProvider.GetUtcNow();
        IReadOnlyList<ConsolePublicLinkToken> projected = state.PublicLinkTokens
            .Select(t => Redact(WithEffectiveExpiry(t, now)))
            .ToList();
        return Task.FromResult(projected);
    }

    public Task<bool> ExpirePublicLinkAsync(string itemId, string tokenId, string? principalId, CancellationToken cancellationToken = default)
    {
        // CAS loop so a concurrent mint/expire cannot clobber the soft-delete.
        while (true)
        {
            if (!_states.TryGetValue(itemId, out var existing))
            {
                return Task.FromResult(false);
            }

            var index = IndexOfToken(existing.PublicLinkTokens, tokenId);
            if (index < 0)
            {
                return Task.FromResult(false);
            }

            var tokens = existing.PublicLinkTokens.ToArray();
            if (tokens[index].IsExpired)
            {
                // Already revoked; idempotent success.
                return Task.FromResult(true);
            }
            tokens[index] = tokens[index] with { IsExpired = true };

            var updated = existing with
            {
                PublicLinkTokens = tokens,
                UpdatedAt = _timeProvider.GetUtcNow(),
                UpdatedById = principalId ?? existing.UpdatedById,
            };
            if (_states.TryUpdate(itemId, updated, existing))
            {
                return Task.FromResult(true);
            }
        }
    }

    public Task<ConsolePublicLinkResolution?> ResolvePublicLinkAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(token))
        {
            return Task.FromResult<ConsolePublicLinkResolution?>(null);
        }

        var now = _timeProvider.GetUtcNow();
        Span<byte> tokenHash = stackalloc byte[SHA256.HashSizeInBytes];
        HashToken(token, tokenHash);
        foreach (var state in _states.Values)
        {
            foreach (var candidate in state.PublicLinkTokens)
            {
                if (!TokenHashMatches(_publicLinkTokenHashes, candidate.TokenId, tokenHash))
                {
                    continue;
                }

                if (IsTokenExpired(candidate, now))
                {
                    // Found but no longer valid — deny without disclosing the item.
                    return Task.FromResult<ConsolePublicLinkResolution?>(null);
                }

                return Task.FromResult<ConsolePublicLinkResolution?>(new ConsolePublicLinkResolution
                {
                    ItemId = state.ItemId,
                    AccessTier = state.AccessTier,
                    TokenId = candidate.TokenId,
                });
            }
        }

        return Task.FromResult<ConsolePublicLinkResolution?>(null);
    }

    public Task<ConsoleShareState> SetEmbedAsync(string itemId, ConsoleShareAccessTier seedAccessTier, bool enabled, ConsoleEmbedAudience? audience, string? principalId, CancellationToken cancellationToken = default)
    {
        var updated = Mutate(itemId, seedAccessTier, principalId, state => state with
        {
            EmbedEnabled = enabled,
            EmbedAudience = enabled ? audience : null,
        });
        return Task.FromResult(updated);
    }

    public Task<ConsoleEmbedToken> MintEmbedTokenAsync(string itemId, ConsoleShareAccessTier seedAccessTier, ConsoleEmbedAudience audience, TimeSpan ttl, string? principalId, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow();
        var tokenValue = NewTokenValue();
        var token = new ConsoleEmbedToken
        {
            TokenId = NewTokenId(),
            Token = tokenValue,
            ItemId = itemId,
            Audience = audience,
            CreatedAt = now,
            ExpiresAt = now.Add(ttl),
            CreatedById = principalId,
            IsExpired = false,
        };
        _embedTokenHashes[token.TokenId] = HashToken(tokenValue);

        Mutate(itemId, seedAccessTier, principalId, state => state with
        {
            EmbedTokens = Append(state.EmbedTokens, token with { Token = null }),
        });

        return Task.FromResult(token);
    }

    public Task<ConsoleEmbedTokenResolution?> RedeemEmbedTokenAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(token))
        {
            return Task.FromResult<ConsoleEmbedTokenResolution?>(null);
        }

        var now = _timeProvider.GetUtcNow();
        Span<byte> tokenHash = stackalloc byte[SHA256.HashSizeInBytes];
        HashToken(token, tokenHash);
        foreach (var state in _states.Values)
        {
            foreach (var candidate in state.EmbedTokens)
            {
                if (!TokenHashMatches(_embedTokenHashes, candidate.TokenId, tokenHash))
                {
                    continue;
                }

                // Embedding being switched off, downgrading access to Private, changing the embed audience,
                // or a token past its hard TTL revokes outstanding tokens. All deny uniformly.
                if (!IsActiveEmbedToken(state, candidate, now))
                {
                    return Task.FromResult<ConsoleEmbedTokenResolution?>(null);
                }

                return Task.FromResult<ConsoleEmbedTokenResolution?>(new ConsoleEmbedTokenResolution
                {
                    ItemId = state.ItemId,
                    Audience = candidate.Audience,
                    ExpiresAt = candidate.ExpiresAt,
                    TokenId = candidate.TokenId,
                });
            }
        }

        return Task.FromResult<ConsoleEmbedTokenResolution?>(null);
    }

    private static bool IsActiveEmbedToken(ConsoleShareState state, ConsoleEmbedToken candidate, DateTimeOffset now)
        => state.EmbedEnabled
            && state.AccessTier != ConsoleShareAccessTier.Private
            && state.EmbedAudience == candidate.Audience
            && !candidate.IsExpired
            && candidate.ExpiresAt > now;

    private ConsoleShareState Mutate(string itemId, ConsoleShareAccessTier seedAccessTier, string? principalId, Func<ConsoleShareState, ConsoleShareState> mutator)
    {
        while (true)
        {
            var now = _timeProvider.GetUtcNow();
            if (_states.TryGetValue(itemId, out var existing))
            {
                var updated = mutator(existing) with
                {
                    ItemId = itemId,
                    UpdatedAt = now,
                    UpdatedById = principalId ?? existing.UpdatedById,
                };
                if (_states.TryUpdate(itemId, updated, existing))
                {
                    return updated;
                }

                continue;
            }

            // First write for this item: seed with the caller-supplied effective
            // tier so a visibility-derived tier (e.g. public-indexed) is preserved
            // instead of being reset to the ConsoleShareState default (private).
            var seeded = mutator(new ConsoleShareState { ItemId = itemId, AccessTier = seedAccessTier }) with
            {
                ItemId = itemId,
                UpdatedAt = now,
                UpdatedById = principalId,
            };
            if (_states.TryAdd(itemId, seeded))
            {
                return seeded;
            }
        }
    }

    private static List<ConsolePublicLinkToken> Append(IReadOnlyList<ConsolePublicLinkToken> tokens, ConsolePublicLinkToken token)
    {
        var next = new List<ConsolePublicLinkToken>(tokens.Count + 1);
        next.AddRange(tokens);
        next.Add(token);
        return next;
    }

    private static List<ConsoleEmbedToken> Append(IReadOnlyList<ConsoleEmbedToken> tokens, ConsoleEmbedToken token)
    {
        var next = new List<ConsoleEmbedToken>(tokens.Count + 1);
        next.AddRange(tokens);
        next.Add(token);
        return next;
    }

    private static int IndexOfToken(IReadOnlyList<ConsolePublicLinkToken> tokens, string tokenId)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            if (string.Equals(tokens[i].TokenId, tokenId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private static bool IsTokenExpired(ConsolePublicLinkToken token, DateTimeOffset now)
        => token.IsExpired || PublicLinkLifetime.HasEnded(token.ExpiresAt, token.CreatedAt, now);

    private static ConsolePublicLinkToken WithEffectiveExpiry(ConsolePublicLinkToken token, DateTimeOffset now)
        => token with { IsExpired = IsTokenExpired(token, now) };

    private static ConsolePublicLinkToken Redact(ConsolePublicLinkToken token)
        => token with { Token = null };

    private static byte[] HashToken(string token)
        => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static void HashToken(string token, Span<byte> destination)
        => SHA256.HashData(Encoding.UTF8.GetBytes(token), destination);

    private static bool TokenHashMatches(
        ConcurrentDictionary<string, byte[]> hashes,
        string tokenId,
        ReadOnlySpan<byte> tokenHash)
        => hashes.TryGetValue(tokenId, out var storedHash)
            && CryptographicOperations.FixedTimeEquals(storedHash, tokenHash);

    private static string NewTokenId() => Guid.NewGuid().ToString("N");

    private static string NewTokenValue() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(TokenByteLength));
}
