// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Grpc.Core;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Queries.Filters;
using Microsoft.AspNetCore.DataProtection;
using Proto = Geospatial.V1;

namespace Honua.Server.Features.Protocols.Grpc;

internal sealed partial class HonuaFeatureService
{
    private const int MaximumReplicaPageSize = 500;

    public override async Task<Proto.DownloadReplicaPageResponse> DownloadReplicaPage(
        Proto.DownloadReplicaPageRequest request, ServerCallContext context)
    {
        if ((request.HasCheckpoint && request.HasPageToken) || request.PageSize is < 0 or > MaximumReplicaPageSize)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Specify at most one replica token and a page_size between 0 and 500."));
        }

        var cancellationToken = context.CancellationToken;
        var http = context.GetHttpContext();
        var services = http.RequestServices;
        var layer = await ValidateGrpcLayerAsync(request.ServiceId, request.LayerId, cancellationToken).ConfigureAwait(false);
        await EnsureReadAccessAsync(context, layer.Service, layer.Resource).ConfigureAwait(false);

        var reader = await ResolveReplicaReaderAsync(layer, services, cancellationToken).ConfigureAwait(false);
        if (reader is not IPagedFeatureReader pagedReader)
        {
            throw UnsupportedReplicaLayer();
        }

        var tracker = services.GetRequiredService<IChangeTracker>();
        var projection = await CreateQueryContextAsync(
            new Proto.QueryFeaturesRequest { ReturnGeometry = true }, layer, services, cancellationToken).ConfigureAwait(false);
        var tokens = new GrpcReplicaTokens(services.GetRequiredService<IDataProtectionProvider>(),
            ReplicaTokenBinding(layer, projection, http),
            (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());

        var horizon = await tracker.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
        var position = request.HasPageToken
            ? tokens.DecodePage(request.PageToken)
            : request.HasCheckpoint
                ? new ReplicaPosition(false, horizon, tokens.DecodeCheckpoint(request.Checkpoint), 0)
                : await StartSnapshotAsync(reader, layer.StorageLayerId, projection.Query, horizon, cancellationToken).ConfigureAwait(false);
        if (position.ThroughGeneration > horizon || (!position.IsSnapshot && position.Cursor > position.ThroughGeneration))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "The committed change horizon moved backwards. Reinitialize the replica."));
        }

        var page = new ReplicaReadPage(pagedReader, tracker, layer, projection, position,
            request.PageSize == 0 ? 100 : request.PageSize);
        var response = new Proto.DownloadReplicaPageResponse
        {
            SpatialReference = GrpcConversionHelpers.ToProtoSpatialReference(projection.ResponseSpatialReference)
        };
        var next = position.IsSnapshot
            ? await ReadSnapshotPageAsync(page, response, cancellationToken).ConfigureAwait(false)
            : await ReadDeltaPageAsync(page, response, cancellationToken).ConfigureAwait(false);

        if (next is long cursor)
        {
            response.NextPageToken = tokens.EncodePage(position with { Cursor = cursor });
        }
        else
        {
            response.Checkpoint = tokens.EncodeCheckpoint(position.ThroughGeneration);
        }

        return response;
    }

    private static async Task<IFeatureReader> ResolveReplicaReaderAsync(
        GrpcLayerContext layer, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (layer.Snapshot is null ||
            !FieldNames.ObjectId.Equals(layer.ObjectIdFieldName, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(layer.Resource.PermanentFilter?.Expression))
        {
            throw UnsupportedReplicaLayer();
        }

        var rls = services.GetRequiredService<IRowLevelSecurityFilterSource>();
        if (await rls.ResolveAsync(layer.Resource, cancellationToken).ConfigureAwait(false) is not null)
        {
            throw UnsupportedReplicaLayer();
        }

        var router = services.GetRequiredService<FeatureProviderQueryRouter>();
        var binding = await router.ResolveBindingAsync(layer.Snapshot, layer.Service, layer.Resource, layer.Publication,
            layer.StorageLayerId, FeatureProviderReadOperation.Query, cancellationToken).ConfigureAwait(false);
        if (binding.Connection is not null ||
            !DataProviderNames.Postgis.Equals(binding.Provider.ProviderName, StringComparison.OrdinalIgnoreCase) ||
            !IsManagedReplicaMapping(binding.StorageMapping, layer.StorageLayerId) ||
            binding.StorageLayerId != layer.StorageLayerId ||
            binding.Provider is not IBindableFeatureDataProvider provider)
        {
            throw UnsupportedReplicaLayer();
        }

        return provider.CreateReaderForBinding(binding);
    }

    private static bool IsManagedReplicaMapping(FeatureStorageMapping mapping, int layerId) =>
        !mapping.IsSourceBacked &&
        string.Equals(mapping.TableName, FeatureStorageMapping.ManagedFeaturesTableName, StringComparison.Ordinal) &&
        (string.IsNullOrEmpty(mapping.SchemaName) || string.Equals(mapping.SchemaName, "honua", StringComparison.Ordinal)) &&
        string.IsNullOrEmpty(mapping.CatalogName) &&
        string.IsNullOrEmpty(mapping.DatabaseName) &&
        string.Equals(mapping.PrimaryKeyColumn, FieldNames.ObjectId, StringComparison.Ordinal) &&
        string.Equals(mapping.AttributesColumn, "attributes", StringComparison.Ordinal) &&
        string.Equals(mapping.LayerDiscriminatorColumn, "layer_id", StringComparison.Ordinal) &&
        mapping.LayerDiscriminatorValue == layerId;

    private static string ReplicaTokenBinding(GrpcLayerContext layer, QueryContext projection, HttpContext http)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(layer.Snapshot!.Revision);
            writer.Write(layer.Service.Metadata.Id);
            writer.Write(layer.Publication.Metadata.Id);
            writer.Write(layer.Resource.Metadata.Id);
            writer.Write(layer.StorageLayerId);
            writer.Write(http.RequestServices.GetService<ITenantContext>()?.TenantId ?? string.Empty);
            writer.Write(projection.AttributeHiddenFields.Count);
            foreach (var field in projection.AttributeHiddenFields.Order(StringComparer.Ordinal))
            {
                writer.Write(field);
            }
            var identities = http.User.Identities.OrderBy(identity => identity.AuthenticationType, StringComparer.Ordinal).ToArray();
            writer.Write(identities.Length);
            foreach (var identity in identities)
            {
                WriteRelatedIdentity(writer, identity);
            }
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray()));
    }

    private static async Task<ReplicaPosition> StartSnapshotAsync(IFeatureReader reader, int layerId, FeatureQuery query,
        long horizon, CancellationToken cancellationToken)
    {
        var ids = await reader.QueryObjectIdsAsync(layerId, query with
        {
            Limit = 1,
            OrderBy = [new OrderByClause(FieldNames.ObjectId, ascending: false)]
        }, cancellationToken).ConfigureAwait(false);
        return new ReplicaPosition(true, horizon, long.MinValue, ids.IsDefaultOrEmpty ? long.MinValue : ids[0]);
    }

    private static async Task<long?> ReadSnapshotPageAsync(ReplicaReadPage page,
        Proto.DownloadReplicaPageResponse response, CancellationToken cancellationToken)
    {
        var result = await page.Reader.QueryPageAsync(page.Layer.StorageLayerId, page.Projection.Query with
        {
            SqlFilter = new SqlFragment("objectid > @p0 AND objectid <= @p1", [page.Position.Cursor, page.Position.MaximumObjectId]),
            Limit = page.PageSize,
            OrderBy = [OrderByClause.Asc(FieldNames.ObjectId)]
        }, cancellationToken).ConfigureAwait(false);

        foreach (var feature in result.Items)
        {
            response.Upserts.Add(ToReplicaFeature(feature, page.Layer, page.Projection));
        }

        return result.HasMoreResults && result.Items.Length > 0 ? result.Items[^1].Id : null;
    }

    private static async Task<long?> ReadDeltaPageAsync(ReplicaReadPage page,
        Proto.DownloadReplicaPageResponse response, CancellationToken cancellationToken)
    {
        var changes = await page.Tracker.GetChangesInWindowAsync(new FeatureChangeWindow
        {
            SinceGeneration = page.Position.Cursor,
            ThroughGeneration = page.Position.ThroughGeneration,
            LayerIds = [page.Layer.StorageLayerId],
            Limit = page.PageSize + 1,
            PreserveIndividualChanges = true
        }, cancellationToken).ConfigureAwait(false);
        var lastIndex = Math.Min(changes.Count, page.PageSize) - 1;
        var pageChanges = changes.Take(page.PageSize).GroupBy(change => change.ObjectId)
            .Select(group => group.Last()).ToArray();
        var upsertIds = pageChanges.Where(change => change.Operation != FeatureChangeOperation.Delete)
            .Select(change => change.ObjectId).ToImmutableArray();
        var features = new Dictionary<long, Feature>();
        if (!upsertIds.IsEmpty)
        {
            var result = await page.Reader.QueryPageAsync(page.Layer.StorageLayerId, page.Projection.Query with
            {
                Limit = upsertIds.Length,
                ObjectIds = upsertIds
            }, cancellationToken).ConfigureAwait(false);
            features = result.Items.ToDictionary(feature => feature.Id);
        }

        foreach (var change in pageChanges)
        {
            if (features.TryGetValue(change.ObjectId, out var feature))
            {
                response.Upserts.Add(ToReplicaFeature(feature, page.Layer, page.Projection));
            }
            else
            {
                response.DeletedObjectIds.Add(change.ObjectId);
            }
        }

        return changes.Count > page.PageSize ? changes[lastIndex].Generation : null;
    }

    private static Proto.Feature ToReplicaFeature(Feature feature, GrpcLayerContext layer, QueryContext projection) =>
        WithGlobalId(GrpcConversionHelpers.ToProtoFeatureWithOptions(feature,
            new GrpcConversionHelpers.ProtoFeatureConversionOptions
            {
                IncludeGeometry = projection.ReturnGeometry,
                GeometryLimits = projection.GeometryLimits,
                ObjectIdFieldName = layer.ObjectIdFieldName,
                HiddenFields = projection.AttributeHiddenFields,
                ExactFieldTypes = projection.ExactFieldTypes
            }), feature, projection.GlobalIdField);

    private static RpcException UnsupportedReplicaLayer() =>
        new(new Status(StatusCode.FailedPrecondition, "Replica downloads require a managed PostGIS layer with standard object IDs and no row filters."));

    private readonly record struct ReplicaReadPage(IPagedFeatureReader Reader, IChangeTracker Tracker, GrpcLayerContext Layer,
        QueryContext Projection, ReplicaPosition Position, int PageSize);
}
