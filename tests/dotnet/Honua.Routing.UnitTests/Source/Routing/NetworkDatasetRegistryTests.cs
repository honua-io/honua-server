// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Routing.Features.Routing.Domain;
using Honua.Routing.Features.Routing.Providers;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Routing;

[Trait("Tier", "Fast")]
public sealed class NetworkDatasetRegistryTests
{
    private const string TravelProfiles =
        """[{"name":"driving","forwardCostColumn":"cost","reverseCostColumn":"reverse_cost"}]""";

    [Theory]
    [InlineData("default", "disabled")]
    [InlineData("default", "building")]
    [InlineData("DEFAULT", "disabled")]
    [InlineData("city", "disabled")]
    public async Task Resolve_RegisteredButNotActive_FindsNoNetwork(string datasetId, string status)
    {
        var session = new RegistrySession { Status = status };

        Assert.Null(await Registry(session).ResolveAsync(datasetId));
    }

    [Fact]
    public Task Resolve_DefaultNotRegistered_UsesTheBuiltInNetwork()
        => AssertOnlyTheBuiltInNetworkAsync(new RegistrySession());

    [Fact]
    public Task Resolve_RegistryNotInstalled_UsesTheBuiltInNetwork()
        => AssertOnlyTheBuiltInNetworkAsync(new RegistrySession { RegistryExists = false });

    [Fact]
    public async Task Resolve_ActiveDefault_UsesTheRegisteredTables()
    {
        var dataset = await Registry(new RegistrySession { Status = "active" }).ResolveAsync(NetworkDataset.DefaultId);

        Assert.Equal("roads.edges", dataset?.EdgeTable);
        Assert.Equal("roads.vertices", dataset?.VertexTable);
    }

    [Fact]
    public async Task Resolve_RegisteredDefaultCannotBeRead_ReportsTheFailure()
    {
        var session = new RegistrySession { ReadFailure = new TimeoutException() };

        await Assert.ThrowsAsync<TimeoutException>(() => Registry(session).ResolveAsync(NetworkDataset.DefaultId));
    }

    [Fact]
    public async Task Resolve_DefaultWhenTheSessionCannotBeOpened_ReportsTheFailure()
    {
        var session = new RegistrySession { OpenFailure = new TimeoutException() };

        await Assert.ThrowsAsync<TimeoutException>(() => Registry(session).ResolveAsync(NetworkDataset.DefaultId));
    }

    [Fact]
    public async Task Resolve_DefaultWhenTheRegistryLookupFails_ReportsTheFailure()
    {
        var session = new RegistrySession { LookupFailure = new TimeoutException() };

        await Assert.ThrowsAsync<TimeoutException>(() => Registry(session).ResolveAsync(NetworkDataset.DefaultId));
    }

    private static async Task AssertOnlyTheBuiltInNetworkAsync(RegistrySession session)
    {
        Assert.Same(NetworkDataset.Default, await Registry(session).ResolveAsync(NetworkDataset.DefaultId));
        Assert.Null(await Registry(session).ResolveAsync("city"));
    }

    private static NetworkDatasetRegistry Registry(RegistrySession session)
        => new(new SingleSessionFactory(session), NullLogger<NetworkDatasetRegistry>.Instance);

    private sealed class SingleSessionFactory(RegistrySession session) : IDatabaseSessionFactory
    {
        public Task<IDatabaseSession> OpenAsync(CancellationToken cancellationToken = default)
            => session.OpenFailure is null
                ? Task.FromResult<IDatabaseSession>(session)
                : Task.FromException<IDatabaseSession>(session.OpenFailure);

        public Task<IDatabaseSession> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class RegistrySession : ScriptedRoutingSqlSession
    {
        public bool RegistryExists { get; init; } = true;

        public string? Status { get; init; }

        public Exception? OpenFailure { get; init; }

        public Exception? LookupFailure { get; init; }

        public Exception? ReadFailure { get; init; }

        protected override List<object?[]> RowsFor(string sql, object? parameters)
        {
            if (sql.Contains("to_regclass", StringComparison.Ordinal))
            {
                return LookupFailure is null ? [[RegistryExists]] : throw LookupFailure;
            }

            if (sql.Contains("FROM honua.network_datasets", StringComparison.Ordinal))
            {
                return ReadFailure is null ? RegisteredRows(sql, (IReadOnlyDictionary<string, object?>)parameters!) : throw ReadFailure;
            }

            return [["cost"], ["reverse_cost"]];
        }

        private List<object?[]> RegisteredRows(string sql, IReadOnlyDictionary<string, object?> parameters)
        {
            var id = (string)parameters["id"]!;
            var selectsActiveOnly = sql.Contains("AND status = 'active'", StringComparison.Ordinal);
            return Status is null || id.Any(char.IsUpper) || (selectsActiveOnly && Status != "active")
                ? []
                : [[id, "Roads", "roads.edges", "roads.vertices", 4326, TravelProfiles, Status == "active"]];
        }
    }
}
