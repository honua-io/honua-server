// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Query;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Features;

internal sealed record OgcFeaturesTransactionDependencies
{
    public OgcFeaturesTransactionDependencies(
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

    public IFeatureReader FeatureReader { get; init; }
    public IFeatureWriter FeatureWriter { get; init; }
    public ICrsRegistry CrsRegistry { get; }
    public OgcFeaturesGeometryServices GeometryServices { get; }
    public IEditParameterAdapter<OgcFeaturesEditRequest> EditParameterAdapter { get; }
    public IEditProcessor EditProcessor { get; }
    public IQueryProcessor QueryProcessor { get; }
    public IETagService ETagService { get; }
    public FeatureMutationValidator MutationValidator { get; }
    public FeatureMutationEventService MutationEventService { get; }
}
