// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.Extensions.Options;

namespace Honua.Io.Export;

// An export writes the rows the query protocols serve. A layer outside the server's own features table
// (a customer's table on a data connection, another provider) is read through its bound reader, so it
// exports that table as it is now rather than the copy taken at publish.
internal static class ExportLayerReader
{
    public const string UnsupportedProviderMessage =
        "This layer's data provider cannot stream an export. Query the layer through FeatureServer or OGC API Features instead.";

    // The readers an export of this layer uses: the layer's own when it lives outside the server's features
    // table, the server's store otherwise; null when the layer's provider cannot stream.
    public static async Task<ExportReaders?> ResolveReadersAsync(
        HttpContext httpContext,
        MetadataV2ServiceLayerTriple layer,
        ExportReaders serverStore)
    {
        return await LayerFeatureReaders.ResolveSourceAsync(httpContext.RequestServices, layer, httpContext.RequestAborted).ConfigureAwait(false) switch
        {
            null => serverStore,
            IStreamingFeatureStore stream and IFeatureReader reader => new ExportReaders(reader, stream),
            _ => null
        };
    }

    // Storage layer ids are allocated per connection, so a queued job also pins the binding it was planned against.
    public static string? ResolveStorageBindingId(MetadataV2ServiceLayerTriple layer)
        => layer.Snapshot?.ResolveStorageBinding(layer.Publication)?.Metadata.Id;

    public static async Task<ExportJobSource> ResolveJobSourceAsync(
        IServiceProvider services,
        ExportJob job,
        CancellationToken cancellationToken)
    {
        var validator = services.GetService<IResourceValidator>();
        if (validator is null)
        {
            return new ExportJobSource(services.GetRequiredService<IStreamingFeatureStore>(), Publication: null);
        }

        var validation = await validator.ValidateServiceLayerV2Async(job.ServiceName, job.ServiceLayerIndex, cancellationToken)
            .ConfigureAwait(false);
        if (!validation.IsValid
            || validation.Resource.StorageLayerId != job.StorageLayerId
            || !string.Equals(ResolveStorageBindingId(validation.Resource), job.StorageBindingId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The exported layer is no longer published with the same storage.");
        }

        EnsureJobTenantVisible(services, job, validation.Resource);

        var stream = await LayerFeatureReaders.ResolveSourceAsync(services, validation.Resource, cancellationToken).ConfigureAwait(false) switch
        {
            null => services.GetRequiredService<IStreamingFeatureStore>(),
            IStreamingFeatureStore layerStream => layerStream,
            _ => throw new InvalidOperationException(UnsupportedProviderMessage)
        };
        return new ExportJobSource(stream, validation.Resource.Publication);
    }

    private static void EnsureJobTenantVisible(
        IServiceProvider services,
        ExportJob job,
        MetadataV2ServiceLayerTriple triple)
    {
        var tenantOptions = services.GetService<IOptions<TenantContextOptions>>()?.Value;
        if (tenantOptions is not { Enabled: true })
        {
            return;
        }

        var submitter = job.Submitter ?? JobSecurityScope.Current?.Submitter;
        if (submitter is null)
        {
            throw new InvalidOperationException("The exported layer is no longer accessible to the export submitter.");
        }

        var principal = JobSecurityContextCapture.Restore(submitter);
        var hasMultiTenantAdminRole = principal.Identity?.IsAuthenticated == true
            && tenantOptions.MultiTenantAdminRoles.Any(role => !string.IsNullOrWhiteSpace(role) && principal.IsInRole(role));
        var hasIdentityTenantBinding = HasIdentityTenantBindingClaim(submitter, tenantOptions);
        var hasCrossTenantAuthority = hasMultiTenantAdminRole
            || (job.SubmitterHasPlatformAdminAuthority && !hasIdentityTenantBinding)
            || (string.IsNullOrWhiteSpace(submitter.TenantId) && !hasIdentityTenantBinding);
        if (hasCrossTenantAuthority)
        {
            return;
        }

        if (!IsTenantAdminLayerVisible(triple, submitter.TenantId))
        {
            throw new InvalidOperationException("The exported layer is no longer accessible to the export submitter.");
        }
    }

    // TenantContextMiddleware populates submitter.TenantId from DefaultTenantId (e.g. "public") even for
    // unbound platform-admin API keys, so check the captured identity claims for an explicit tenant binding.
    private static bool HasIdentityTenantBindingClaim(JobSecurityContext submitter, TenantContextOptions options)
    {
        var claimTypes = options.TenantClaimTypes
            .Where(static claimType => !string.IsNullOrWhiteSpace(claimType))
            .Append(AdminApiKeyPermission.ApprovedOperationTenantClaim)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var claim in submitter.Claims)
        {
            if (!string.IsNullOrWhiteSpace(claim.Value) && claimTypes.Contains(claim.Type))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsTenantAdminLayerVisible(MetadataV2ServiceLayerTriple triple, string? tenantId)
    {
        if (string.IsNullOrWhiteSpace(triple.Service.Metadata.Tenant)
            || !MetadataV2TenantVisibility.IsVisibleToTenant(triple.Service, tenantId)
            || !MetadataV2TenantVisibility.IsVisibleToTenant(triple.Publication, triple.Resource, triple.Service, tenantId))
        {
            return false;
        }

        if (triple.Snapshot is null)
        {
            return !string.IsNullOrWhiteSpace(triple.Resource.Metadata.Tenant);
        }

        var hasTenantOwnership = !string.IsNullOrWhiteSpace(triple.Resource.Metadata.Tenant);
        var sawPublication = false;
        foreach (var publication in triple.Snapshot.Graph.Publications)
        {
            if (!string.Equals(triple.Snapshot.ResolveResource(publication)?.Metadata.Id, triple.Resource.Metadata.Id, StringComparison.Ordinal))
            {
                continue;
            }

            sawPublication = true;
            triple.Snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service);
            if (!MetadataV2TenantVisibility.IsVisibleToTenant(publication, triple.Resource, service, tenantId))
            {
                return false;
            }

            if (!string.IsNullOrWhiteSpace(publication.Metadata.Tenant)
                || !string.IsNullOrWhiteSpace(service?.Metadata.Tenant))
            {
                hasTenantOwnership = true;
            }
        }

        return sawPublication ? hasTenantOwnership : !string.IsNullOrWhiteSpace(triple.Resource.Metadata.Tenant);
    }
}

// A null publication means the process has no Metadata v2 graph, so no published layer can restrict the rows.
internal sealed record ExportJobSource(IStreamingFeatureStore Stream, MetadataV2Layer? Publication);

internal sealed record ExportReaders(IFeatureReader Reader, IStreamingFeatureStore Stream);
