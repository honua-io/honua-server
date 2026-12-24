// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Db.Postgres.Features.Authorization;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Authorization;

[Collection("Database")]
[Protocol(ProtocolNames.TestQuality)]
[Operation(Operations.TestInfrastructure)]
public sealed class PolicyLookupAdmissionTests(PostgresFixture fixture) : IAsyncLifetime, IDisposable
{
    private readonly QueryConcurrencyGate _gate = new(new ConnectionLimits
    {
        MaxConcurrentQueries = 1,
        ConnectionAcquisitionTimeoutSeconds = 1
    });

    private readonly WarningLog _log = new();
    private string _schema = null!;
    private CachingDatabaseConnectionProvider _provider = null!;

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(PolicyLookupAdmissionTests));
        _provider = new CachingDatabaseConnectionProvider(fixture.DataSource, _log, concurrencyGate: _gate);
    }

    public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

    public void Dispose()
    {
        _provider?.Dispose();
        _gate.Dispose();
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task GetEffectiveReadPoliciesAsync_NoSlotInTime_RefusesInsteadOfReturningNoPolicies()
    {
        await using var busy = await _provider.OpenConnectionAsync();

        var refusal = await Assert.ThrowsAsync<ServiceUnavailableException>(ReadPoliciesAsync);

        Assert.Equal(1, refusal.RetryAfterSeconds);
        Assert.Contains("No database query slot became free within 1 s", Assert.Single(_log.Warnings), StringComparison.Ordinal);
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task GetEffectiveReadPoliciesAsync_FailedLookup_ThrowsAndReturnsTheSlot()
    {
        await fixture.ExecuteAsync($"CREATE TABLE {_schema}.rbac_rls_policies (policy_id uuid)");

        var failure = await Assert.ThrowsAsync<PostgresException>(ReadPoliciesAsync);

        Assert.Equal(PostgresErrorCodes.UndefinedColumn, failure.SqlState);
        Assert.Equal(1, _gate.AvailableSlots);
    }

    private Task ReadPoliciesAsync()
        => new PostgresRlsPolicyStore(_provider, _schema).GetEffectiveReadPoliciesAsync(
            new PostgresFieldMaskPolicyStore(_provider, _schema), [], ["alpha"], "parcels");

    private sealed class WarningLog : ILogger<CachingDatabaseConnectionProvider>
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }
}
