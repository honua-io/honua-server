// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.Import.Abstractions;

// Receives the row-level outcome of an import as it streams, for the saved import report.
public interface IImportRowRecorder
{
    ValueTask RecordAsync(ImportRowIssue issue, CancellationToken cancellationToken);

    // Rows the reader could not turn into a feature at all, so there is no row to list.
    void RecordUnlisted(string category, int count);

    void RecordRowsRead(int count);

    // False once the report keeps no more source data, so callers can skip capturing it.
    bool KeepsRowSource { get; }
}
