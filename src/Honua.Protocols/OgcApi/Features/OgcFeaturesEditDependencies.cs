// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Query;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Infrastructure.Models;
using Microsoft.Extensions.DependencyInjection;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed record OgcFeaturesEditDependencies
{
    public OgcFeaturesEditDependencies(
        IFeatureReader featureReader,
        IFeatureWriter featureWriter,
        ICrsRegistry crsRegistry,
        OgcFeaturesGeometryServices geometryServices,
        IEditParameterAdapter<OgcFeaturesEditRequest> editParameterAdapter,
        IEditProcessor editProcessor,
        IQueryProcessor queryProcessor,
        IETagService etagService,
        FeatureMutationValidator mutationValidator,
        FeatureMutationEventService mutationEventService)
    {
        FeatureReader = featureReader ?? throw new ArgumentNullException(nameof(featureReader));
        FeatureWriter = featureWriter ?? throw new ArgumentNullException(nameof(featureWriter));
        CrsRegistry = crsRegistry ?? throw new ArgumentNullException(nameof(crsRegistry));
        GeometryServices = geometryServices ?? throw new ArgumentNullException(nameof(geometryServices));
        EditParameterAdapter = editParameterAdapter ?? throw new ArgumentNullException(nameof(editParameterAdapter));
        EditProcessor = editProcessor ?? throw new ArgumentNullException(nameof(editProcessor));
        QueryProcessor = queryProcessor ?? throw new ArgumentNullException(nameof(queryProcessor));
        ETagService = etagService ?? throw new ArgumentNullException(nameof(etagService));
        MutationValidator = mutationValidator ?? throw new ArgumentNullException(nameof(mutationValidator));
        MutationEventService = mutationEventService ?? throw new ArgumentNullException(nameof(mutationEventService));
    }

    internal async Task<(int LayerId, MetadataV2GraphSnapshot Snapshot, OgcFeaturesEditDependencies Dependencies, IResult? Error)> BindAsync(
        HttpContext context, LayerValidationHelpers.MetadataV2ValidationResult validation, CancellationToken cancellationToken)
    {
        var snapshot = validation.Snapshot ?? await context.RequestServices.GetRequiredService<IMetadataV2GraphProvider>()
            .GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var publication = validation.Publication!;
        if (snapshot.ResolveStorageLayerId(publication, validation.Resource!) is not { } layerId)
        {
            return (0, snapshot, this, StandardErrorHelpers.CreateNotFound(context, "The collection has no storage binding."));
        }
        if (ManagedWriteStorage.SourceTableOf(snapshot, publication) is null)
        {
            return (layerId, snapshot, this, null);
        }
        var store = await new PublicationEditTarget(snapshot, validation.Service, publication)
            .ResolveSourceAsync(context, cancellationToken).ConfigureAwait(false);
        return store is null ? (layerId, snapshot, this, PublicationEditStore.Refusal(context))
            : (layerId, snapshot, this with
            {
                FeatureReader = store.Reader,
                FeatureWriter = store.Writer,
                MutationEventService = MutationEventService.ForWriter(store.Writer)
            }, null);
    }

    public IFeatureReader FeatureReader { get; init; }
    public IFeatureWriter FeatureWriter { get; init; }
    public ICrsRegistry CrsRegistry { get; }
    public OgcFeaturesGeometryServices GeometryServices { get; }
    public IEditParameterAdapter<OgcFeaturesEditRequest> EditParameterAdapter { get; }
    public IEditProcessor EditProcessor { get; }
    public IQueryProcessor QueryProcessor { get; }
    public IETagService ETagService { get; }
    public FeatureMutationValidator MutationValidator { get; }
    public FeatureMutationEventService MutationEventService { get; init; }
}
