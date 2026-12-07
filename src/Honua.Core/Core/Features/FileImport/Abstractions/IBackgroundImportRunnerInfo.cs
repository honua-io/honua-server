// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.FileImport.Abstractions;

public interface IBackgroundImportRunnerInfo
{
    string Runner { get; }

    bool AcceptsBackgroundImports { get; }

    string? UnavailableReason { get; }

    // A durable runner keeps jobs in the execution job store, whose heartbeats already recover them after a restart.
    bool IsDurable { get; }
}
