// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.MultiTenancy;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.Exports;

// LayerId is null in a record saved before it was kept; every layer of the dataset in that service must then qualify.
internal sealed record PublicExportLayerTarget(string ServiceId, string ResourceId, string? LayerId);

internal sealed record PublicExportLayer(MetadataV2Object Resource, MetadataV2Service Service, MetadataV2Layer Publication);

internal enum PublicExportEligibilityStatus
{
    Eligible,
    Ineligible,
    Unverified
}

internal sealed record PublicExportEligibilityResult
{
    public PublicExportEligibilityStatus Status { get; init; }

    public bool IsEligible => Status == PublicExportEligibilityStatus.Eligible;

    public bool IsUnverified => Status == PublicExportEligibilityStatus.Unverified;

    public string? Reason { get; init; }

    public PublicExportPolicyFailure? PolicyFailure { get; init; }

    public static PublicExportEligibilityResult Eligible { get; } = new() { Status = PublicExportEligibilityStatus.Eligible };

    public static PublicExportEligibilityResult Ineligible(string reason)
        => new() { Status = PublicExportEligibilityStatus.Ineligible, Reason = reason };

    public static PublicExportEligibilityResult Unenforceable(PublicExportPolicyFailure failure)
        => Ineligible(PublicExportEligibility.ReasonPolicyUnenforceable) with { PolicyFailure = failure };

    public static PublicExportEligibilityResult Unverified(PublicExportPolicyFailure failure)
        => new()
        {
            Status = PublicExportEligibilityStatus.Unverified,
            Reason = PublicExportEligibility.ReasonPolicyEvaluationFailed,
            PolicyFailure = failure
        };
}

internal sealed record PublicExportPolicyFailure(string LayerId, Exception Exception);

// A public Export is served directly from object storage / CDN with no server in the request path.
// It may be promoted only when an anonymous reader would see every row and every field.
internal sealed class PublicExportEligibility(
    IServiceProvider services,
    IOptions<TenantIsolationOptions>? tenantIsolation = null,
    IOptions<TenantContextOptions>? tenantContext = null)
{
    private static readonly ClaimsPrincipal AnonymousPrincipal = new(new ClaimsIdentity());

    internal const string ReasonMultiTenancyEnabled = "stays on signed-in routes: multi-tenancy is enabled";
    internal const string ReasonTenantScoped = "stays on signed-in routes: layer is tenant-scoped";
    internal const string ReasonAnonymousDenied = "stays on signed-in routes: anonymous read is not allowed";
    internal const string ReasonRowFilter = "stays on signed-in routes: row filter";
    internal const string ReasonHiddenField = "stays on signed-in routes: hidden field";
    internal const string ReasonPolicyEvaluationFailed = "stays on signed-in routes: read policy could not be verified";
    internal const string ReasonPolicyUnenforceable = "stays on signed-in routes: read policy cannot be enforced";
    internal const string ReasonNotPubliclyPublished = "stays on signed-in routes: layer is no longer publicly published";

    public async Task<PublicExportEligibilityResult> EvaluateSnapshotAsync(
        MetadataV2GraphSnapshot snapshot,
        PublicExportLayerTarget target,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(target);
        if (!snapshot.Index.ServicesById.TryGetValue(target.ServiceId, out var service) ||
            !snapshot.Index.ResourcesById.TryGetValue(target.ResourceId, out var resource))
        {
            return PublicExportEligibilityResult.Ineligible(ReasonNotPubliclyPublished);
        }

        var layers = snapshot.Graph.Publications.Where(candidate =>
            snapshot.IsRoutable(candidate) &&
            string.Equals(candidate.ServiceId, target.ServiceId, StringComparison.Ordinal) &&
            string.Equals(candidate.ResourceId, target.ResourceId, StringComparison.Ordinal) &&
            (target.LayerId is null || string.Equals(candidate.Metadata.Id, target.LayerId, StringComparison.Ordinal))).ToArray();
        if (layers.Length == 0 ||
            !layers.All(layer => MetadataV2TenantVisibility.IsVisibleToTenant(layer, resource, service, requestTenant: null)))
        {
            return PublicExportEligibilityResult.Ineligible(ReasonNotPubliclyPublished);
        }

        return await EvaluateLayersAsync(
            new SnapshotEvaluationContext(snapshot, resource, service),
            layers,
            cancellationToken).ConfigureAwait(false);
    }

    private readonly record struct SnapshotEvaluationContext(
        MetadataV2GraphSnapshot Snapshot,
        MetadataV2Object Resource,
        MetadataV2Service Service);

    private async Task<PublicExportEligibilityResult> EvaluateLayersAsync(
        SnapshotEvaluationContext context,
        MetadataV2Layer[] layers,
        CancellationToken cancellationToken)
    {
        PublicExportEligibilityResult? unverified = null;
        foreach (var layer in layers)
        {
            if (LayerReadSecurityTarget.ForLayer(context.Snapshot, context.Resource, layer).HasPermanentFilter)
            {
                return PublicExportEligibilityResult.Ineligible(ReasonRowFilter);
            }

            var result = await EvaluateAsync(
                new PublicExportLayer(context.Resource, context.Service, layer),
                cancellationToken).ConfigureAwait(false);
            if (result.IsUnverified)
            {
                unverified ??= result;
                continue;
            }

            if (!result.IsEligible)
            {
                return result;
            }
        }

        return unverified ?? PublicExportEligibilityResult.Eligible;
    }

    public async Task<PublicExportEligibilityResult> EvaluateAsync(
        PublicExportLayer layer,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(layer);
        var (resource, service, publication) = layer;
        if (EvaluateStaticRestrictions(layer) is { } staticFailure)
        {
            return staticFailure;
        }

        var accessDecision = await AccessPolicyHelpers.EvaluateResourceAccessCoreAsync(
            services,
            AnonymousPrincipal,
            tenantId: null,
            applyTenantScope: false,
            resource,
            service,
            AuthorizationOperation.Export,
            cancellationToken).ConfigureAwait(false);
        if (!accessDecision.IsAllowed)
        {
            return PublicExportEligibilityResult.Ineligible(ReasonAnonymousDenied);
        }

        using var layerScope = LayerDefinitionFilterScope.Push(publication);
        return await EvaluateAnonymousPoliciesAsync(layer, cancellationToken).ConfigureAwait(false);
    }

    private PublicExportEligibilityResult? EvaluateStaticRestrictions(PublicExportLayer layer)
    {
        var (resource, service, publication) = layer;
        if (tenantIsolation?.Value.Enabled == true || tenantContext?.Value.Enabled == true)
        {
            return PublicExportEligibilityResult.Ineligible(ReasonMultiTenancyEnabled);
        }

        if (!MetadataV2TenantVisibility.IsVisibleToTenant(resource, requestTenant: null) ||
            !MetadataV2TenantVisibility.IsVisibleToTenant(service, requestTenant: null))
        {
            return PublicExportEligibilityResult.Ineligible(ReasonTenantScoped);
        }

        if (!string.IsNullOrWhiteSpace(resource.PermanentFilter?.Expression) ||
            !string.IsNullOrWhiteSpace(publication.PermanentFilter?.Expression))
        {
            return PublicExportEligibilityResult.Ineligible(ReasonRowFilter);
        }

        return resource.SchemaFields.Any(field => field.Hidden)
            ? PublicExportEligibilityResult.Ineligible(ReasonHiddenField)
            : null;
    }

    [RequiresPublishedLayerScope]
    private async Task<PublicExportEligibilityResult> EvaluateAnonymousPoliciesAsync(
        PublicExportLayer layer,
        CancellationToken cancellationToken)
    {
        try
        {
            var resolver = CreateAnonymousSecurityResolver();
            var query = await resolver.ApplyAsync(layer.Resource, new FeatureQuery(), cancellationToken).ConfigureAwait(false);
            if (query.EnforcedSqlFilter is not null)
            {
                return PublicExportEligibilityResult.Ineligible(ReasonRowFilter);
            }

            return query.EnforcedMaskedFields is { IsDefaultOrEmpty: false }
                ? PublicExportEligibilityResult.Ineligible(ReasonHiddenField)
                : PublicExportEligibilityResult.Eligible;
        }
        catch (Exception exception) when (exception is IUnenforceableReadPolicyFailure or ResourceAccessDeniedException)
        {
            return PublicExportEligibilityResult.Unenforceable(new(layer.Publication.Metadata.Id, exception));
        }
        catch (Exception exception) when (exception is not OperationCanceledException and not OutOfMemoryException)
        {
            return PublicExportEligibilityResult.Unverified(new(layer.Publication.Metadata.Id, exception));
        }
    }

    private LayerReadSecurityResolver CreateAnonymousSecurityResolver()
    {
        var filterExpressionService = services.GetService<IFilterExpressionService>();
        var graphProvider = services.GetService<IMetadataV2GraphProvider>();
        var rbacOptions = services.GetService<IOptions<RbacOptions>>() ?? Options.Create(new RbacOptions());
        var anonymousAccessor = new StaticHttpContextAccessor(new DefaultHttpContext
        {
            User = AnonymousPrincipal,
            RequestServices = services
        });

        IRowLevelSecurityFilterSource? rlsSource = services.GetService<IRlsPolicyStore>() is { } rlsStore &&
            graphProvider is not null && filterExpressionService is not null
            ? new RowLevelSecurityFilterSource(
                anonymousAccessor, rlsStore, graphProvider, filterExpressionService, rbacOptions,
                services.GetRequiredService<ILogger<RowLevelSecurityFilterSource>>(), services)
            : services.GetService<IRowLevelSecurityFilterSource>();

        IFieldMaskSource? fieldMaskSource = services.GetService<IFieldMaskPolicyStore>() is { } maskStore &&
            graphProvider is not null
            ? new FieldMaskSource(
                anonymousAccessor, maskStore, graphProvider, rbacOptions,
                services.GetRequiredService<ILogger<FieldMaskSource>>(), services)
            : services.GetService<IFieldMaskSource>();

        return new LayerReadSecurityResolver(graphProvider, filterExpressionService, rlsSource, fieldMaskSource);
    }

    private sealed class StaticHttpContextAccessor(HttpContext context) : IHttpContextAccessor
    {
        public HttpContext? HttpContext
        {
            get => context;
            set => _ = value;
        }
    }
}
