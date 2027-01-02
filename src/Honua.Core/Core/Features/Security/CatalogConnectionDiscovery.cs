// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Features.Security;

public static class CatalogConnectionDiscovery
{
    public static async Task<CatalogConnectionMatch> FindUniqueAsync(
        IServiceProvider services,
        string? connectionString,
        CancellationToken cancellationToken)
    {
        try
        {
            var resolver = services.GetService<ISecureConnectionResolver>();
            var registry = services.GetService<ISecureConnectionRegistry>();
            var matcher = services.GetService<ICatalogConnectionIdentityMatcher>();
            if (resolver is null || registry is null || matcher is null || string.IsNullOrWhiteSpace(connectionString))
            {
                return default;
            }

            return await new RegistrationScanner(resolver, registry, matcher)
                .FindUniqueAsync(connectionString, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return new CatalogConnectionMatch(null, false, exception);
        }
    }

    public static async Task<bool> IsCatalogConnectionAsync(
        IServiceProvider services,
        Guid connectionId,
        CancellationToken cancellationToken)
    {
        var connectionString = services.GetService<IConfiguration>()?["ConnectionStrings:DefaultConnection"];
        var resolver = services.GetService<ISecureConnectionResolver>();
        var registry = services.GetService<ISecureConnectionRegistry>();
        var matcher = services.GetService<ICatalogConnectionIdentityMatcher>();
        if (resolver is null || registry is null || matcher is null || string.IsNullOrWhiteSpace(connectionString))
        {
            return false;
        }

        var connection = await registry.GetConnectionAsync(connectionId, cancellationToken).ConfigureAwait(false);
        return connection is { IsActive: true }
            && !string.IsNullOrWhiteSpace(connection.Name)
            && await new RegistrationScanner(resolver, registry, matcher)
                .MatchesAsync(connection, connectionString, cancellationToken).ConfigureAwait(false);
    }

    private sealed class RegistrationScanner(
        ISecureConnectionResolver resolver,
        ISecureConnectionRegistry registry,
        ICatalogConnectionIdentityMatcher matcher)
    {
        public async Task<CatalogConnectionMatch> FindUniqueAsync(string connectionString, CancellationToken cancellationToken)
        {
            DataConnection? match = null;
            Exception? firstError = null;
            var connections = await registry.GetActiveConnectionsAsync(cancellationToken).ConfigureAwait(false);
            foreach (var connection in connections)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!connection.IsActive || string.IsNullOrWhiteSpace(connection.Name))
                {
                    continue;
                }

                var (isMatch, error) = await TryMatchAsync(connection, connectionString, cancellationToken)
                    .ConfigureAwait(false);
                firstError ??= error;
                if (!isMatch)
                {
                    continue;
                }

                if (match is not null)
                {
                    return new CatalogConnectionMatch(null, true);
                }

                match = connection;
            }

            return match is not null
                ? new CatalogConnectionMatch(match, false)
                : new CatalogConnectionMatch(null, false, firstError);
        }

        public async Task<bool> MatchesAsync(DataConnection connection, string connectionString, CancellationToken token)
        {
            var registered = await resolver.ResolveConnectionStringAsync(connection.Name, token).ConfigureAwait(false);
            return matcher.IsMatch(connection.NormalizedProvider, connectionString, registered);
        }

        private async Task<(bool Matched, Exception? Error)> TryMatchAsync(
            DataConnection connection, string connectionString, CancellationToken token)
        {
            try
            {
                return (await MatchesAsync(connection, connectionString, token).ConfigureAwait(false), null);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
            {
                // An unavailable secret must not hide another matching registration,
                // but is reported when no healthy registration matches.
                return (false, exception);
            }
        }
    }
}

public readonly record struct CatalogConnectionMatch(
    DataConnection? Connection,
    bool Ambiguous,
    Exception? LookupError = null)
{
    public bool HasLookupError => LookupError is not null;
}
