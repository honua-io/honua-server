// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Plugins.Abstractions;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;

namespace Honua.Protocols.GeoServices.FeatureServer;

internal sealed record FeatureServerEditsDependencies
{
    public FeatureServerEditsDependencies(
        IResourceValidator resourceValidator,
        IFeatureWriter featureWriter,
        IFeatureReader featureReader,
        IFeatureServerGeometryServices geometryServices,
        IEditParameterAdapter<GeoServicesEditRequest> editParameterAdapter,
        IEditProcessor editProcessor,
        FeatureMutationValidator mutationValidator,
        IFilterExpressionService filterExpressionService,
        IHttpContextAccessor httpContextAccessor,
        FeatureMutationEventService mutationEventService,
        IPluginEditPipeline pluginPipeline,
        IApplyEditsIdempotencyStore idempotencyStore,
        IFeatureEditGuard editGuard,
        IFeatureLockService featureLocks)
    {
        ResourceValidator = resourceValidator ?? throw new ArgumentNullException(nameof(resourceValidator));
        FeatureWriter = featureWriter ?? throw new ArgumentNullException(nameof(featureWriter));
        FeatureReader = featureReader ?? throw new ArgumentNullException(nameof(featureReader));
        GeometryServices = geometryServices ?? throw new ArgumentNullException(nameof(geometryServices));
        EditParameterAdapter = editParameterAdapter ?? throw new ArgumentNullException(nameof(editParameterAdapter));
        EditProcessor = editProcessor ?? throw new ArgumentNullException(nameof(editProcessor));
        MutationValidator = mutationValidator ?? throw new ArgumentNullException(nameof(mutationValidator));
        FilterExpressionService = filterExpressionService ?? throw new ArgumentNullException(nameof(filterExpressionService));
        HttpContextAccessor = httpContextAccessor ?? throw new ArgumentNullException(nameof(httpContextAccessor));
        MutationEventService = mutationEventService ?? throw new ArgumentNullException(nameof(mutationEventService));
        PluginPipeline = pluginPipeline ?? throw new ArgumentNullException(nameof(pluginPipeline));
        IdempotencyStore = idempotencyStore ?? throw new ArgumentNullException(nameof(idempotencyStore));
        EditGuard = editGuard ?? throw new ArgumentNullException(nameof(editGuard));
        FeatureLocks = featureLocks ?? throw new ArgumentNullException(nameof(featureLocks));
    }

    public IResourceValidator ResourceValidator { get; }
    public IFeatureWriter FeatureWriter { get; init; }
    public IFeatureReader FeatureReader { get; init; }
    public IFeatureServerGeometryServices GeometryServices { get; }
    public IEditParameterAdapter<GeoServicesEditRequest> EditParameterAdapter { get; }
    public IEditProcessor EditProcessor { get; }
    public FeatureMutationValidator MutationValidator { get; }
    public IFilterExpressionService FilterExpressionService { get; }
    public IHttpContextAccessor HttpContextAccessor { get; }
    public FeatureMutationEventService MutationEventService { get; init; }
    public IPluginEditPipeline PluginPipeline { get; }
    public IApplyEditsIdempotencyStore IdempotencyStore { get; }

    public IFeatureEditGuard EditGuard { get; }

    public IFeatureLockService FeatureLocks { get; }
}
