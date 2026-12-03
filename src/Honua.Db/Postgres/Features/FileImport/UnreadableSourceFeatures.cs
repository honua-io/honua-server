// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.Features.FileImport;

// Source features a reader could not read are failed rows: with continue-on-error they are counted, listed
// in a warning and returned as row issues; without it the first one fails the import.
internal sealed class UnreadableSourceFeatures(ImportLimits limits)
{
    private const int MaxReportedFeatures = 100;
    private const int MaxListedInWarning = 5;

    private readonly List<UnreadableSourceFeature> _reported = [];

    public int Count { get; private set; }

    public bool Skip(IFeature feature)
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
        if (_reported.Count < MaxReportedFeatures)
        {
            _reported.Add(unreadable);
        }

        return true;
    }

    public string? Warning()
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

    public IEnumerable<ImportValidationIssue> Issues()
        => _reported.Select(feature => ImportValidationIssue.Create(
            ImportValidationErrorCodes.SourceFeatureUnreadable,
            feature.Reason,
            featureIndex: feature.FeatureIndex));

    private static string Describe(UnreadableSourceFeature feature)
        => string.Create(CultureInfo.InvariantCulture, $"feature {feature.FeatureIndex + 1:N0}: {feature.Reason}");
}
