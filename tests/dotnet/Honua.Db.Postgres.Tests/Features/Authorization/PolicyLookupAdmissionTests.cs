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
using NSubstitute;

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

    private readonly ILogger _log = Substitute.For<ILogger>();
    private string _schema = null!;
    private CachingDatabaseConnectionProvider _provider = null!;

    public async Task InitializeAsync()
    {
        _log.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(PolicyLookupAdmissionTests));
        var logs = Substitute.For<ILoggerFactory>();
        logs.CreateLogger(Arg.Any<string>()).Returns(_log);
        _provider = new CachingDatabaseConnectionProvider(
            fixture.DataSource, new Logger<CachingDatabaseConnectionProvider>(logs), concurrencyGate: _gate);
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
        Assert.Contains("No database query slot became free within 1 s", Assert.Single(LoggedWarnings()), StringComparison.Ordinal);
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

    private string[] LoggedWarnings() => [.. _log.ReceivedCalls()
        .Where(static call => call.GetMethodInfo().Name == nameof(ILogger.Log))
        .Select(static call => call.GetArguments())
        .Where(static arguments => arguments[0] is LogLevel.Warning)
        .Select(static arguments => arguments[2]!.ToString()!)];
}
