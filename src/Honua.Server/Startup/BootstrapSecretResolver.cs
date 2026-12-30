// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Security.Abstractions;
using Honua.Db.Postgres.Features.Security.ConnectionSecretResolvers;

namespace Honua.Server.Startup;

internal static class BootstrapSecretResolver
{
    private static readonly AsyncLocal<IConnectionSecretResolver?> _testOverride = new();

    public static Lease Create()
    {
        var overrideResolver = _testOverride.Value;
        if (overrideResolver is not null)
        {
            return new Lease(overrideResolver, owned: null);
        }

        return CreateDefaultLease();
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
    };

    private static Lease CreateDefaultLease()
    {
        var owned = new List<IDisposable>(4);
        try
        {
#pragma warning disable CA2000 // Ownership moves to the returned Lease; the catch block disposes partial allocations.
            var loggerFactory = StructuredLoggingConfiguration.CreateBootstrapLoggerFactory();
            owned.Add(loggerFactory);
            var secretsClient = CreateClient(TimeSpan.FromSeconds(10));
            owned.Add(secretsClient);
            var metadataClient = CreateClient(TimeSpan.FromSeconds(2));
            owned.Add(metadataClient);
            var resolver = new AwsSecretsManagerResolver(
                secretsClient,
                metadataClient,
                loggerFactory.CreateLogger<AwsSecretsManagerResolver>());
            owned.Add(resolver);
#pragma warning restore CA2000
            owned.Reverse();
            return new Lease(resolver, [.. owned]);
        }
        catch
        {
            for (var i = owned.Count - 1; i >= 0; i--)
            {
                owned[i].Dispose();
            }

            throw;
        }
    }

    private static HttpClient CreateClient(TimeSpan timeout)
    {
#pragma warning disable CA2000 // Ownership moves to the returned HttpClient; the catch block disposes it otherwise.
        var handler = CreateHandler();
        try
        {
            return new HttpClient(handler, disposeHandler: true) { Timeout = timeout };
        }
        catch
        {
            handler.Dispose();
            throw;
        }
#pragma warning restore CA2000
    }

    internal static IDisposable UseForTesting(IConnectionSecretResolver resolver)
    {
        ArgumentNullException.ThrowIfNull(resolver);
        var previous = _testOverride.Value;
        _testOverride.Value = resolver;
        return new OverrideScope(previous);
    }

    internal sealed class Lease : IDisposable
    {
        private readonly IDisposable[]? _owned;

        internal Lease(IConnectionSecretResolver resolver, IDisposable[]? owned)
        {
            Resolver = resolver;
            _owned = owned;
        }

        public IConnectionSecretResolver Resolver { get; }

        public void Dispose()
        {
            if (_owned is null)
            {
                return;
            }

            foreach (var disposable in _owned)
            {
                disposable.Dispose();
            }
        }
    }

    private sealed class OverrideScope(IConnectionSecretResolver? previous) : IDisposable
    {
        public void Dispose() => _testOverride.Value = previous;
    }
}
