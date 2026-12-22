// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Abstractions;

// Settles the target of an import whose server stopped before its own cleanup ran. Every import holds its
// target's session lock in the target database until it has committed, so holding that lock is what proves
// no import session, however delayed, can still change the data.
public interface IInterruptedImportCleanup
{
    // Null while an import session still holds the target: the job is alive there and is not reported.
    Task<IInterruptedImportTarget?> TryHoldTargetAsync(ImportProgress interruptedJob, CancellationToken cancellationToken);
}

// Held until disposed, so no import can start on the target while the stopped job is reported.
public interface IInterruptedImportTarget : IAsyncDisposable
{
    // True when the stopped job's replace, create or staged append committed before its server stopped.
    bool DataCommitted { get; }

    Task DiscardStagingAsync(CancellationToken cancellationToken);
}
