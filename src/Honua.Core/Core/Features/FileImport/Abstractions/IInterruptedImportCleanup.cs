// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Abstractions;

// Removes what an import left behind when the server running it stopped before its own cleanup ran.
public interface IInterruptedImportCleanup
{
    Task DiscardStagingAsync(ImportProgress interruptedJob, CancellationToken cancellationToken);
}
