// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Globalization;
using System.Security.Claims;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Licensing;
using Honua.Infrastructure.Models;
using Honua.Infrastructure.Services;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Common;

namespace Honua.Server.Features.Streaming;

internal static partial class FeatureStreamEndpoints
{
    private const string UnsupportedFilterMessage = "Streaming subscriptions do not support the requested filter expression.";

    private readonly record struct SubscriptionParseResult(
        StreamSubscriptionFilter? Filter,
        bool HasSubscription,
        FeatureStreamSubscriptionMode Mode,
        IResult? Error)
    {
        public static SubscriptionParseResult Failed(IResult error)
            => new(null, false, FeatureStreamSubscriptionMode.Delta, error);
    }

    private static async Task<SubscriptionParseResult> ParseSubscriptionFilterAsync(
        FeatureStreamDependencies deps,
        ILogger logger,
        HttpContext context)
    {
        var query = context.Request.Query;
        var serviceId = NullIfEmpty(query["serviceId"].ToString());
        var layersParam = NullIfEmpty(query["layers"].ToString());
        var legacyLayerIdsParam = NullIfEmpty(query["layerIds"].ToString());
        var bboxParam = NullIfEmpty(query["bbox"].ToString());
        var bboxCrsParam = NullIfEmpty(query["bboxCrs"].ToString()) ?? NullIfEmpty(query["bbox-crs"].ToString());
        var polygonParam = NullIfEmpty(query["polygon"].ToString()) ?? NullIfEmpty(query["intersects"].ToString());
        var filterParam = NullIfEmpty(query["filter"].ToString());
        var datetimeParam = NullIfEmpty(query["datetime"].ToString()) ?? NullIfEmpty(query["time"].ToString());

        StreamLayerSelection? selection = null;
        double[]? bbox = null;
        FilterExpression? attributeFilter = null;
        StreamTemporalFilter? temporalFilter = null;
        bool serviceIdIsExact = false;
        bool hasAnyFilter = serviceId is not null;

        var snapshot = await deps.RoutabilityGuard.RefreshAsync(
            deps.MetadataV2GraphProvider,
            context.RequestAborted).ConfigureAwait(false);
        MetadataV2Service? service = null;

        if (serviceId is not null)
        {
            serviceIdIsExact = snapshot.Index.ServicesById.TryGetValue(serviceId, out service);
            service ??= ResolveStreamService(snapshot, serviceId);
            if (service is null)
            {
                var msg = $"Service '{serviceId}' not found.";
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            serviceId = serviceIdIsExact ? service.Metadata.Id : service.Metadata.Name;
        }

        if (!string.IsNullOrWhiteSpace(polygonParam))
        {
            const string msg = "polygonIntersects stream filters are not supported by the active feature-change event source.";
            FeatureStreamLog.FilterValidationFailed(logger, msg);
            return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
        }

        // `layers` is the canonical parameter; `layerIds` is a legacy alias. Both
        // must be parsed, validated, and access-checked through the same helper.
        var layerSource = !string.IsNullOrWhiteSpace(layersParam) ? layersParam : legacyLayerIdsParam;
        bool hasExplicitLayerScope = !string.IsNullOrWhiteSpace(layerSource);
        if (!string.IsNullOrWhiteSpace(layerSource))
        {
            var (parsedLayers, layerError) = await ParseAndAuthorizeLayersAsync(
                new StreamLayerAuthorizationContext
                {
                    HttpContext = context,
                    Logger = logger,
                    Service = service,
                    Snapshot = snapshot
                },
                layerSource).ConfigureAwait(false);
            if (layerError is not null)
            {
                return SubscriptionParseResult.Failed(layerError);
            }

            selection = parsedLayers;
            hasAnyFilter = true;
        }

        if (service is not null && selection is null)
        {
            var (serviceLayers, accessError) = await ResolveAndAuthorizeServiceLayersAsync(
                new StreamLayerAuthorizationContext
                {
                    HttpContext = context,
                    Logger = logger,
                    Service = service,
                    Snapshot = snapshot
                }).ConfigureAwait(false);
            if (accessError is not null)
            {
                return SubscriptionParseResult.Failed(accessError);
            }

            selection = serviceLayers;
        }

        var layerIds = selection?.LayerIds;

        // Parse bbox (minX,minY,maxX,maxY).
        if (!string.IsNullOrWhiteSpace(bboxParam))
        {
            if (!IsSupportedBboxCrs(bboxCrsParam))
            {
                var msg = $"Unsupported bbox CRS '{bboxCrsParam}'. Feature streams currently accept bbox filters in EPSG:4326 only.";
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            var parts = bboxParam.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length != 4)
            {
                var msg = "Invalid bbox: expected 4 comma-separated values (minX,minY,maxX,maxY).";
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            bbox = new double[4];
            for (int i = 0; i < 4; i++)
            {
                if (!double.TryParse(parts[i], CultureInfo.InvariantCulture, out bbox[i]) || !double.IsFinite(bbox[i]))
                {
                    var msg = $"Invalid bbox value '{parts[i]}' at position {i}. Must be a finite number.";
                    FeatureStreamLog.FilterValidationFailed(logger, msg);
                    return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
                }
            }

            if (bbox[0] > bbox[2] || bbox[1] > bbox[3])
            {
                var msg = "Invalid bbox: minX must be <= maxX and minY must be <= maxY.";
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            if (bbox[0] < -180 || bbox[2] > 180 || bbox[1] < -90 || bbox[3] > 90)
            {
                const string msg = "Invalid bbox: EPSG:4326 longitude must be within [-180,180] and latitude within [-90,90].";
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            if (layerIds is null || layerIds.Length != 1)
            {
                const string msg = "bbox filters require exactly one layer specified via the layers or layerIds parameter.";
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            var bboxLayer = ResolveStreamLayer(snapshot, service, layerIds[0]);
            if (bboxLayer is null)
            {
                var msg = $"Layer {layerIds[0]} not found.";
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            var (projectedBbox, bboxError) = await TryProjectSubscriptionBboxAsync(
                deps,
                bbox,
                bboxLayer,
                context.RequestAborted).ConfigureAwait(false);
            if (bboxError is not null)
            {
                FeatureStreamLog.FilterValidationFailed(logger, bboxError);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, bboxError));
            }

            bbox = projectedBbox;
            hasAnyFilter = true;
        }

        // Parse attribute filter (CQL2-text).
        if (!string.IsNullOrWhiteSpace(filterParam))
        {
            if (layerIds is null || layerIds.Length != 1)
            {
                const string msg = "attribute filters require exactly one layer for streaming subscriptions.";
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            var filterLang = query["filter-lang"].ToString();
            if (!TryResolveFilterLanguage(filterLang, out var language, out var filterLangError))
            {
                FeatureStreamLog.FilterValidationFailed(logger, filterLangError);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, filterLangError));
            }

            var parseResult = deps.FilterExpressionService.Parse(language, filterParam);
            if (!parseResult.IsSuccess)
            {
                var msg = $"Invalid filter expression: {parseResult.ErrorMessage}";
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            if (parseResult.Expression is not null)
            {
                // Enforce streaming depth limit.
                if (InMemoryFilterEvaluator.ExceedsMaxDepth(parseResult.Expression))
                {
                    var msg = $"Filter expression exceeds maximum depth ({InMemoryFilterEvaluator.MaxStreamingDepth}) for streaming subscriptions.";
                    FeatureStreamLog.FilterValidationFailed(logger, msg);
                    return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
                }

                if (!InMemoryFilterEvaluator.TryValidateStreamingExpression(parseResult.Expression, out var validationError))
                {
                    var msg = validationError ?? UnsupportedFilterMessage;
                    FeatureStreamLog.FilterValidationFailed(logger, msg);
                    return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
                }

                var (filterLayer, filterLayerError) = await ResolveCallerVisibleStreamLayerAsync(
                    (context, snapshot, service), layerIds[0], context.RequestAborted).ConfigureAwait(false);
                if (filterLayer is null)
                {
                    FeatureStreamLog.FilterValidationFailed(logger, filterLayerError!);
                    return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, filterLayerError!));
                }

                if (!TryValidateAttributeFilterFields(parseResult.Expression, filterLayer, out var fieldError))
                {
                    FeatureStreamLog.FilterValidationFailed(logger, fieldError);
                    return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, fieldError));
                }

                attributeFilter = parseResult.Expression;
                hasAnyFilter = true;
            }
        }

        if (!string.IsNullOrWhiteSpace(datetimeParam))
        {
            if (layerIds is null || layerIds.Length != 1)
            {
                const string msg = "temporal filters require exactly one time-aware layer for streaming subscriptions.";
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            var (temporalLayer, temporalLayerError) = await ResolveCallerVisibleStreamLayerAsync(
                (context, snapshot, service), layerIds[0], context.RequestAborted).ConfigureAwait(false);
            if (temporalLayer is null)
            {
                FeatureStreamLog.FilterValidationFailed(logger, temporalLayerError!);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, temporalLayerError!));
            }

            if (!TemporalExtentHelpers.HasOptInTemporalFields(temporalLayer.Resource))
            {
                var msg = NotTimeAwareLayerMessage(layerIds[0]);
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            if (!TryBuildStreamTemporalFilter(datetimeParam, temporalLayer.Resource, out var parsedTemporalFilter, out var temporalError) ||
                parsedTemporalFilter is null)
            {
                var msg = temporalError ?? "Invalid datetime parameter.";
                FeatureStreamLog.FilterValidationFailed(logger, msg);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, msg));
            }

            temporalFilter = parsedTemporalFilter;
            hasAnyFilter = true;
        }

        if (!TryParseSubscriptionMode(NullIfEmpty(query["mode"].ToString()), out var mode, out var modeError))
        {
            FeatureStreamLog.FilterValidationFailed(logger, modeError!);
            return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, modeError!));
        }

        var subscriberSecurity = await ResolveSubscriberSecurityAsync(
            context, snapshot, service, selection, context.RequestAborted).ConfigureAwait(false);
        // 403, not 400: the request is well formed, but the subscriber's read policy forbids streaming the layer.
        if (subscriberSecurity.DescribeUnstreamableLayer(hasExplicitLayerScope ? layerIds : null) is { } unstreamableError)
        {
            FeatureStreamLog.FilterValidationFailed(logger, unstreamableError);
            return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateForbidden(context, unstreamableError));
        }

        if (!hasAnyFilter)
        {
            var unscopedSnapshotError = ValidateSnapshotScope(mode, null);
            if (unscopedSnapshotError is not null)
            {
                FeatureStreamLog.FilterValidationFailed(logger, unscopedSnapshotError);
                return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, unscopedSnapshotError));
            }

            // An unfiltered subscription still needs the live metadata guard. A null filter is
            // treated as an unconditional match by both replay and live fan-out, which would
            // otherwise allow events from retired/draft routes to remain deliverable.
            var unscopedFilter = new StreamSubscriptionFilter(routabilityGuard: deps.RoutabilityGuard, subscriberSecurity: subscriberSecurity);
            return new SubscriptionParseResult(unscopedFilter, false, mode, null);
        }

        var filter = new StreamSubscriptionFilter(
            serviceId: serviceId,
            serviceIdIsExact: serviceIdIsExact,
            resolvedServiceId: service?.Metadata.Id,
            hasExplicitLayerScope: hasExplicitLayerScope,
            layerIds: layerIds,
            bbox: bbox,
            attributeFilter: attributeFilter,
            temporalFilter: temporalFilter,
            routabilityGuard: deps.RoutabilityGuard,
            subscriberSecurity: subscriberSecurity)
        {
            PublicationIds = selection?.PublicationIds,
            MetadataAtSubscribe = snapshot,
        };

        if (DescribeMaskedFilterField(filter) is { } maskedFieldError)
        {
            FeatureStreamLog.FilterValidationFailed(logger, maskedFieldError);
            return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, maskedFieldError));
        }

        var snapshotScopeError = ValidateSnapshotScope(mode, filter);
        if (snapshotScopeError is not null)
        {
            FeatureStreamLog.FilterValidationFailed(logger, snapshotScopeError);
            return SubscriptionParseResult.Failed(StandardErrorHelpers.CreateBadRequest(context, snapshotScopeError));
        }

        return new SubscriptionParseResult(filter, true, mode, null);
    }

    // Backstop for a policy that changed after the filter was validated against the caller's view of the
    // layer, and for the system field names that validation always accepts. It names no field, so it
    // cannot reveal one the caller did not send.
    private static string? DescribeMaskedFilterField(StreamSubscriptionFilter filter)
        => filter.FindMaskedFilterField() is null
            ? null
            : UnsupportedFilterMessage;

    // Value filters are checked against the caller's view of the layer, so a field hidden from the caller
    // is refused at the same step and in the same words as a field the layer does not have, and a hidden
    // time field makes the layer read as not time-aware.
    private static async Task<(StreamLayerDescriptor? Layer, string? Error)> ResolveCallerVisibleStreamLayerAsync(
        (HttpContext Context, MetadataV2GraphSnapshot Snapshot, MetadataV2Service? Service) scope,
        int layerId,
        CancellationToken cancellationToken)
    {
        if (ResolveStreamLayer(scope.Snapshot, scope.Service, layerId) is not { } layer)
        {
            return (null, $"Layer {layerId} not found.");
        }

        var visible = await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
            scope.Context, layer.Resource, cancellationToken).ConfigureAwait(false);
        return visible is null
            ? (null, "Access to the requested stream layer is forbidden.")
            : (layer with { Resource = visible }, null);
    }

    private static string NotTimeAwareLayerMessage(int layerId)
        => $"Layer {layerId} is not time-aware; temporal stream filters require resource temporal metadata.";

    private static async Task<StreamSubscriberSecurity> ResolveSubscriberSecurityAsync(
        HttpContext context,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service? scopedService,
        StreamLayerSelection? selection,
        CancellationToken cancellationToken)
    {
        var security = await ResolveSubscriberReadPoliciesAsync(
            context, context.RequestServices, snapshot, scopedService, selection, cancellationToken).ConfigureAwait(false);

        // The policy sources read the caller from the ambient request (IHttpContextAccessor).
        // Capture the request's execution context so a refresh driven by the background tick
        // evaluates the same principal and tenant instead of an empty, unmasked identity.
        var executionContext = ExecutionContext.Capture();
        if (executionContext is null && context.Features.Get<LiveStreamPolicyRefreshFeature>() is not null)
        {
            throw new InvalidOperationException("Live-stream authorization requires the admitted request execution context.");
        }

        if (executionContext is not null)
        {
            var scopedServiceId = scopedService?.Metadata.Id;
            security.EnableRefresh(ct => RefreshSubscriberReadPoliciesAsync(
                context, executionContext, scopedServiceId, selection, ct));
        }

        if (context.Features.Get<LiveStreamPolicyRefreshFeature>() is { } livePolicy)
        {
            await BindEventDrivenRefreshAsync(new(context, security), livePolicy, cancellationToken).ConfigureAwait(false);
        }

        return security;
    }

    private static Task<StreamSubscriberSecurity> RefreshSubscriberReadPoliciesAsync(
        HttpContext context,
        ExecutionContext executionContext,
        string? scopedServiceId,
        StreamLayerSelection? selection,
        CancellationToken cancellationToken)
    {
        Task<StreamSubscriberSecurity>? refresh = null;
        ExecutionContext.Run(
            executionContext,
            _ => refresh = ResolveCurrentReadPoliciesAsync(context, scopedServiceId, selection, cancellationToken),
            null);
        return refresh!;
    }

    private static async Task<StreamSubscriberSecurity> ResolveCurrentReadPoliciesAsync(
        HttpContext context,
        string? scopedServiceId,
        StreamLayerSelection? selection,
        CancellationToken cancellationToken)
    {
        // A fresh scope reads the policy stores as a new REST request would, without sharing
        // scoped store instances with the streaming request that may be using them concurrently.
        await using var scope = context.RequestServices.CreateAsyncScope();
        var accessor = scope.ServiceProvider.GetService<IHttpContextAccessor>();
        if (accessor is not null && !ReferenceEquals(accessor.HttpContext, context))
        {
            // The streaming request has ended (or the ambient caller is not this subscriber).
            // Resolving now would evaluate no principal, which masks nothing: fail closed.
            throw new InvalidOperationException("The subscriber request context is no longer current.");
        }

        var provider = scope.ServiceProvider.GetRequiredService<IMetadataV2GraphProvider>();
        var snapshot = await provider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        MetadataV2Service? scopedService = null;
        if (scopedServiceId is not null &&
            !snapshot.Index.ServicesById.TryGetValue(scopedServiceId, out scopedService))
        {
            // The scoped service was removed. Routability already stops its events; leaving no
            // readable route keeps the subscriber closed without reporting it as a revocation.
            return new StreamSubscriberSecurity(
                snapshot.Graph.Services.Select(service => service.Metadata.Id).ToHashSet(StringComparer.Ordinal),
                new Dictionary<(string Service, int Layer), StreamLayerReadPolicy>(),
                new Dictionary<(string Service, int Layer), StreamLayerReadPolicy>());
        }

        return await ResolveSubscriberReadPoliciesAsync(
            context, scope.ServiceProvider, snapshot, scopedService, selection, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<StreamSubscriberSecurity> ResolveSubscriberReadPoliciesAsync(
        HttpContext context,
        IServiceProvider policyServices,
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service? scopedService,
        StreamLayerSelection? selection,
        CancellationToken cancellationToken)
    {
        var rowSource = policyServices.GetRequiredService<IRowLevelSecurityFilterSource>();
        var fieldSource = policyServices.GetRequiredService<IFieldMaskSource>();
        var filterService = policyServices.GetRequiredService<IFilterExpressionService>();
        var accessRefresh = AccessPolicyHelpers.CreateRefreshContext(context, policyServices);
        var exact = new Dictionary<(string Service, int Layer), StreamLayerReadPolicy>();
        var named = new Dictionary<(string Service, int Layer), StreamLayerReadPolicy>();
        var deniedNames = new HashSet<(string Service, int Layer)>();
        var deniedExact = new HashSet<(string Service, int Layer)>();
        var unstreamablePolicyLayers = new HashSet<int>();
        var policies = new Dictionary<string, StreamLayerReadPolicy>(StringComparer.Ordinal);
        foreach (var service in snapshot.Graph.Services)
        {
            foreach (var layer in ResolveServiceStreamLayers(snapshot, service)
                .Where(l => IsFeatureStreamLayer(l.Resource.Type) && (selection is null || selection.LayerIds.Contains(l.LayerId))))
            {

                var nameKey = (service.Metadata.Name.ToUpperInvariant(), layer.LayerId);
                if (!await IsAccessibleStreamLayerAsync(
                        accessRefresh, (context, service, layer), cancellationToken).ConfigureAwait(false))
                {
                    // Ambiguous display-name routes must not alias an inaccessible tenant.
                    deniedNames.Add(nameKey);
                    deniedExact.Add((service.Metadata.Id, layer.LayerId));
                    continue;
                }

                if (scopedService is not null && service.Metadata.Id != scopedService.Metadata.Id)
                {
                    continue;
                }

                if (!policies.TryGetValue(layer.Resource.Metadata.Id, out var policy))
                {
                    var targets = ResolveSubscribedTargets(snapshot, layer.Resource, selection);
                    if (targets.Length == 0)
                    {
                        continue;
                    }

                    var resolution = await ResolveSingleLayerPolicyAsync(
                        targets,
                        (rowSource, fieldSource, filterService),
                        cancellationToken).ConfigureAwait(false);
                    if (resolution.Policy is null)
                    {
                        deniedNames.Add(nameKey);
                        deniedExact.Add((service.Metadata.Id, layer.LayerId));
                        if (resolution.Unstreamable)
                        {
                            unstreamablePolicyLayers.Add(layer.LayerId);
                        }

                        continue;
                    }

                    policy = resolution.Policy;
                    policies.Add(layer.Resource.Metadata.Id, policy);
                }

                exact[(service.Metadata.Id, layer.LayerId)] = policy;
                named[nameKey] = policy;
            }
        }

        foreach (var key in deniedNames)
        {
            named.Remove(key);
        }

        return new StreamSubscriberSecurity(
            snapshot.Graph.Services.Select(service => service.Metadata.Id).ToHashSet(StringComparer.Ordinal),
            exact,
            named,
            deniedExact)
        {
            UnstreamablePolicyLayers = unstreamablePolicyLayers,
        };
    }

    // An administrator's stream of every layer reads the datasets themselves. Any other subscription reads the layers it
    // was opened for, whichever service a change was made through.
    private static LayerReadSecurityTarget[] ResolveSubscribedTargets(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource,
        StreamLayerSelection? selection)
        => selection is null
            ? [new LayerReadSecurityTarget(resource)]
            : [.. snapshot.Index.PublicationsByResource[resource.Metadata.Id]
                .Where(publication => selection.PublicationIds.Contains(publication.Metadata.Id) && snapshot.IsRoutable(publication))
                .Select(publication => LayerReadSecurityTarget.ForLayer(snapshot, resource, publication))];

    private static bool IsFeatureStreamLayer(MetadataV2ObjectType type)
        // Raster and other non-feature publications may reuse a numeric layer ID.
        // They cannot supply feature events and must not contribute read policies.
        => type is MetadataV2ObjectType.FeatureDataset or MetadataV2ObjectType.Table;

    private static async Task<bool> IsAccessibleStreamLayerAsync(
        AccessPolicyHelpers.ResourceAccessRefreshContext accessRefresh,
        (HttpContext Context, MetadataV2Service Service, StreamLayerDescriptor Layer) target,
        CancellationToken cancellationToken)
        => await AccessPolicyHelpers.IsResourceAccessibleWithScopeAsync(
               accessRefresh, (target.Layer.Resource, target.Service), cancellationToken).ConfigureAwait(false) &&
           TenantScopeHelpers.IsTenantVisible(
               target.Context, target.Layer.Publication!, target.Layer.Resource, target.Service);

    private static async Task<(StreamLayerReadPolicy? Policy, bool Unstreamable)> ResolveSingleLayerPolicyAsync(
        LayerReadSecurityTarget[] targets,
        (IRowLevelSecurityFilterSource RowSource, IFieldMaskSource FieldSource, IFilterExpressionService FilterService) sources,
        CancellationToken cancellationToken)
    {
        var resource = targets[0].Resource;
        var predicates = (await sources.RowSource.ResolveExpressionsAsync(resource, cancellationToken).ConfigureAwait(false)).ToList();
        if (!PermanentFilterAccepted(targets, sources.FilterService, predicates) ||
            predicates.Any(static predicate => !InMemoryFilterEvaluator.TryValidateStreamingExpression(predicate, out _)))
        {
            return (null, true);
        }

        ImmutableArray<string> masked;
        try
        {
            masked = await sources.FieldSource.ResolveAsync(resource, cancellationToken).ConfigureAwait(false);
        }
        catch (ResourceAccessDeniedException)
        {
            return (null, false);
        }

        var unavailable = new HashSet<string>(masked, StringComparer.OrdinalIgnoreCase);
        unavailable.UnionWith(resource.HiddenSchemaFieldNames());
        return (new StreamLayerReadPolicy(predicates, unavailable), false);
    }

    private static bool TryResolveFilterLanguage(string? filterLang, out FilterLanguage language, out string error)
    {
        language = FilterLanguage.Cql2Text;
        error = string.Empty;

        if (string.IsNullOrWhiteSpace(filterLang) ||
            filterLang.Equals("cql2-text", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (filterLang.Equals("cql2-json", StringComparison.OrdinalIgnoreCase))
        {
            language = FilterLanguage.Cql2Json;
            return true;
        }

        error = $"Unsupported filter language '{filterLang}'.";
        return false;
    }

    private static IResult? RequireProEdition(
        FeatureStreamDependencies deps,
        HttpContext context,
        ILogger logger)
    {
        return LicenseGate.RequireEntitlement(
            context,
            "streaming.feature-subscriptions",
            "Feature streaming",
            logger);
    }

    private static IResult? RequireAdminForUnfilteredStream(HttpContext context)
    {
        if (IsAdmin(context.User))
        {
            return null;
        }

        return context.User.Identity?.IsAuthenticated == true
            ? StandardErrorHelpers.CreateForbidden(
                context,
                "Unfiltered all-layer feature streams require admin access. Subscribe to an explicit service/layer scope.")
            : StandardErrorHelpers.CreateUnauthorized(
                context,
                "Authentication is required to open an unfiltered feature stream.");
    }

    private static bool IsAdmin(ClaimsPrincipal user)
        => user.Identity?.IsAuthenticated == true && user.IsInRole("admin");

    private static bool TryBuildStreamTemporalFilter(
        string? datetime,
        MetadataV2Object resource,
        out StreamTemporalFilter? temporalFilter,
        out string? errorMessage)
    {
        temporalFilter = null;

        if (!OgcTemporalFilterParser.TryParseRange(datetime, out var start, out var end, out errorMessage))
        {
            return false;
        }

        if (start is null && end is null)
        {
            return true;
        }

        if (!TemporalExtentHelpers.TryResolveOptInTemporalFieldsV2(resource, out var fields))
        {
            errorMessage = "No temporal field is available for filtering.";
            return false;
        }

        temporalFilter = new StreamTemporalFilter(
            fields.StartFieldName,
            fields.EndFieldName,
            start,
            end);
        return true;
    }

    private sealed class StreamLayerAuthorizationContext
    {
        public required HttpContext HttpContext { get; init; }
        public required ILogger Logger { get; init; }
        public required MetadataV2GraphSnapshot Snapshot { get; init; }
        public MetadataV2Service? Service { get; init; }
    }

    private static async Task<(StreamLayerSelection? Layers, IResult? Error)> ParseAndAuthorizeLayersAsync(
        StreamLayerAuthorizationContext authContext,
        string layersValue)
    {
        var (ids, parseError) = ParseRequestedLayerIds(authContext, layersValue);
        if (parseError is not null)
        {
            return (null, parseError);
        }

        var layers = new List<StreamLayerDescriptor>(ids!.Count);
        foreach (var id in ids)
        {
            var (layer, authService, lookupError) = await ResolveAuthorizedLayerTargetAsync(authContext, id).ConfigureAwait(false);
            if (lookupError is not null)
            {
                return (null, lookupError);
            }

            var accessError = await RequireStreamLayerAccessAsync(
                authContext.HttpContext,
                layer!.Resource,
                authService).ConfigureAwait(false);
            if (accessError is not null)
            {
                return (null, accessError);
            }

            layers.Add(layer);
        }

        return (StreamLayerSelection.Of(layers), null);
    }

    private static (List<int>? Ids, IResult? Error) ParseRequestedLayerIds(
        StreamLayerAuthorizationContext authContext,
        string layersValue)
    {
        var ids = new List<int>();
        foreach (var part in layersValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!int.TryParse(part, CultureInfo.InvariantCulture, out var id))
            {
                var msg = $"Invalid layer ID '{part}'. Must be an integer.";
                FeatureStreamLog.FilterValidationFailed(authContext.Logger, msg);
                return (null, StandardErrorHelpers.CreateBadRequest(authContext.HttpContext, msg));
            }

            ids.Add(id);
        }

        if (ids.Count == 0)
        {
            const string msg = "Invalid layer filter: layers/layerIds must specify at least one layer ID.";
            FeatureStreamLog.FilterValidationFailed(authContext.Logger, msg);
            return (null, StandardErrorHelpers.CreateBadRequest(authContext.HttpContext, msg));
        }

        return (ids, null);
    }

    private static async Task<(StreamLayerDescriptor? Layer, MetadataV2Service? AuthService, IResult? Error)> ResolveAuthorizedLayerTargetAsync(
        StreamLayerAuthorizationContext authContext,
        int id)
    {
        var service = authContext.Service;
        var (layer, notNamed) = await ChooseStreamLayerAsync(
            authContext.HttpContext, (authContext.Snapshot, service), id, authContext.HttpContext.RequestAborted).ConfigureAwait(false);
        var refusal = layer is null
            ? service is null ? $"Layer {id} not found." : $"Layer {id} is not part of service '{service.Metadata.Name}'."
            : notNamed;
        if (refusal is not null)
        {
            FeatureStreamLog.FilterValidationFailed(authContext.Logger, refusal);
            return (null, null, StandardErrorHelpers.CreateBadRequest(authContext.HttpContext, refusal));
        }

        return (layer, service ?? layer!.Service, null);
    }

    private static async Task<(StreamLayerSelection? Layers, IResult? Error)> ResolveAndAuthorizeServiceLayersAsync(
        StreamLayerAuthorizationContext authContext)
    {
        var service = authContext.Service!;
        var layers = ResolveServiceStreamLayers(authContext.Snapshot, service).ToArray();
        if (layers.Length == 0)
        {
            var msg = $"Service '{service.Metadata.Name}' has no routable layers.";
            FeatureStreamLog.FilterValidationFailed(authContext.Logger, msg);
            return (null, StandardErrorHelpers.CreateBadRequest(authContext.HttpContext, msg));
        }

        foreach (var layer in layers)
        {
            var accessError = await RequireStreamLayerAccessAsync(
                authContext.HttpContext,
                layer.Resource,
                service).ConfigureAwait(false);
            if (accessError is not null)
            {
                return (null, accessError);
            }
        }

        return (StreamLayerSelection.Of(layers), null);
    }

    private static async Task<IResult?> RequireStreamLayerAccessAsync(
        HttpContext context,
        MetadataV2Object resource,
        MetadataV2Service? service)
    {
        var denied = await AccessPolicyHelpers.RequireResourceAccessAsync(
            context,
            resource,
            AuthorizationOperation.Query,
            service,
            context.RequestAborted).ConfigureAwait(false);
        if (denied is not null)
        {
            return denied;
        }

        return await CallerVisibleSchema.HideMaskedFieldsUnlessRefusedAsync(
            context,
            resource,
            context.RequestAborted).ConfigureAwait(false) is null
            ? StandardErrorHelpers.CreateForbidden(context, "Access to the requested stream layer is forbidden.")
            : null;
    }

    internal static MetadataV2Service? ResolveStreamService(
        MetadataV2GraphSnapshot snapshot,
        string serviceId)
    {
        if (snapshot.Index.ServicesById.TryGetValue(serviceId, out var byId))
        {
            return byId;
        }

        if (snapshot.Index.ServicesByName.TryGetValue(serviceId, out var byName))
        {
            return byName;
        }

        return snapshot.Graph.Services.FirstOrDefault(candidate =>
            string.Equals(candidate.Metadata.Id, serviceId, StringComparison.Ordinal) ||
            string.Equals(candidate.Metadata.Name, serviceId, StringComparison.OrdinalIgnoreCase));
    }

    // A client numbers the layers of a service as the service does. The number can also be the storage layer number of
    // another dataset, which counts only when the service has no layer with that number.
    internal static StreamLayerDescriptor? ResolveRequestedStreamLayer(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service? service,
        int layerId)
        => (service is null
                ? null
                : ResolveServiceStreamLayers(snapshot, service)
                    .Where(layer => layer.PublicLayerId == layerId)
                    .OrderByDescending(static layer => layer.Publication!.IsPrimary)
                    .FirstOrDefault())
            ?? ResolveStreamLayer(snapshot, service, layerId);

    internal static StreamLayerDescriptor? ResolveStreamLayer(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service? service,
        int layerId)
    {
        var layers = service is null
            ? ResolveAllStreamLayers(snapshot)
            : ResolveServiceStreamLayers(snapshot, service);

        foreach (var layer in layers
            .Where(layer => layer.LayerId == layerId || layer.PublicLayerId == layerId)
            .OrderByDescending(layer => layer.LayerId == layerId)
            .ThenByDescending(layer => layer.PublicLayerId == layerId)
            .ThenByDescending(layer => layer.Publication?.IsPrimary ?? false)
            .ThenBy(layer => layer.Service?.Metadata.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase))
        {
            return layer;
        }

        return null;
    }

    // Only a layer number within a named service says which layer is meant. A storage layer number is shared by every layer
    // of its dataset. When those show different rows it means the primary one.
    internal static async Task<(StreamLayerDescriptor? Layer, string? NotNamed)> ChooseStreamLayerAsync(
        HttpContext context,
        (MetadataV2GraphSnapshot Snapshot, MetadataV2Service? Service) scope,
        int layerId,
        CancellationToken cancellationToken)
    {
        var (snapshot, service) = scope;
        var layer = ResolveRequestedStreamLayer(snapshot, service, layerId);
        if (layer?.Publication is null || (service is not null && layer.PublicLayerId == layerId))
        {
            return (layer, null);
        }

        MetadataV2Layer[] numbered =
        [
            .. snapshot.Index.PublicationsByResource[layer.Resource.Metadata.Id]
                .Where(candidate => service is null || candidate.ServiceId == service.Metadata.Id),
        ];
        var number = SharedLayerName.SharedBy(snapshot, numbered);
        var meant = number.MeantAmong(numbered.Where(snapshot.IsRoutable));
        if (meant.Count == 0)
        {
            return (null, null);
        }

        var readable = await LayerValidationHelpers.FindReadableLayersAsync(context, snapshot, meant, cancellationToken).ConfigureAwait(false);
        if (number.IsUndecidedFor(readable))
        {
            return (layer, service is null
                ? $"Layer {layerId} is published as layers with different filters. Name a service and one of its layer numbers."
                : $"Layer {layerId} is published as layers with different filters. Use the number of one layer of service '{service.Metadata.Name}'.");
        }

        var chosen = readable.Count > 0 ? readable : meant;
        return chosen.Contains(layer.Publication)
            ? (layer, null)
            : (CreateStreamLayer(snapshot, chosen[0], snapshot.Index.ServicesById.GetValueOrDefault(chosen[0].ServiceId)), null);
    }

    // Resolve once per metadata refresh. Storage ids take precedence over public aliases, with
    // the same primary-publication and service-name ordering as ResolveStreamLayer.
    internal static Dictionary<int, string> ResolveStreamLayerServiceIds(MetadataV2GraphSnapshot snapshot)
    {
        var layers = ResolveAllStreamLayers(snapshot)
            .OrderByDescending(layer => layer.Publication?.IsPrimary ?? false)
            .ThenBy(layer => layer.Service?.Metadata.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var serviceIds = new Dictionary<int, string>();
        foreach (var layer in layers)
        {
            serviceIds.TryAdd(layer.LayerId, layer.Service?.Metadata.Id ?? string.Empty);
        }

        foreach (var layer in layers)
        {
            if (layer.PublicLayerId.HasValue)
            {
                serviceIds.TryAdd(layer.PublicLayerId.Value, layer.Service?.Metadata.Id ?? string.Empty);
            }
        }

        return serviceIds;
    }

    private static IEnumerable<StreamLayerDescriptor> ResolveServiceStreamLayers(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Service service)
        => snapshot.Index.PublicationsByService[service.Metadata.Id]
            .Where(snapshot.IsRoutable)
            .Select(publication => CreateStreamLayer(snapshot, publication, service))
            .OfType<StreamLayerDescriptor>();

    private static IEnumerable<StreamLayerDescriptor> ResolveAllStreamLayers(MetadataV2GraphSnapshot snapshot)
    {
        foreach (var binding in snapshot.Index.StorageBindingsByStorageLayerId.Values)
        {
            if (!binding.StorageLayerId.HasValue ||
                !snapshot.Index.ResourcesByStorageLayerId.TryGetValue(binding.StorageLayerId.Value, out var resource) ||
                !snapshot.IsRoutable(binding, resource))
            {
                continue;
            }

            var publication = ResolvePrimaryStreamPublication(snapshot, resource);
            if (publication is null && snapshot.Index.PublicationsByResource[resource.Metadata.Id].Any())
            {
                continue;
            }

            var service = publication is not null &&
                snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var resolvedService)
                    ? resolvedService
                    : null;

            yield return new StreamLayerDescriptor(
                resource,
                service,
                publication,
                binding.StorageLayerId.Value,
                publication?.LayerIndex);
        }
    }

    private static StreamLayerDescriptor? CreateStreamLayer(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Layer publication,
        MetadataV2Service? service)
    {
        var resource = snapshot.ResolveResource(publication);
        if (!snapshot.IsRoutable(publication))
        {
            return null;
        }

        var storageLayerId = snapshot.ResolveStorageLayerId(publication)
            ?? snapshot.ResolveStorageLayerId(resource!)
            ?? publication.LayerIndex;
        if (!storageLayerId.HasValue)
        {
            return null;
        }

        return new StreamLayerDescriptor(
            resource!,
            service,
            publication,
            storageLayerId.Value,
            publication.LayerIndex);
    }

    private static MetadataV2Layer? ResolvePrimaryStreamPublication(
        MetadataV2GraphSnapshot snapshot,
        MetadataV2Object resource)
        => snapshot.Index.PublicationsByResource[resource.Metadata.Id]
            .Where(snapshot.IsRoutable)
            .OrderByDescending(static publication => publication.IsPrimary)
            .ThenBy(publication =>
                snapshot.Index.ServicesById.TryGetValue(publication.ServiceId, out var service)
                    ? service.Metadata.Name
                    : publication.ServiceId,
                StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();

    internal sealed record StreamLayerDescriptor(
        MetadataV2Object Resource,
        MetadataV2Service? Service,
        MetadataV2Layer? Publication,
        int LayerId,
        int? PublicLayerId);

    // The storage layers a subscription covers, and the published layers it was opened for. A dataset published several
    // times has one storage layer, so the storage layer alone does not say which filter applies.
    internal sealed record StreamLayerSelection(int[] LayerIds, string[] PublicationIds)
    {
        public static StreamLayerSelection Of(IReadOnlyCollection<StreamLayerDescriptor> layers)
            => new(
                [.. layers.Select(static layer => layer.LayerId).Distinct()],
                [.. layers.Select(static layer => layer.Publication?.Metadata.Id).OfType<string>().Distinct(StringComparer.Ordinal)]);
    }

    private static bool IsSupportedBboxCrs(string? bboxCrs)
    {
        if (string.IsNullOrWhiteSpace(bboxCrs))
        {
            return true;
        }

        return bboxCrs.Equals("EPSG:4326", StringComparison.OrdinalIgnoreCase) ||
               bboxCrs.Equals("4326", StringComparison.OrdinalIgnoreCase) ||
               bboxCrs.Equals("http://www.opengis.net/def/crs/EPSG/0/4326", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryValidateAttributeFilterFields(
        FilterExpression expression,
        StreamLayerDescriptor layer,
        out string error)
    {
        var schema = FilterFieldSchema.From(layer.Resource.WithoutHiddenSchemaFields());

        var unknownProperty = EnumeratePropertyReferences(expression)
            .FirstOrDefault(property => !schema.TryGetFieldType(property.PropertyName, out _));
        if (unknownProperty is not null)
        {
            error = $"Unknown field '{unknownProperty.PropertyName}' in streaming filter for layer {layer.LayerId}.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    private static IEnumerable<PropertyReference> EnumeratePropertyReferences(FilterExpression expression)
    {
        switch (expression)
        {
            case PropertyReference property:
                yield return property;
                break;
            case BinaryExpression binary:
                foreach (var property in EnumeratePropertyReferences(binary.Left))
                {
                    yield return property;
                }

                foreach (var property in EnumeratePropertyReferences(binary.Right))
                {
                    yield return property;
                }

                break;
            case UnaryExpression unary:
                foreach (var property in EnumeratePropertyReferences(unary.Operand))
                {
                    yield return property;
                }

                break;
            case ValueList valueList:
                foreach (var value in valueList.Values)
                {
                    foreach (var property in EnumeratePropertyReferences(value))
                    {
                        yield return property;
                    }
                }

                break;
        }
    }

    private static async Task<(double[] Bbox, string? Error)> TryProjectSubscriptionBboxAsync(
        FeatureStreamDependencies deps,
        double[] bbox,
        StreamLayerDescriptor layer,
        CancellationToken cancellationToken)
    {
        if (layer.Resource.ReadGeometryType() is MetadataV2GeometryType.None)
        {
            return (bbox, $"bbox filters are not supported for non-spatial layer {layer.LayerId}.");
        }

        var layerSrid = layer.Resource.ReadSrid();
        if (!layerSrid.HasValue || layerSrid.Value <= 0)
        {
            return (bbox, $"Layer {layer.LayerId} does not define a valid spatial reference.");
        }

        if (layerSrid.Value == SubscriptionBboxSrid)
        {
            return (bbox, null);
        }

        try
        {
            var projectedWkb = await deps.GeometryOperationService.ProjectAsync(
                SpatialFilterHelpers.CreateEnvelopeWkb(bbox[0], bbox[1], bbox[2], bbox[3]),
                SubscriptionBboxSrid,
                layerSrid.Value,
                cancellationToken).ConfigureAwait(false);

            var geometry = WkbReaderCache.Get().Read(projectedWkb);
            if (geometry is null || geometry.IsEmpty)
            {
                return (bbox, $"Unable to project bbox to layer {layer.LayerId} spatial reference.");
            }

            return BuildProjectedBbox(geometry, layer.LayerId);
        }
        catch (ArgumentException)
        {
            return (bbox, $"Invalid bbox projection for layer {layer.LayerId}.");
        }
        catch (NotSupportedException)
        {
            return (bbox, $"bbox filters do not support projecting layer {layer.LayerId} to SRID {layerSrid.Value}.");
        }
        catch (InvalidOperationException)
        {
            return (bbox, $"bbox filters could not be projected for layer {layer.LayerId}.");
        }
    }
}
