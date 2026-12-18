// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Db.SqlServer;
using Honua.Db.SqlServer.Features.FeatureStore;
using Honua.Db.SqlServer.Features.FeatureStore.Services;
using Honua.Tests.ProviderUnitSupport;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Db.SqlServer.Tests;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SqlServerAgentFeatureWriteGuardTests
{
    private static readonly ParcelsLayerFixture Parcels = new(DataProviderNames.SqlServer, "dbo.parcels")
    {
        ObjectIdField = "objectid",
        GeometryField = "shape",
        AttributeFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }],
    };

    [Fact]
    public async Task BoundWriter_WhenAgentWriteGuardIsBlocked_ThrowsBeforeOpeningConnection()
    {
        var factory = new RecordingConnectionFactory();
        var dataAccess = new SqlServerFeatureDataAccess(
            factory,
            Options.Create(new SqlServerOptions { EnableTransactionalEditing = true }),
            NullLogger<SqlServerFeatureDataAccess>.Instance)
        {
            HasPrivateSecretsEndpoint = static () => true,
        };
        var store = new SqlServerFeatureStore(
            dataAccess,
            v2Provider: null,
            new LayerReadSecurityResolver(null, null, null, null));
        var connection = new DataConnection
        {
            ConnectionId = Guid.NewGuid(),
            Name = "sql-edit-test",
            Provider = DataProviderNames.SqlServer,
            IsActive = true,
            SecretType = "aws",
            SecretRef = "aws:secretsmanager:us-east-1:sql-edit-secret",
        };
        var binding = Parcels.CreateBinding(store, connection);
        var writer = store.CreateWriterForBinding(binding);
        Assert.NotNull(writer);
        var feature = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty);
        var batch = FeatureEditBatch.Create(creates: [feature]);

        using var _ = AgentFeatureWriteGuard.BeginBlocked();

        await Assert.ThrowsAsync<AgentFeatureWriteApprovalRequiredException>(() => writer.BeginTransactionAsync());
        await Assert.ThrowsAsync<AgentFeatureWriteApprovalRequiredException>(() => writer.CreateAsync(1, feature));
        await Assert.ThrowsAsync<AgentFeatureWriteApprovalRequiredException>(() => writer.UpdateAsync(1, feature));
        await Assert.ThrowsAsync<AgentFeatureWriteApprovalRequiredException>(() => writer.DeleteAsync(1, 1));
        await Assert.ThrowsAsync<AgentFeatureWriteApprovalRequiredException>(() => writer.ApplyEditsAsync(1, batch));

        Assert.False(factory.WasCalled);
    }

    private sealed class RecordingConnectionFactory : ISqlServerConnectionFactory
    {
        public bool WasCalled { get; private set; }

        public Task<SqlConnection> OpenAsync(DataConnection? dataConnection, CancellationToken cancellationToken)
        {
            WasCalled = true;
            throw new InvalidOperationException("Connection should not open when guard is blocked.");
        }

        public Task<SqlConnection> OpenForEditingAsync(DataConnection connection, CancellationToken cancellationToken)
            => OpenAsync(connection, cancellationToken);
    }
}
