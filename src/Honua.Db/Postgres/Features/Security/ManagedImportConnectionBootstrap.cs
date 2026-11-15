// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Features.Security;

internal sealed partial class ManagedImportConnectionBootstrap
{
    internal const string ConnectionName = "Managed import database";

    internal const string FallbackName = "Managed import database (built-in)";

    private const int NameAttempts = 8;

    private const string BuiltInOwner = "system";

    private const string BuiltInDescription = "Built-in connection for tables created by file import.";

    internal static readonly Guid ConnectionId = new("6f1c0a4e-9b2d-4e77-8c31-5a0d7e2b9f14");

    private readonly IConfiguration _configuration;
    private readonly ISecureConnectionRegistry _registry;
    private readonly IServiceProvider _services;
    private readonly ILogger<ManagedImportConnectionBootstrap> _logger;
    private IConnectionEncryptionService? _encryption;

    internal ManagedImportConnectionBootstrap(
        IConfiguration configuration,
        ISecureConnectionRegistry registry,
        IServiceProvider services)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _logger = services.GetService(typeof(ILogger<ManagedImportConnectionBootstrap>)) as ILogger<ManagedImportConnectionBootstrap>
            ?? NullLogger<ManagedImportConnectionBootstrap>.Instance;
    }

    internal async Task EnsureAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            _encryption = _services.GetService(typeof(IConnectionEncryptionService)) as IConnectionEncryptionService;
            await RegisterWhenMissingAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            LogEnsureFailed(_logger, ex);
        }
    }

    private async Task RegisterWhenMissingAsync(CancellationToken cancellationToken)
    {
        var connectionString = await ReadDefaultConnectionAsync(cancellationToken).ConfigureAwait(false);
        if (_encryption is null || connectionString is null || ReadIdentity(connectionString) is not { } identity)
        {
            return;
        }

        var decision = await DecidePriorAsync(identity, connectionString, cancellationToken).ConfigureAwait(false);
        if (decision.Action == Registration.Skip)
        {
            return;
        }

        var claim = await ClaimNameAsync(decision.Prior, identity, cancellationToken).ConfigureAwait(false);
        if (claim is null)
        {
            return;
        }

        var connection = await BuildConnectionAsync(identity, connectionString, claim.Value.Name).ConfigureAwait(false);
        if (claim.Value.Prior is not null)
        {
            connection.ConnectionId = claim.Value.Prior.ConnectionId;
            connection.Id = claim.Value.Prior.Id;
        }

        await SaveAsync(claim.Value.Prior, connection, cancellationToken).ConfigureAwait(false);
    }

    private async Task<PriorDecision> DecidePriorAsync(
        DatabaseIdentity identity,
        string connectionString,
        CancellationToken cancellationToken)
    {
        var existing = await _registry.GetConnectionAsync(ConnectionId, cancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            existing = await FindAdoptedBuiltInAsync(identity, cancellationToken).ConfigureAwait(false);
        }

        if (await StoredCopyMatchesAsync(existing, identity, connectionString).ConfigureAwait(false))
        {
            return new PriorDecision(Registration.Skip, null);
        }

        if (existing is null && await RepresentedAlreadyAsync(identity, cancellationToken).ConfigureAwait(false))
        {
            return new PriorDecision(Registration.Skip, null);
        }

        return new PriorDecision(Registration.Proceed, existing);
    }

    private async Task<DataConnection?> FindAdoptedBuiltInAsync(DatabaseIdentity identity, CancellationToken cancellationToken)
    {
        for (var index = 0; index < NameAttempts; index++)
        {
            var named = await _registry.GetConnectionByNameAsync(NameFor(index), cancellationToken).ConfigureAwait(false);
            if (IsAdoptedBuiltIn(named, identity))
            {
                return named;
            }
        }

        return null;
    }

    private async Task<string?> ReadDefaultConnectionAsync(CancellationToken cancellationToken)
    {
        var cache = _services.GetService(typeof(PostgresConnectionStringCache)) as PostgresConnectionStringCache;
        if (cache is null)
        {
            return _configuration["ConnectionStrings:DefaultConnection"];
        }

        return await cache.ResolvedConnectionStringTask.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> StoredCopyMatchesAsync(
        DataConnection? existing,
        DatabaseIdentity identity,
        string connectionString)
    {
        if (existing is not { IsActive: true } || !SameDatabase(existing, identity) || _encryption is null)
        {
            return false;
        }

        var decrypted = await _encryption.DecryptConnectionStringAsync(
            existing.EncryptedConnectionString,
            existing.EncryptionKeyVersion).ConfigureAwait(false);
        return string.Equals(decrypted, connectionString, StringComparison.Ordinal);
    }

    private async Task<bool> RepresentedAlreadyAsync(DatabaseIdentity identity, CancellationToken cancellationToken)
    {
        var active = await _registry.GetActiveConnectionsAsync(cancellationToken).ConfigureAwait(false);
        return active.Any(connection => SameDatabase(connection, identity));
    }

    private async Task<NameClaim?> ClaimNameAsync(
        DataConnection? existingById,
        DatabaseIdentity identity,
        CancellationToken cancellationToken)
    {
        for (var index = 0; index < NameAttempts; index++)
        {
            var step = await InspectNameAsync(
                new NameProbe(NameFor(index), existingById, identity),
                cancellationToken).ConfigureAwait(false);
            if (step.Step == ClaimStep.Continue)
            {
                continue;
            }

            return step.Step == ClaimStep.Chosen ? new NameClaim(step.Name, step.Prior) : null;
        }

        return null;
    }

    private async Task<ClaimStepResult> InspectNameAsync(NameProbe probe, CancellationToken cancellationToken)
    {
        var named = await _registry.GetConnectionByNameAsync(probe.Name, cancellationToken).ConfigureAwait(false);
        if (named is null || named.ConnectionId == probe.ExistingById?.ConnectionId)
        {
            return new ClaimStepResult(ClaimStep.Chosen, probe.Name, probe.ExistingById);
        }

        if (!named.IsActive)
        {
            return new ClaimStepResult(ClaimStep.Chosen, probe.Name, named);
        }

        if (SameDatabase(named, probe.Identity))
        {
            return new ClaimStepResult(ClaimStep.Stop, probe.Name, null);
        }

        return new ClaimStepResult(ClaimStep.Continue, probe.Name, null);
    }

    private static string NameFor(int index) => index switch
    {
        0 => ConnectionName,
        1 => FallbackName,
        _ => $"Managed import database ({index})"
    };

    private async Task<DataConnection> BuildConnectionAsync(
        DatabaseIdentity identity,
        string connectionString,
        string name)
    {
        var encrypted = await _encryption!.EncryptConnectionStringAsync(connectionString).ConfigureAwait(false);
        var keyVersion = await _encryption.GetCurrentKeyVersionAsync().ConfigureAwait(false);
        var (sslMode, sslRequired) = MapSsl(identity.Login.SslMode);
        var connection = DataConnection.CreateWithEncryptedCredentials(
            name,
            identity.Endpoint.Host,
            identity.Endpoint.Port,
            identity.Endpoint.Database,
            identity.Login.Username,
            encrypted,
            keyVersion,
            createdBy: BuiltInOwner,
            description: BuiltInDescription,
            sslRequired,
            sslMode);
        connection.ConnectionId = ConnectionId;
        connection.Id = ConnectionId.ToString("D");
        connection.Provider = DataProviderNames.Postgis;
        connection.IsActive = true;
        return connection;
    }

    private async Task SaveAsync(
        DataConnection? existingById,
        DataConnection connection,
        CancellationToken cancellationToken)
    {
        if (existingById is not null)
        {
            connection.CreatedAt = existingById.CreatedAt;
            await _registry.UpdateConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
            return;
        }

        try
        {
            await _registry.CreateConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            var raced = await _registry.GetConnectionByNameAsync(connection.Name, cancellationToken).ConfigureAwait(false);
            if (raced is null)
            {
                throw;
            }

            if (raced.IsActive)
            {
                return;
            }

            connection.ConnectionId = raced.ConnectionId;
            connection.Id = raced.Id;
            connection.CreatedAt = raced.CreatedAt;
            await _registry.UpdateConnectionAsync(connection, cancellationToken).ConfigureAwait(false);
        }
    }

    private enum Registration { Skip, Proceed }

    private enum ClaimStep { Chosen, Continue, Stop }

    private readonly record struct PriorDecision(Registration Action, DataConnection? Prior);

    private readonly record struct NameProbe(string Name, DataConnection? ExistingById, DatabaseIdentity Identity);

    private readonly record struct ClaimStepResult(ClaimStep Step, string Name, DataConnection? Prior);

    private readonly record struct NameClaim(string Name, DataConnection? Prior);

    private static bool IsAdoptedBuiltIn(DataConnection? named, DatabaseIdentity identity)
        => named is { IsActive: true }
            && string.Equals(named.Description, BuiltInDescription, StringComparison.Ordinal)
            && SameDatabase(named, identity);

    internal static DatabaseIdentity? ReadIdentity(string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return null;
        }

        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(builder.Host)
            || builder.Host.Contains(',', StringComparison.Ordinal)
            || builder.Host.Contains('/', StringComparison.Ordinal)
            || string.IsNullOrWhiteSpace(builder.Database)
            || string.IsNullOrWhiteSpace(builder.Username)
            || builder.Port is < 1 or > 65535)
        {
            return null;
        }

        return new DatabaseIdentity(
            new DatabaseEndpoint(builder.Host, builder.Port, builder.Database),
            new DatabaseLogin(builder.Username, builder.SslMode));
    }

    private static bool SameDatabase(DataConnection connection, DatabaseIdentity identity)
        => string.Equals(connection.Host, identity.Endpoint.Host, StringComparison.OrdinalIgnoreCase)
            && connection.Port == identity.Endpoint.Port
            && string.Equals(connection.DatabaseName, identity.Endpoint.Database, StringComparison.Ordinal)
            && string.Equals(connection.Username, identity.Login.Username, StringComparison.Ordinal)
            && string.Equals(connection.NormalizedProvider, DataProviderNames.Postgis, StringComparison.Ordinal);

    private static (Honua.Core.Features.Security.Domain.SslMode Mode, bool Required) MapSsl(Npgsql.SslMode sslMode) => sslMode switch
    {
        Npgsql.SslMode.Disable => (Honua.Core.Features.Security.Domain.SslMode.Disable, false),
        Npgsql.SslMode.Allow => (Honua.Core.Features.Security.Domain.SslMode.Allow, false),
        Npgsql.SslMode.Prefer => (Honua.Core.Features.Security.Domain.SslMode.Prefer, false),
        Npgsql.SslMode.Require => (Honua.Core.Features.Security.Domain.SslMode.Require, true),
        Npgsql.SslMode.VerifyCA => (Honua.Core.Features.Security.Domain.SslMode.VerifyCa, true),
        Npgsql.SslMode.VerifyFull => (Honua.Core.Features.Security.Domain.SslMode.VerifyFull, true),
        _ => (Honua.Core.Features.Security.Domain.SslMode.Prefer, false)
    };

    internal readonly record struct DatabaseEndpoint(string Host, int Port, string Database);

    internal readonly record struct DatabaseLogin(string Username, Npgsql.SslMode SslMode);

    internal readonly record struct DatabaseIdentity(DatabaseEndpoint Endpoint, DatabaseLogin Login);

    [LoggerMessage(EventId = 4410, Level = LogLevel.Warning, Message = "The managed import connection could not be registered.")]
    private static partial void LogEnsureFailed(ILogger logger, Exception exception);
}
