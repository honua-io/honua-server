// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;

namespace Honua.Server.Tests.Import;

public sealed partial class UniversalImportJobServiceTests
{
    private const string KnownReason = "Import failed: the stated reason (SQL state 00000).";

    [UnitTheory]
    [InlineData(ImportFailureCodes.TargetIdsExhausted, KnownReason)]
    [InlineData(ImportFailureCodes.SourceUnreadable, KnownReason)]
    [InlineData(ImportFailureCodes.ReplaceNotApplied, KnownReason)]
    [InlineData(ImportFailureCodes.TargetHasDependencies, KnownReason)]
    [InlineData(ImportValidationErrorCodes.DuplicateKey, KnownReason)]
    [InlineData(ImportValidationErrorCodes.EmptyDataset, KnownReason)]
    [InlineData(ImportValidationErrorCodes.InvalidGeoJson, KnownReason)]
    [InlineData(ImportValidationErrorCodes.TargetSchemaNotOperational, KnownReason)]
    [InlineData(ImportValidationErrorCodes.SourceSridRequired, KnownReason)]
    [InlineData(ImportValidationErrorCodes.SourceSridUnsupported, KnownReason)]
    [InlineData(ImportValidationErrorCodes.TargetSridUnsupported, KnownReason)]
    [InlineData(ImportValidationErrorCodes.ProjectionUnsupported, KnownReason)]
    [InlineData(ImportValidationErrorCodes.SourceSridHeterogeneous, KnownReason)]
    [InlineData(ImportValidationErrorCodes.CsvOptionsInvalid, KnownReason)]
    [InlineData(ImportValidationErrorCodes.GeometryTooLarge, KnownReason)]
    [InlineData(ImportValidationErrorCodes.FeatureLimitExceeded, KnownReason)]
    [InlineData(ImportValidationErrorCodes.AllRowsFailed, KnownReason)]
    [InlineData(ImportValidationErrorCodes.SourceFileInvalid, KnownReason)]
    [InlineData("import.something_unexpected", BackgroundImportFailure.GenericMessage)]
    [InlineData(null, BackgroundImportFailure.GenericMessage)]
    [Operation(Operations.Import)]
    public async Task QueueImportAsync_FailureWithACode_ShowsTheReasonOnlyWhenItIsKnownToBeSafe(string? code, string shown)
    {
        var progress = await RunFailedImportAsync((_, _, _) => Task.FromResult(
            ImportResult.CreateFailure("widgets", SupportedFileFormat.GeoJson, KnownReason, errorCode: code)));

        progress.Status.Should().Be(ImportStatus.Failed);
        progress.ErrorMessage.Should().Be(shown);
        progress.ErrorCode.Should().Be(code);
    }

    [UnitTest]
    [Operation(Operations.Import)]
    public async Task QueueImportAsync_TargetSchemaRefusedWhenTheJobRuns_ShowsTheSchemaReason()
    {
        var progress = await RunFailedImportAsync((_, _, _) => throw new ImportTargetSchemaRefusedException("TargetSchema"));

        progress.Status.Should().Be(ImportStatus.Failed);
        progress.ErrorCode.Should().Be(ImportValidationErrorCodes.TargetSchemaNotOperational);
        progress.ErrorMessage.Should().Be(ImportTargetSchemaPolicy.NotOperationalSchemaMessage);
    }

    private static async Task<ImportProgress> RunFailedImportAsync(
        Func<ImportRequest, IProgress<ImportProgress>?, CancellationToken, Task<ImportResult>> import)
    {
        using var jobService = CreateService(new FakeFileImportService(import), new ComparingInMemoryProgressStore());
        using var stream = new MemoryStream([0x01]);
        var jobId = await jobService.QueueImportAsync(
            new ImportRequest { FileStream = stream, FileName = "widgets.geojson", TableName = "widgets", TargetSrid = 4326 },
            fileSize: 1);
        return await WaitForTerminalProgressAsync(jobService, jobId);
    }
}
