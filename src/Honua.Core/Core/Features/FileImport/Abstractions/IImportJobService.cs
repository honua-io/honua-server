// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Abstractions;

public interface IImportJobService
{
    Task<string> QueueImportAsync(ImportRequest request, long fileSize, CancellationToken cancellationToken = default);

    Task<ImportProgress?> GetProgressAsync(string jobId, CancellationToken cancellationToken = default);

    Task<bool> CancelJobAsync(string jobId, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<ImportProgress>> GetActiveJobsAsync(CancellationToken cancellationToken = default);
}
