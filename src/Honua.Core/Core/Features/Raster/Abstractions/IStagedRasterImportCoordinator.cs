// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Domain;

namespace Honua.Core.Features.Raster.Abstractions;

public interface IStagedRasterImportCoordinator
{
    Task<StagedRasterImportJobStatus> SubmitAsync(
        StagedRasterImportSubmitRequest request,
        CancellationToken cancellationToken = default);

    Task<StagedRasterImportJobStatus?> GetStatusAsync(
        StagedRasterImportStatusQuery query,
        CancellationToken cancellationToken = default);

    Task<StagedRasterImportJobStatus?> CancelAsync(
        StagedRasterImportCancelRequest request,
        CancellationToken cancellationToken = default);
}
