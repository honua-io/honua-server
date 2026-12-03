// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Caching;
using Honua.Core.Features.Metadata.Domain.V2;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Honua.Db.Postgres.Features.Metadata;

internal sealed record PostgresMetadataV2RevisionListenerBinding(
    MetadataV2GraphSnapshotCache Cache,
    MetadataV2RevisionScope Scope,
    PostgresMetadataV2RevisionListenerOptions Options);

internal sealed class PostgresMetadataV2RevisionListenerService : BackgroundService
{
    private readonly PostgresMetadataV2RevisionListenerBinding _binding;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<PostgresMetadataV2RevisionListener> _logger;

    public PostgresMetadataV2RevisionListenerService(
        PostgresMetadataV2RevisionListenerBinding binding,
        IServiceScopeFactory scopeFactory,
        ILogger<PostgresMetadataV2RevisionListener> logger)
    {
        _binding = binding ?? throw new ArgumentNullException(nameof(binding));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var connectionString = await ResolveConnectionStringAsync(stoppingToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return;
        }

        using var coalescer = new MetadataV2RevisionRefreshCoalescer(
            _binding.Cache,
            _binding.Scope,
            LoadSnapshotAsync)
        {
            Logger = _logger,
        };

        await using var listener = PostgresMetadataV2RevisionListener.Create(
            connectionString,
            coalescer,
            _binding.Options with { Logger = _logger });
        await listener.RunAsync(stoppingToken).ConfigureAwait(false);
    }

    private async Task<string?> ResolveConnectionStringAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var cache = scope.ServiceProvider.GetService<PostgresConnectionStringCache>();
        if (cache is not null)
        {
            return await cache.ResolvedConnectionStringTask.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        var provider = scope.ServiceProvider.GetService<IAdoNetDatabaseConnectionProvider>();
        return provider?.GetConnectionString();
    }

    private async ValueTask<MetadataV2GraphSnapshot> LoadSnapshotAsync(CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphStore>();
        return await store.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
    }
}
