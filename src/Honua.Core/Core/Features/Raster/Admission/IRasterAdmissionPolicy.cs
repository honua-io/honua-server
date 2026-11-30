// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.Admission;

public interface IRasterAdmissionPolicy
{
    RasterAdmissionOptions CurrentOptions { get; }

    RasterAdmissionDecision Estimate(RasterWorkEstimate estimate);

    RasterAdmissionDecision Admit(RasterWorkEstimate estimate);
}
