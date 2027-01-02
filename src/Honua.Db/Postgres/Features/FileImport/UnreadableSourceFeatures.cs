// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Runtime.CompilerServices;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Reports;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.Features.FileImport;

// Source features a reader could not read are failed rows: with continue-on-error they are counted, listed
// in a warning and returned as row issues; without it the first one fails the import.
internal sealed class UnreadableSourceFeatures(ImportLimits limits)
{
    private const int MaxReturnedIssues = 100;
    private const int MaxListedInWarning = 5;

    private readonly List<UnreadableSourceFeature> _reported = [];

    public int Count { get; private set; }

    public async IAsyncEnumerable<IFeature> Readable(
        IAsyncEnumerable<IFeature> features,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await using var enumerator = features.GetAsyncEnumerator(cancellationToken);
        while (await MoveNextKeepingSkippedAsync(enumerator))
        {
            if (!Skip(enumerator.Current))
            {
                yield return enumerator.Current;
            }
        }
    }

    // A parse error that ends the file still fails the import, but the features skipped before it stay reported.
    private async ValueTask<bool> MoveNextKeepingSkippedAsync(IAsyncEnumerator<IFeature> enumerator)
    {
        try
        {
            return await enumerator.MoveNextAsync();
        }
        catch (Exception exception) when (Count > 0 && StreamingFileImportService.IsUnreadableSource(exception))
        {
            throw new UnreadableSourceAfterSkippedFeaturesException(exception, Warning()!, [.. Issues()]);
        }
    }

    // Adds the warning for unreadable features and returns the row issues with theirs appended.
    public IReadOnlyList<ImportValidationIssue> Report(List<string> warnings, IReadOnlyList<ImportValidationIssue> rowIssues)
    {
        if (Warning() is not { } warning)
        {
            return rowIssues;
        }

        warnings.Add(warning);
        return [.. rowIssues, .. Issues()];
    }

    // The reader kept nothing of these rows but their number and the reason.
    public async ValueTask RecordAsync(ImportReportRecorder recorder, CancellationToken cancellationToken)
    {
        foreach (var feature in _reported)
        {
            await recorder.RecordAsync(new ImportRowIssue
            {
                SourceRow = feature.FeatureIndex + 1,
                Category = ImportRowCategories.UnreadableRow,
                Action = ImportRowActions.Rejected,
                Reason = feature.Reason,
                SourceOmitted = true,
            }, cancellationToken);
        }

        if (Count > _reported.Count)
        {
            recorder.RecordUnlisted(ImportRowCategories.UnreadableRow, Count - _reported.Count);
        }
    }

    private bool Skip(IFeature feature)
    {
        if (feature is not UnreadableSourceFeature unreadable)
        {
            return false;
        }

        if (!limits.ContinueOnError)
        {
            throw new InvalidDataException($"The file could not be read: {Describe(unreadable)}.");
        }

        Count++;
        if (_reported.Count < ImportReportRecorder.MaxListedRows)
        {
            _reported.Add(unreadable);
        }

        return true;
    }

    private string? Warning()
    {
        if (Count == 0)
        {
            return null;
        }

        var listed = string.Join("; ", _reported.Take(MaxListedInWarning).Select(Describe));
        var more = Count > MaxListedInWarning ? "; ..." : string.Empty;
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{Count} feature(s) could not be read from the file and were not imported: {listed}{more}.");
    }

    private IEnumerable<ImportValidationIssue> Issues()
        => _reported.Take(MaxReturnedIssues).Select(feature => ImportValidationIssue.Create(
            ImportValidationErrorCodes.SourceFeatureUnreadable,
            feature.Reason,
            featureIndex: feature.FeatureIndex));

    private static string Describe(UnreadableSourceFeature feature)
        => string.Create(CultureInfo.InvariantCulture, $"feature {feature.FeatureIndex + 1:N0}: {feature.Reason}");
}
