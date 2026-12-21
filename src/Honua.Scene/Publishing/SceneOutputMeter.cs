// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;

namespace Honua.Infrastructure.Scene;

// Accumulates the projected output of features as they are collected and refuses the job once the
// projection passes its output budget, before any tile buffer is allocated.
internal sealed class SceneOutputMeter(SceneJobLease job, SceneTileLayout layout)
{
    private long _projectedBytes;

    public void Add(SceneFeature feature)
    {
        _projectedBytes = checked(_projectedBytes + SceneOutputProjection.FeatureBytes(feature, layout));
        job.EnsureOutputFits(new SceneOutputSize(_projectedBytes, Objects: 0));
    }
}
