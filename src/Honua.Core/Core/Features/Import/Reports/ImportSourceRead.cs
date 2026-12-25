// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.Import.Domain;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Core.Features.Import.Reports;

// A background import fetches its source before the import service sees the request. A failure in that step gets
// the same saved report as a failure inside the import.
public sealed record ImportSourceRead(IServiceProvider Services, ImportRequest Request)
{
    public async Task<T> RunAsync<T>(Func<Task<T>> read)
    {
        ArgumentNullException.ThrowIfNull(read);
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            await ReportFailureAsync(BackgroundImportFailure.From(exception)).ConfigureAwait(false);
            throw;
        }
    }

    public Task ReportFailureAsync(BackgroundImportFailure failure)
        => Services.GetService<IFileImportService>() is ReportingFileImportService reports
            ? reports.RecordUnreadSourceAsync(Request, failure)
            : Task.CompletedTask;
}
