// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.Import.Abstractions;

public interface IImportReportStore
{
    Task BeginAsync(ImportReport report, CancellationToken cancellationToken);

    Task AppendRowsAsync(ImportReportRowBatch batch, CancellationToken cancellationToken);

    Task CompleteAsync(ImportReport report, CancellationToken cancellationToken);

    Task DeleteAsync(string reportId, CancellationToken cancellationToken) => Task.CompletedTask;

    Task<ImportReport?> GetAsync(string reportId, CancellationToken cancellationToken);

    Task<IReadOnlyList<ImportReport>> ListForDatasetAsync(ImportReportDatasetQuery query, CancellationToken cancellationToken);

    Task<ImportListPage> ListImportsAsync(ImportListQuery query, CancellationToken cancellationToken);

    Task<ImportReportRowPage> ListRowsAsync(ImportReportRowQuery query, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ListRejectedPropertyNamesAsync(string reportId, CancellationToken cancellationToken);

    IAsyncEnumerable<ImportRejectedRow> ReadRejectedRowsAsync(string reportId, CancellationToken cancellationToken);

    // Failed or issue-bearing imports nobody has acknowledged and no later clean import to the same Dataset has cleared.
    Task<IReadOnlyList<ImportReport>> ListNeedingAttentionAsync(ImportReportScope scope, CancellationToken cancellationToken);

    Task<bool> AcknowledgeAsync(ImportReportAcknowledgement acknowledgement, CancellationToken cancellationToken);
}
