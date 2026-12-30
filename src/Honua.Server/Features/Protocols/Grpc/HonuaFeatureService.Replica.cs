// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Google.Protobuf;
using Grpc.Core;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Shared.Models;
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

        var call = await PrepareReplicaCallAsync(request, context).ConfigureAwait(false);
        using var layerScope = LayerDefinitionFilterScope.Push(call.Layer.Publication);
        var result = await call.Service.ReadPageAsync(call.Page, context.CancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            throw new RpcException(new Status(StatusCode.FailedPrecondition, "The committed change horizon moved backwards. Reinitialize the replica."));
        }

        return BuildReplicaPageResponse(result, call);
    }

    private async Task<ReplicaCallContext> PrepareReplicaCallAsync(
        Proto.DownloadReplicaPageRequest request, ServerCallContext context)
    {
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

        var source = new ReplicaReadSource
        {
            ObjectIds = reader,
            Pages = pagedReader,
            LayerId = layer.StorageLayerId,
            Query = projection.Query
        };
        return new ReplicaCallContext
        {
            Layer = layer,
            Projection = projection,
            Tokens = tokens,
            Page = BuildReplicaReadPage(request, source, tokens),
            Service = services.GetRequiredService<ReplicaReadService>()
        };
    }

    private static ReplicaReadPage BuildReplicaReadPage(
        Proto.DownloadReplicaPageRequest request, ReplicaReadSource source, GrpcReplicaTokens tokens) =>
        new()
        {
            Source = source,
            PageSize = request.PageSize == 0 ? 100 : request.PageSize,
            Continuation = request.HasPageToken ? tokens.DecodePage(request.PageToken) : null,
            Checkpoint = request.HasCheckpoint ? tokens.DecodeCheckpoint(request.Checkpoint) : null
        };

    private static Proto.DownloadReplicaPageResponse BuildReplicaPageResponse(
        ReplicaReadResult result, ReplicaCallContext call)
    {
        var response = new Proto.DownloadReplicaPageResponse
        {
            SpatialReference = GrpcConversionHelpers.ToProtoSpatialReference(call.Projection.ResponseSpatialReference)
        };
        response.Upserts.AddRange(result.Upserts.Select(feature => ToReplicaFeature(feature, call.Layer, call.Projection)));
        response.DeletedObjectIds.AddRange(result.DeletedObjectIds);
        if (result.Continuation is ReplicaPosition continuation)
        {
            response.NextPageToken = call.Tokens.EncodePage(continuation);
        }
        else
        {
            response.Checkpoint = call.Tokens.EncodeCheckpoint(result.ThroughGeneration);
        }

        return response;
    }

    private static async Task<IFeatureReader> ResolveReplicaReaderAsync(
        GrpcLayerContext layer, IServiceProvider services, CancellationToken cancellationToken)
    {
        if (layer.Snapshot is null ||
            !FieldNames.ObjectId.Equals(layer.ObjectIdFieldName, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(layer.Resource.PermanentFilter?.Expression) ||
            !string.IsNullOrWhiteSpace(layer.Publication.PermanentFilter?.Expression))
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
            writer.Write(layer.Service.Metadata.Id);
            writer.Write(layer.Publication.Metadata.Id);
            writer.Write(layer.Resource.Metadata.Id);
            writer.Write(layer.StorageLayerId);
            writer.Write(http.RequestServices.GetService<ITenantContext>()?.TenantId ?? string.Empty);
            var spatialReference = GrpcConversionHelpers.ToProtoSpatialReference(projection.ResponseSpatialReference).ToByteArray();
            writer.Write(spatialReference.Length);
            writer.Write(spatialReference);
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

    private static Proto.Feature ToReplicaFeature(Feature feature, GrpcLayerContext layer, QueryContext projection) =>
        WithGlobalId(GrpcConversionHelpers.ToProtoFeatureWithOptions(feature,
            new GrpcConversionHelpers.ProtoFeatureConversionOptions
            {
                IncludeGeometry = projection.ReturnGeometry,
                GeometryLimits = projection.GeometryLimits,
                ObjectIdFieldName = layer.ObjectIdFieldName,
                HiddenFields = projection.AttributeHiddenFields,
                ExactFieldTypes = projection.ExactFieldTypes,
                ReadFieldTypes = projection.ReadFieldTypes
            }), feature, projection.GlobalIdField);

    private static RpcException UnsupportedReplicaLayer() =>
        new(new Status(StatusCode.FailedPrecondition, "Replica downloads require a managed PostGIS layer with standard object IDs and no row filters."));

    private sealed record ReplicaCallContext
    {
        internal required GrpcLayerContext Layer { get; init; }

        internal required QueryContext Projection { get; init; }

        internal required GrpcReplicaTokens Tokens { get; init; }

        internal required ReplicaReadPage Page { get; init; }

        internal required ReplicaReadService Service { get; init; }
    }
}
