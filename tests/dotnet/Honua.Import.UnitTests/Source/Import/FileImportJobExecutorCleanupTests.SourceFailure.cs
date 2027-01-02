// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.ObjectStore;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public sealed partial class FileImportJobExecutorCleanupTests
{
    [UnitTest]
    public async Task ExecuteAsync_ObjectCannotBeRead_JobAndReportSayWhy()
    {
        const string Denied = "The connection cannot read the object.";
        var execution = UnreadableObject(ImportObjectStoreException.Forbidden(Denied));

        var result = await ExecuteAsync(execution);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.ErrorMessage.Should().Be(Denied);
        result.ErrorCode.Should().Be(ImportObjectStoreProblems.Forbidden);
        var report = execution.Reports.Completed.Should().ContainSingle().Subject;
        report.ReportId.Should().Be("job-1");
        report.Outcome.Should().Be(ImportReportOutcomes.Failed);
        report.ErrorCode.Should().Be(ImportObjectStoreProblems.Forbidden);
        report.ErrorMessage.Should().Be(Denied);
    }

    [UnitTest]
    public async Task ExecuteAsync_ReadFailsUnexpectedly_NamesTheExceptionTypeButNotItsText()
    {
        var execution = UnreadableObject(new InvalidOperationException("secret s3cr3t at /var/lib/x"));

        var result = await ExecuteAsync(execution);

        result.ErrorMessage.Should().Be("Import failed (InvalidOperationException).");
        execution.Reports.Completed.Should().ContainSingle().Which.ErrorMessage.Should().Be("Import failed (InvalidOperationException).");
    }

    [UnitTest]
    public async Task ExecuteAsync_ImporterFails_KeepsTheOneReportOfTheImporter()
    {
        var importer = new ScriptedImporter((_, _) => Task.FromResult(ImportResult.CreateFailure(
            "roads", SupportedFileFormat.GeoPackage, "Every row failed.", errorCode: ImportValidationErrorCodes.AllRowsFailed)));
        var execution = new Execution(new RecordingStorage(), importer, SixGiB);

        await ExecuteAsync(execution);

        execution.Reports.Completed.Should().ContainSingle().Which.ErrorMessage.Should().Be("Every row failed.");
    }

    private static Execution UnreadableObject(Exception failure)
        => new(new RecordingStorage(), new ScriptedImporter((_, _) => throw new NotSupportedException()), SixGiB) { ReadFailure = failure };

    private sealed class RecordingReportStore : IImportReportStore
    {
        public List<ImportReport> Completed { get; } = [];

        public Task BeginAsync(ImportReport report, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task AppendRowsAsync(ImportReportRowBatch batch, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task CompleteAsync(ImportReport report, CancellationToken cancellationToken)
        {
            Completed.Add(report);
            return Task.CompletedTask;
        }

        public Task<ImportReport?> GetAsync(string reportId, CancellationToken cancellationToken) => Task.FromResult<ImportReport?>(null);

        public Task<IReadOnlyList<ImportReport>> ListForDatasetAsync(ImportReportDatasetQuery query, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<ImportListPage> ListImportsAsync(ImportListQuery query, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<ImportReportRowPage> ListRowsAsync(ImportReportRowQuery query, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<string>> ListRejectedPropertyNamesAsync(string reportId, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public IAsyncEnumerable<ImportRejectedRow> ReadRejectedRowsAsync(string reportId, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<ImportReport>> ListNeedingAttentionAsync(ImportReportScope scope, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public Task<bool> AcknowledgeAsync(ImportReportAcknowledgement acknowledgement, CancellationToken cancellationToken)
            => throw new NotSupportedException();
    }
}
