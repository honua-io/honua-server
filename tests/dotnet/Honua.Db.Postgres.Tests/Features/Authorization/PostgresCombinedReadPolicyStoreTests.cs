// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Diagnostics;
using System.Transactions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Authorization;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Npgsql;
using IsolationLevel = System.Data.IsolationLevel;

namespace Honua.Db.Postgres.Tests.Features.Authorization;

[Collection("Database")]
public sealed class PostgresCombinedReadPolicyStoreTests(PostgresFixture fixture) : IAsyncLifetime
{
    private static readonly string[] ExpectedAttributes = ["*", "ALPHA", "anonymous", "beta"];
    private string _schema = null!;
    private RecordingProvider _provider = null!;
    private PostgresRlsPolicyStore _rows = null!;
    private PostgresFieldMaskPolicyStore _fields = null!;

    public async Task InitializeAsync()
    {
        _schema = await fixture.CreateIsolatedSchemaAsync(nameof(PostgresCombinedReadPolicyStoreTests));
        _provider = new RecordingProvider(fixture.DataSource);
        _rows = new PostgresRlsPolicyStore(_provider, _schema);
        _fields = new PostgresFieldMaskPolicyStore(_provider, _schema);
        await ResetAsync();
    }

    public Task DisposeAsync() => fixture.DropSchemaAsync(_schema);

    [IntegrationTest]
    [SecurityTest]
    public async Task GetEffectiveReadPoliciesAsync_EmptySingleService_SeesNewRestrictionsOnNextRead()
    {
        var store = Combined();
        var empty = await store.GetEffectiveReadPoliciesAsync(_fields, [], ["alpha"], "parcels");
        Assert.False(empty.HasAnyLayerRowPolicies);
        Assert.Empty(empty.RowPolicies);
        Assert.Empty(empty.FieldPolicies);
        Assert.NotNull(empty.AllLayerFieldPolicies);
        Assert.Empty(empty.AllLayerFieldPolicies);

        await AddAsync("alpha", "operator", "parcels", "restricted");
        var restricted = await store.GetEffectiveReadPoliciesAsync(_fields, [], ["alpha"], "parcels");
        Assert.True(restricted.HasAnyLayerRowPolicies);
        Assert.Empty(restricted.RowPolicies);
        Assert.Empty(restricted.FieldPolicies);
        Assert.NotNull(restricted.AllLayerFieldPolicies);
        Assert.Equal("restricted", Assert.Single(restricted.AllLayerFieldPolicies).Attribute);
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task GetEffectiveReadPoliciesAsync_SingleService_BindsScalarAndPreservesWildcards()
    {
        await AddAsync("AlphA", "operator", "PARCELS", "restricted");
        await AddAsync("*", "*", "*", "global");
        await AddAsync("beta", "*", "parcels", "other_service");
        await AddAsync("alpha", "*", "roads", "other_layer");
        string[] services = ["alpha", "ALPHA"];
        var commands = new List<string>();
        using var listener = RecordCommands(commands);

        var policies = await Combined().GetEffectiveReadPoliciesAsync(_fields, [], services, "parcels");
        var masks = await _fields.GetPoliciesForLayerAsync(services, "parcels");
        Assert.True(await _rows.HasPoliciesForLayerAsync(services, "parcels"));

        Assert.Equal("global", Assert.Single(policies.RowPolicies).Attribute);
        Assert.Equal("global", Assert.Single(policies.FieldPolicies).Attribute);
        Assert.Equal(2, masks.Count);
        Assert.Contains(masks, mask => mask.Attribute == "restricted");
        Assert.NotNull(policies.AllLayerFieldPolicies);
        Assert.Equal(masks.Select(mask => mask.PolicyId).Order(), policies.AllLayerFieldPolicies.Select(mask => mask.PolicyId).Order());
        Assert.Equal(3, commands.Count);
        Assert.All(commands, command => Assert.DoesNotContain("unnest", command, StringComparison.OrdinalIgnoreCase));
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task GetEffectiveReadPoliciesAsync_MultipleScopes_ReturnsFreshPoliciesInOneLeaseAndBatch()
    {
        await ResetAsync();
        foreach (var service in new[] { "*", "ALPHA", "beta", "other" })
        {
            await AddAsync(service, "reader", "parcels", service);
        }

        await AddAsync("*", "*", "*", "anonymous");
        await AddAsync("*", "other-role", "parcels", "wrong_role");
        await AddAsync("*", "reader", "other-layer", "wrong_layer");
        var combined = Assert.IsAssignableFrom<ICombinedReadPolicyStore>(_rows);
        _provider.Opens = 0;
        _provider.Releases = 0;
        var commands = new List<string>();
        using var listener = RecordCommands(commands);

        var policies = await combined.GetEffectiveReadPoliciesAsync(
            _fields, [" Reader ", "reader"], ["alpha", "ALPHA", "BETA"], "PARCELS");

        Assert.Equal(1, _provider.Opens);
        Assert.Equal(1, _provider.Releases);
        var batch = Assert.Single(commands);
        Assert.Contains("rbac_rls_policies", batch, StringComparison.Ordinal);
        Assert.Contains("rbac_field_mask_policies", batch, StringComparison.Ordinal);
        Assert.Equal(ExpectedAttributes, policies.RowPolicies.Select(policy => policy.Attribute).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(4, policies.FieldPolicies.Count);
        Assert.Equal(4, policies.RowPolicies.Select(policy => policy.PolicyId).Distinct().Count());

        await AddAsync("alpha", "reader", "parcels", "new_policy");
        policies = await combined.GetEffectiveReadPoliciesAsync(_fields, ["reader"], ["alpha", "beta"], "parcels");
        Assert.Contains(policies.RowPolicies, policy => policy.Attribute == "new_policy");
        Assert.Contains(policies.FieldPolicies, policy => policy.Attribute == "new_policy");
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task GetEffectiveReadPoliciesAsync_AnonymousWithoutPublication_StillReadsWildcards()
    {
        await ResetAsync();
        await AddAsync("*", "*", "*", "global");
        await AddAsync("alpha", "*", "parcels", "specific");
        var policies = await Combined().GetEffectiveReadPoliciesAsync(_fields, [], [], "parcels");
        Assert.Equal("global", Assert.Single(policies.RowPolicies).Attribute);
        Assert.Equal("global", Assert.Single(policies.FieldPolicies).Attribute);
    }

    [IntegrationTheory]
    [SecurityTest]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task GetEffectiveReadPoliciesAsync_MissingLegacyTable_PreservesOtherRestrictions(bool missingRows, bool missingFields)
    {
        await ResetAsync();
        await AddAsync("*", "*", "*", "restriction");
        if (missingRows)
        {
            await fixture.ExecuteAsync($"DROP TABLE {_schema}.rbac_rls_policies");
        }

        if (missingFields)
        {
            await fixture.ExecuteAsync($"DROP TABLE {_schema}.rbac_field_mask_policies");
        }

        var policies = await Combined().GetEffectiveReadPoliciesAsync(_fields, [], ["alpha", "beta"], "parcels");
        Assert.Equal(missingRows ? 0 : 1, policies.RowPolicies.Count);
        Assert.Equal(missingFields ? 0 : 1, policies.FieldPolicies.Count);
        Assert.Equal(_provider.Opens, _provider.Releases);
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT 1", connection);
        Assert.Equal(1, await command.ExecuteScalarAsync());
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task GetEffectiveReadPoliciesAsync_NonLegacyFailure_PropagatesAndReturnsLease()
    {
        await ResetAsync();
        await fixture.ExecuteAsync($"ALTER TABLE {_schema}.rbac_field_mask_policies DROP COLUMN attribute");
        var error = await Assert.ThrowsAsync<PostgresException>(() =>
            Combined().GetEffectiveReadPoliciesAsync(_fields, [], [], "parcels"));
        Assert.Equal(PostgresErrorCodes.UndefinedColumn, error.SqlState);
        Assert.Equal(_provider.Opens, _provider.Releases);

        await using var dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        {
            MaxPoolSize = 1,
            Timeout = 2,
        }.ConnectionString);
        var provider = new RecordingProvider(dataSource);
        var rows = new PostgresRlsPolicyStore(provider, _schema);
        var fields = new PostgresFieldMaskPolicyStore(provider, _schema);
        await Assert.ThrowsAsync<PostgresException>(() =>
            Assert.IsAssignableFrom<ICombinedReadPolicyStore>(rows).GetEffectiveReadPoliciesAsync(fields, [], [], "parcels"));
        await using var returned = await dataSource.OpenConnectionAsync();
        await using var command = new NpgsqlCommand("SELECT 1", returned);
        Assert.Equal(1, await command.ExecuteScalarAsync());
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task GetEffectiveReadPoliciesAsync_Cancelled_DoesNotOpenLease()
    {
        await ResetAsync();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Combined().GetEffectiveReadPoliciesAsync(_fields, [], [], "parcels", cancelled.Token));
        Assert.Equal(0, _provider.Opens);
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task GetEffectiveReadPoliciesAsync_CancelledDuringFieldRead_ReturnsOwnedLease()
    {
        await ResetAsync();
        await using var blocker = await fixture.DataSource.OpenConnectionAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using var command = new NpgsqlCommand(
            $"LOCK TABLE {_schema}.rbac_field_mask_policies IN ACCESS EXCLUSIVE MODE", blocker, transaction);
        await command.ExecuteNonQueryAsync();
        using var cancelled = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Combined().GetEffectiveReadPoliciesAsync(_fields, [], [], "parcels", cancelled.Token));
        Assert.Equal(1, _provider.Opens);
        Assert.Equal(1, _provider.Releases);
        await transaction.RollbackAsync();
        Assert.Empty((await Combined().GetEffectiveReadPoliciesAsync(_fields, [], [], "parcels")).FieldPolicies);
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task CanResolveWith_DifferentProviderOrSchema_RejectsPair()
    {
        await ResetAsync();
        var combined = Combined();
        Assert.False(combined.CanResolveWith(new PostgresFieldMaskPolicyStore(new RecordingProvider(fixture.DataSource), _schema)));
        Assert.False(combined.CanResolveWith(new PostgresFieldMaskPolicyStore(_provider, "other")));
        await Assert.ThrowsAsync<ArgumentException>(() => combined.GetEffectiveReadPoliciesAsync(
            new PostgresFieldMaskPolicyStore(_provider, "other"), [], [], "parcels"));
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task CanResolveWith_CallerTransactions_UsesExistingStandalonePath()
    {
        await ResetAsync();
        var combined = Combined();
        using (var ambient = new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
        {
            Assert.False(combined.CanResolveWith(_fields));
            Assert.False(Assert.IsAssignableFrom<IScopedFieldMaskAttributeLookup>(_fields).CanReadScopedAttributes);
            ambient.Complete();
        }

        await PostgresMutationTransaction.ExecuteAsync(
            _provider,
            async () =>
            {
                Assert.False(combined.CanResolveWith(_fields));
                Assert.False(Assert.IsAssignableFrom<IScopedFieldMaskAttributeLookup>(_fields).CanReadScopedAttributes);
                await AddAsync("*", "*", "*", "uncommitted");
                Assert.Single(await _rows.GetEffectivePoliciesAsync([], "alpha", "parcels"));
                Assert.Single(await _fields.GetEffectivePoliciesAsync([], "alpha", "parcels"));
                return true;
            },
            static _ => false,
            CancellationToken.None);
        Assert.Empty(await _rows.GetEffectivePoliciesAsync([], "alpha", "parcels"));
        Assert.Empty(await _fields.GetEffectivePoliciesAsync([], "alpha", "parcels"));
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task GetScopedAttributesAsync_ReturnsFlagsAndMatchesInOneLease()
    {
        await SeedScopedAttributesAsync();
        var lookup = Assert.IsAssignableFrom<IScopedFieldMaskAttributeLookup>(_fields);
        Assert.True(lookup.CanReadScopedAttributes);
        _provider.Opens = _provider.Releases = 0;

        var result = await lookup.GetScopedAttributesAsync(new(["READER"], new HashSet<string> { "ALPHA", "beta" }, "PARCELS"));

        Assert.Equal(1, _provider.Opens);
        Assert.Equal(1, _provider.Releases);
        Assert.Contains(new ScopedFieldMaskMatch("shared") { MatchesRole = true, MatchesNamedRole = true, IsScopedLayerPolicy = true }, result);
        Assert.Contains(new ScopedFieldMaskMatch("Shared") { IsScopedLayerPolicy = true }, result);
        Assert.Contains(new ScopedFieldMaskMatch("legacy") { IsScopedLayerPolicy = true }, result);
        Assert.Contains(new ScopedFieldMaskMatch("global_attr"), result);
        Assert.Contains(new ScopedFieldMaskMatch("\u2003") { MatchesRole = true, IsScopedLayerPolicy = true }, result);
        Assert.Equal(5, result.Count);
    }

    private async Task SeedScopedAttributesAsync()
    {
        await ResetAsync();
        await AddAsync("alpha", "reader", "parcels", "shared");
        await AddAsync("BETA", "other", "PARCELS", "shared");
        await AddAsync("beta", "other", "parcels", "Shared");
        await AddAsync("*", " reader ", "parcels", "legacy");
        await AddAsync("*", "global_only", "*", "global_attr");
        await AddAsync("*", "*", "*", "\u2003");
        await AddAsync("elsewhere", "*", "*", "outside");
        await AddAsync("*", "*", "elsewhere", "outside");
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task GetScopedAttributesAsync_UndefinedTable_ReturnsEmpty()
    {
        var missing = new PostgresFieldMaskPolicyStore(_provider, "missing_scoped_masks_schema");
        var lookup = Assert.IsAssignableFrom<IScopedFieldMaskAttributeLookup>(missing);
        var result = await lookup.GetScopedAttributesAsync(new(["reader"], new HashSet<string> { "alpha" }, "parcels"));
        Assert.Empty(result);
    }

    [IntegrationTest]
    [SecurityTest]
    public async Task GetEffectiveReadPoliciesAsync_ConfiguredRestrictions_PreservesEveryReadPath()
    {
        var created = await _rows.CreatePolicyAsync(new RlsPolicy
        {
            Role = "reader",
            Service = "alpha",
            Layer = "parcels",
            Attribute = "region",
            ClaimType = "region",
            FilterExpression = "name = 'allowed'",
            AreaGeometry = """{"type":"Polygon","coordinates":[[[0,0],[1,0],[1,1],[0,0]]]}"""
        });

        var fetched = await _rows.GetPolicyAsync(created.PolicyId);
        var listed = Assert.Single(await _rows.ListPoliciesAsync());
        var effective = Assert.Single(await _rows.GetEffectivePoliciesAsync(["reader"], "alpha", "parcels"));
        var combined = await Combined().GetEffectiveReadPoliciesAsync(_fields, ["reader"], ["alpha"], "parcels");
        foreach (var policy in new[] { fetched, listed, effective, Assert.Single(combined.RowPolicies) })
        {
            Assert.NotNull(policy);
            Assert.Equal(created.FilterExpression, policy.FilterExpression);
            Assert.Equal(created.AreaGeometry, policy.AreaGeometry);
        }
    }

    private ActivityListener RecordCommands(List<string> commands)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (activity.GetTagItem("db.query.text") is string text && text.Contains(_schema, StringComparison.Ordinal))
                {
                    commands.Add(text);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private ICombinedReadPolicyStore Combined() => Assert.IsAssignableFrom<ICombinedReadPolicyStore>(_rows);

    private async Task ResetAsync()
    {
        _provider.Opens = 0;
        _provider.Releases = 0;
        await fixture.ExecuteAsync(
            $"""
            DROP TABLE IF EXISTS {_schema}.rbac_rls_policies;
            DROP TABLE IF EXISTS {_schema}.rbac_field_mask_policies;
            CREATE TABLE {_schema}.rbac_rls_policies (
                policy_id uuid PRIMARY KEY, role text, service text, layer text, attribute text,
                claim_type text, comparison smallint, description text,
                created_at timestamptz, updated_at timestamptz,
                filter_expression text, area_geometry text);
            CREATE TABLE {_schema}.rbac_field_mask_policies (
                policy_id uuid PRIMARY KEY, role text, service text, layer text, attribute text,
                description text, created_at timestamptz, updated_at timestamptz);
            """);
    }

    private async Task AddAsync(string service, string role, string layer, string attribute)
    {
        await _rows.CreatePolicyAsync(new RlsPolicy
        {
            Service = service,
            Role = role,
            Layer = layer,
            Attribute = attribute,
            ClaimType = "region",
        });
        await _fields.CreatePolicyAsync(new FieldMaskPolicy
        {
            Service = service,
            Role = role,
            Layer = layer,
            Attribute = attribute,
        });
    }

    private sealed class RecordingProvider(NpgsqlDataSource dataSource) : IAdoNetDatabaseConnectionProvider
    {
        public int Opens { get; set; }
        public int Releases { get; set; }

        public string GetConnectionString() => dataSource.ConnectionString;

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => operation();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => operation();

        public async Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Opens++;
            return new SemaphoreReleasingConnection(await dataSource.OpenConnectionAsync(cancellationToken), () => Releases++);
        }

        public async Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
        {
            var connection = await OpenConnectionAsync(cancellationToken);
            return (connection, await connection.BeginTransactionAsync(isolationLevel, cancellationToken));
        }
    }
}
