// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.RateLimiting.Abstractions;
using Honua.Core.Features.RateLimiting.Domain;
using Honua.Server.Features.Admin;

namespace Honua.Server.Features.Infrastructure.Configuration;

internal sealed class PostgresRateLimitPolicyStore(PostgresConfigurationDocuments documents, IHttpContextAccessor? contexts = null)
    : IUniqueRateLimitPolicyStore
{
    internal const string DocumentKind = "rate-limit-policy";

    private static readonly ConfigurationCollection<RateLimitPolicy> Collection =
        new(DocumentKind, SharedConfigurationJsonContext.Default.RateLimitPolicy);

    private static readonly ConfigurationUndoValidation<RateLimitPolicy> UndoValidation =
        new(Collection, RateLimitPolicyUniqueness.ValidateCandidate);

    private readonly ConfigurationCollectionStore<RateLimitPolicy> _store = new(documents, Collection, contexts);

    public async Task<IReadOnlyList<RateLimitPolicy>> ListPoliciesAsync(CancellationToken cancellationToken = default)
        => (await _store.ReadCurrentAsync(cancellationToken).ConfigureAwait(false)).Documents.Select(document => document.Value).ToArray();

    public async Task<IReadOnlyList<RateLimitPolicy>> ListReadablePoliciesAsync(CancellationToken cancellationToken = default)
        => (await _store.ReadCurrentReadableAsync(cancellationToken).ConfigureAwait(false)).Documents.Select(document => document.Value).ToArray();

    public async Task<RateLimitPolicy?> GetPolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
        => (await ListPoliciesAsync(cancellationToken).ConfigureAwait(false)).FirstOrDefault(policy => policy.PolicyId == policyId);

    public Task<RateLimitPolicy> CreatePolicyAsync(RateLimitPolicy policy, CancellationToken cancellationToken = default)
        => _store.CreateAsync(policy.PolicyId.ToString("D"), policy, cancellationToken);

    public async Task<RateLimitPolicy> CreateUniquePolicyAsync(RateLimitPolicy policy, CancellationToken cancellationToken = default)
    {
        if (!policy.Enabled)
        {
            return await CreatePolicyAsync(policy, cancellationToken).ConfigureAwait(false);
        }

        var write = documents.PrepareWrite(Collection, new(policy.PolicyId.ToString("D"), 0, policy));
        for (var attempt = 0; attempt < ConfigurationWriteContention.MaxAttempts; attempt++)
        {
            var snapshot = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
            if (RateLimitPolicyUniqueness.FindConflictingEnabled(snapshot.Documents.Select(static d => d.Value), policy) is { } existing)
            {
                throw new DuplicateRateLimitPolicyException(existing);
            }

            if (await documents.WriteBatchAsync(snapshot.Generation, [write], cancellationToken).ConfigureAwait(false))
            {
                return policy;
            }

            await ConfigurationWriteContention.PauseAsync(attempt, cancellationToken).ConfigureAwait(false);
        }

        throw new ConfigurationWriteConflictException();
    }

    public Task<RateLimitPolicy?> UpdatePolicyAsync(Guid policyId, Func<RateLimitPolicy, RateLimitPolicy> update, CancellationToken cancellationToken = default)
        => _store.MutateAsync(policyId.ToString("D"), current => current is null ? null : update(current), cancellationToken);

    public async Task<RateLimitPolicy?> UpdateUniquePolicyAsync(Guid policyId, Func<RateLimitPolicy, RateLimitPolicy> update, CancellationToken cancellationToken = default)
    {
        var key = policyId.ToString("D");
        for (var attempt = 0; attempt < ConfigurationWriteContention.MaxAttempts; attempt++)
        {
            var snapshot = await _store.ReadAsync(cancellationToken).ConfigureAwait(false);
            var current = snapshot.Documents.FirstOrDefault(document => string.Equals(document.Key, key, StringComparison.Ordinal));
            if (current is null)
            {
                return null;
            }

            var updated = update(current.Value);
            if (ReferenceEquals(updated, current.Value))
            {
                return updated;
            }

            if (RateLimitPolicyUniqueness.FindConflictingEnabled(snapshot.Documents.Select(static d => d.Value), updated) is { } existing)
            {
                throw new DuplicateRateLimitPolicyException(existing);
            }

            var write = documents.PrepareWrite(Collection, new(key, current.Revision, updated));
            if (await documents.WriteBatchAsync(snapshot.Generation, [write], cancellationToken).ConfigureAwait(false))
            {
                return updated;
            }

            await ConfigurationWriteContention.PauseAsync(attempt, cancellationToken).ConfigureAwait(false);
        }

        throw new ConfigurationWriteConflictException();
    }

    internal static Task<ConfigurationUndoResult> UndoPolicyAsync(
        PostgresConfigurationDocuments documents,
        ConfigurationUndoRequest request,
        CancellationToken cancellationToken)
        => documents.UndoAsync(request, UndoValidation, cancellationToken);

    public Task<bool> DeletePolicyAsync(Guid policyId, CancellationToken cancellationToken = default)
        => _store.DeleteAsync(policyId.ToString("D"), cancellationToken);

    public async Task<RateLimitStatus?> GetStatusAsync(string key, CancellationToken cancellationToken = default)
    {
        var policy = (await ListPoliciesAsync(cancellationToken).ConfigureAwait(false))
            .FirstOrDefault(candidate => candidate.Enabled && candidate.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
        return policy is null ? null : new RateLimitStatus
        {
            PolicyId = policy.PolicyId,
            Key = key,
            RequestsConsumed = 0,
            RequestsRemaining = policy.RequestsPerWindow,
            WindowResetsAt = DateTimeOffset.UtcNow.Add(policy.WindowDuration)
        };
    }
}
