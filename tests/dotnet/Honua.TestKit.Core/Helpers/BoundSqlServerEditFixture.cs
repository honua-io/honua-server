// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text.Json;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using NSubstitute;

namespace Honua.TestKit.Helpers;

public sealed record SourceBackedGraphSpec
{
    public string Protocol { get; init; } = ServiceProtocols.FeatureServer;
    public string Identifier { get; init; } = "0";
    public bool NumericIdentifier { get; init; } = true;
    public bool IncludeGlobalId { get; init; }
}

public sealed record SourceBackedGraphBundle(
    MetadataV2GraphSnapshot Snapshot,
    MetadataV2Service Service,
    MetadataV2Object Resource)
{
    public MetadataV2Layer Publication => Snapshot.Graph.Publications.Single();
}

public static class BoundSqlServerEditFixture
{
    private static readonly string[] _editCapabilities = ["Query", "Create", "Update", "Delete", "Editing"];

    public static SourceBackedGraphBundle CreateSnapshot(Guid connectionId, SourceBackedGraphSpec? spec = null)
    {
        spec ??= new SourceBackedGraphSpec();
        var fields = new List<MetadataV2Field>
        {
            new() { Name = "objectid", Type = MetadataV2FieldType.BigInteger, Nullable = false, SemanticRoles = ["id.primary"] },
            new() { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
        };
        if (spec.IncludeGlobalId)
        {
            fields.Add(new() { Name = "globalid", Type = MetadataV2FieldType.Uuid, Nullable = false });
        }

        var graph = BuildGraph(connectionId, spec, fields);
        var snapshot = new MetadataV2GraphSnapshot(graph, "etag", DateTimeOffset.UnixEpoch);
        return new SourceBackedGraphBundle(snapshot, graph.Services.Single(), graph.Resources.Single());
    }

    private static MetadataV2Graph BuildGraph(
        Guid connectionId, SourceBackedGraphSpec spec, IReadOnlyList<MetadataV2Field> fields)
    {
        var capabilities = JsonSerializer.SerializeToElement(_editCapabilities);
        return new MetadataV2Graph
        {
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "svc", Name = "svc" },
                    Protocols = [spec.Protocol],
                    Options = new Dictionary<string, JsonElement> { ["capabilities"] = capabilities }
                }
            ],
            Connections =
            [
                new MetadataV2Connection
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = connectionId.ToString(), Name = "rds-sqlserver" },
                    Type = MetadataV2ConnectionType.Database,
                    Provider = DataProviderNames.SqlServer
                }
            ],
            Resources = [BuildResource(spec, fields)],
            StorageBindings = [BuildBinding(connectionId)],
            Publications = [BuildPublication(spec)]
        };
    }

    private static MetadataV2Object BuildResource(SourceBackedGraphSpec spec, IReadOnlyList<MetadataV2Field> fields) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-sql", Name = "parcels" },
        Type = MetadataV2ObjectType.FeatureDataset,
        StorageBindingIds = ["bind-sql"],
        Editing = spec.IncludeGlobalId ? new MetadataV2ObjectEditing { GlobalIdField = "globalid" } : null,
        SchemaFields = fields
    };

    private static MetadataV2StorageBinding BuildBinding(Guid connectionId) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "bind-sql", Name = "bind-sql" },
        ResourceId = "res-sql",
        ConnectionId = connectionId.ToString(),
        StorageType = MetadataV2StorageType.RelationalTable,
        Locator = "dbo.parcels",
        StorageLayerId = 7,
        Options = new Dictionary<string, JsonElement> { ["sourceBacked"] = JsonSerializer.SerializeToElement(true) }
    };

    private static MetadataV2Layer BuildPublication(SourceBackedGraphSpec spec) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "pub-sql", Name = "parcels" },
        ResourceId = "res-sql",
        ServiceId = "svc",
        StorageBindingId = "bind-sql",
        Identifier = new MetadataV2LayerIdentifier { Value = spec.Identifier, IsNumeric = spec.NumericIdentifier }
    };

    public static FeatureProviderQueryRouter CreateRouter(
        Guid connectionId, IFeatureReader reader, IFeatureWriter? writer)
    {
        var provider = Substitute.For<IFeatureDataProvider, IBindableFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.SqlServer);
        provider.Capabilities.Returns(new FeatureProviderCapabilities { SupportsQuery = true });
        provider.Reader.Returns(reader);
        ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(Arg.Any<FeatureProviderBinding>()).Returns(reader);
        ((IBindableFeatureDataProvider)provider).CreateWriterForBinding(Arg.Any<FeatureProviderBinding>()).Returns(writer);

        var registry = Substitute.For<ISecureConnectionRegistry>();
        registry.GetConnectionAsync(connectionId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new DataConnection
            {
                ConnectionId = connectionId,
                Provider = DataProviderNames.SqlServer,
                Name = "rds-sqlserver",
                IsActive = true,
                SecretType = "aws",
                SecretRef = "aws:secretsmanager:test"
            });

        return new FeatureProviderQueryRouter(registry, new FeatureDataProviderRegistry([provider]), DataProviderNames.Postgis);
    }

    public static ClaimsPrincipal CreateEditorPrincipal(string userId = "alice")
        => new(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId), new Claim(ClaimTypes.Role, "editor")], "Test"));
}

public sealed class StubOutboxFeatureWriter : IFeatureWriter, IOutboxCapabilityProvider
{
    public bool SupportsTransactionalOutbox { get; init; }
    public bool ThrowNotSupported { get; init; }
    public FeatureEditResult? FixedResult { get; init; }
    public Exception? Failure { get; init; }
    public string? CapabilityLimitationDescription => null;
    public int ApplyCalls { get; private set; }

    public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
        => throw new NotSupportedException();

    public Task<FeatureEditResult> ApplyEditsAsync(
        int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
    {
        ApplyCalls++;
        if (ThrowNotSupported)
        {
            throw new NotSupportedException("Operation unsupported.");
        }
        if (Failure is { } failure)
        {
            throw failure;
        }
        if (FixedResult is { } preset)
        {
            return Task.FromResult(preset);
        }
        var rows = editBatch.Operations.IsDefaultOrEmpty
            ? editBatch.Creates.Select(FeatureEditOperation.Create)
                .Concat(editBatch.Updates.Select(FeatureEditOperation.Update))
                .Concat(editBatch.Deletes.Select(FeatureEditOperation.Delete))
                .ToArray()
            : editBatch.Operations.ToArray();
        ImmutableArray<EditOperationResult> ForKind(FeatureEditOperationKind kind)
            => [.. rows.Where(r => r.Kind == kind).Select(r => EditOperationResult.Success(r.ObjectId ?? 101))];
        var creates = ForKind(FeatureEditOperationKind.Create);
        var updates = ForKind(FeatureEditOperationKind.Update);
        var deletes = ForKind(FeatureEditOperationKind.Delete);
        return Task.FromResult(FeatureEditResult.Success(
            creates.Length,
            updates.Length,
            deletes.Length,
            createdIds: [.. creates.Select(r => r.ObjectId!.Value)],
            createResults: creates,
            updateResults: updates,
            deleteResults: deletes));
    }
}
