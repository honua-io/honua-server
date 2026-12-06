// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Exceptions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Moq;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed partial class FeatureProviderQueryRouterTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveReaderAsync_InactiveConnection_RefusesWithDataConnectionInactive()
    {
        var connectionId = Guid.NewGuid();
        var (router, _) = CreateRouterOverInactiveConnection(connectionId);
        var (snapshot, service, resource, publication) = CreateSnapshot(connectionId.ToString());

        var act = () => router.ResolveReaderAsync(
            snapshot, service, resource, publication, storageLayerId: 1, FeatureProviderReadOperation.Query);

        await act.Should().ThrowAsync<DataConnectionInactiveException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task TryResolveProviderAsync_InactiveConnection_StillNamesTheProvider()
    {
        var connectionId = Guid.NewGuid();
        var (router, provider) = CreateRouterOverInactiveConnection(connectionId);
        var (snapshot, _, _, _) = CreateSnapshot(connectionId.ToString());

        var resolved = await router.TryResolveProviderAsync(snapshot, snapshot.Graph.StorageBindings.Single());

        resolved.Should().BeSameAs(provider);
    }

    private static (FeatureProviderQueryRouter Router, IFeatureDataProvider Provider) CreateRouterOverInactiveConnection(Guid connectionId)
    {
        var reader = new Mock<IFeatureReader>(MockBehavior.Strict).Object;
        var provider = CreateProvider(DataProviderNames.DuckDb, FeatureProviderCapabilities.ReadOnlyAnalytical, reader);
        var connection = new DataConnection
        {
            ConnectionId = connectionId,
            Name = "warehouse",
            Host = "warehouse.example.com",
            Port = 443,
            DatabaseName = "analytics",
            Username = "honua",
            Provider = DataProviderNames.DuckDb,
            SecretRef = "env:HONUA_TEST_CONNECTION",
            SecretType = "environment",
            CreatedBy = "test",
            IsActive = false
        };
        var router = new FeatureProviderQueryRouter(
            new StubSecureConnectionRegistry(connection),
            new FeatureDataProviderRegistry([provider]));
        return (router, provider);
    }
}
