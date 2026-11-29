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

        var projection = await CreateQueryContextAsync(
            new Proto.QueryFeaturesRequest { ReturnGeometry = true }, layer, services, cancellationToken).ConfigureAwait(false);
        var tokens = new GrpcReplicaTokens(services.GetRequiredService<IDataProtectionProvider>(),
            ReplicaTokenBinding(layer, projection, http),
            (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow());

        var source = new ReplicaSource((reader, pagedReader), layer, projection);
        var page = new ReplicaReadPage(source, services.GetRequiredService<IChangeTracker>(),
            request.PageSize == 0 ? 100 : request.PageSize);
        var position = await ResolveReplicaPositionAsync(page, (request, tokens), cancellationToken).ConfigureAwait(false);
        return await ReadReplicaResponseAsync(page, (position, tokens), cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ReplicaPosition> ResolveReplicaPositionAsync(ReplicaReadPage page,
        (Proto.DownloadReplicaPageRequest Request, GrpcReplicaTokens Tokens) input, CancellationToken cancellationToken)
    {
        var (request, tokens) = input;
        var horizon = await page.Tracker.GetCurrentGenerationAsync(cancellationToken).ConfigureAwait(false);
        var position = request.HasPageToken
            ? tokens.DecodePage(request.PageToken)
            : request.HasCheckpoint
                ? new ReplicaPosition(ReplicaTokenKind.Delta, horizon, tokens.DecodeCheckpoint(request.Checkpoint))
                : await StartSnapshotAsync(page.Source, horizon, cancellationToken).ConfigureAwait(false);
        if (position.ThroughGeneration > horizon || (!position.IsSnapshot && position.Cursor > position.ThroughGeneration))
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "The committed change horizon moved backwards. Reinitialize the replica."));
        }

        return position;
    }

    private static async Task<Proto.DownloadReplicaPageResponse> ReadReplicaResponseAsync(ReplicaReadPage page,
        (ReplicaPosition Position, GrpcReplicaTokens Tokens) continuation, CancellationToken cancellationToken)
    {
        var (position, tokens) = continuation;
        var response = new Proto.DownloadReplicaPageResponse
        {
            SpatialReference = GrpcConversionHelpers.ToProtoSpatialReference(page.Source.Projection.ResponseSpatialReference)
        };
        var next = position.IsSnapshot
            ? await ReadSnapshotPageAsync(page, (position, response), cancellationToken).ConfigureAwait(false)
            : await ReadDeltaPageAsync(page, (position, response), cancellationToken).ConfigureAwait(false);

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

        var reader = provider.CreateReaderForBinding(binding);
        if (reader is not IBranchVersioningFeatureReader managedReader ||
            !await managedReader.SupportsBranchVersioningAsync(cancellationToken).ConfigureAwait(false))
        {
            throw UnsupportedReplicaLayer();
        }

        return reader;
    }

    private static bool IsManagedReplicaMapping(FeatureStorageMapping mapping, int layerId) =>
        !mapping.IsSourceBacked &&
        string.Equals(mapping.TableName, FeatureStorageMapping.ManagedFeaturesTableName, StringComparison.Ordinal) &&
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

    private static async Task<ReplicaPosition> StartSnapshotAsync(ReplicaSource source, long horizon, CancellationToken cancellationToken)
    {
        var ids = await source.Readers.ObjectIds.QueryObjectIdsAsync(source.Layer.StorageLayerId, source.Projection.Query with
        {
            Limit = 1,
            OrderBy = [new OrderByClause(FieldNames.ObjectId, ascending: false)]
        }, cancellationToken).ConfigureAwait(false);
        return new ReplicaPosition(ReplicaTokenKind.Snapshot, horizon, long.MinValue)
        {
            MaximumObjectId = ids.IsDefaultOrEmpty ? long.MinValue : ids[0]
        };
    }

    private static async Task<long?> ReadSnapshotPageAsync(ReplicaReadPage page,
        (ReplicaPosition Position, Proto.DownloadReplicaPageResponse Response) output, CancellationToken cancellationToken)
    {
        var (position, response) = output;
        var source = page.Source;
        var result = await source.Readers.Pages.QueryPageAsync(source.Layer.StorageLayerId, source.Projection.Query with
        {
            SqlFilter = new SqlFragment("objectid > @p0 AND objectid <= @p1", [position.Cursor, position.MaximumObjectId]),
            Limit = page.PageSize,
            OrderBy = [OrderByClause.Asc(FieldNames.ObjectId)]
        }, cancellationToken).ConfigureAwait(false);

        foreach (var feature in result.Items)
        {
            response.Upserts.Add(ToReplicaFeature(feature, source.Layer, source.Projection));
        }

        return result.HasMoreResults && result.Items.Length > 0 ? result.Items[^1].Id : null;
    }

    private static async Task<long?> ReadDeltaPageAsync(ReplicaReadPage page,
        (ReplicaPosition Position, Proto.DownloadReplicaPageResponse Response) output, CancellationToken cancellationToken)
    {
        var (position, response) = output;
        var source = page.Source;
        var changes = await page.Tracker.GetChangesInWindowAsync(new FeatureChangeWindow
        {
            SinceGeneration = position.Cursor,
            ThroughGeneration = position.ThroughGeneration,
            LayerIds = [source.Layer.StorageLayerId],
            Limit = page.PageSize + 1,
            PreserveIndividualChanges = true
        }, cancellationToken).ConfigureAwait(false);
        var lastIndex = Math.Min(changes.Count, page.PageSize) - 1;
        var pageChanges = changes.Take(page.PageSize).GroupBy(change => change.ObjectId)
            .Select(group => group.Last()).ToArray();
        var features = await ReadDeltaUpsertsAsync(source, pageChanges, cancellationToken).ConfigureAwait(false);

        foreach (var change in pageChanges)
        {
            if (features.TryGetValue(change.ObjectId, out var feature))
            {
                response.Upserts.Add(ToReplicaFeature(feature, source.Layer, source.Projection));
            }
            else
            {
                response.DeletedObjectIds.Add(change.ObjectId);
            }
        }

        return changes.Count > page.PageSize ? changes[lastIndex].Generation : null;
    }

    private static async Task<Dictionary<long, Feature>> ReadDeltaUpsertsAsync(ReplicaSource source,
        FeatureChange[] pageChanges, CancellationToken cancellationToken)
    {
        var upsertIds = pageChanges.Where(change => change.Operation != FeatureChangeOperation.Delete)
            .Select(change => change.ObjectId).ToImmutableArray();
        var features = new Dictionary<long, Feature>();
        if (!upsertIds.IsEmpty)
        {
            var result = await source.Readers.Pages.QueryPageAsync(source.Layer.StorageLayerId, source.Projection.Query with
            {
                Limit = upsertIds.Length,
                ObjectIds = upsertIds
            }, cancellationToken).ConfigureAwait(false);
            features = result.Items.ToDictionary(feature => feature.Id);
        }

        return features;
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

    private readonly record struct ReplicaSource(
        (IFeatureReader ObjectIds, IPagedFeatureReader Pages) Readers, GrpcLayerContext Layer, QueryContext Projection);

    private readonly record struct ReplicaReadPage(ReplicaSource Source, IChangeTracker Tracker, int PageSize);
}
