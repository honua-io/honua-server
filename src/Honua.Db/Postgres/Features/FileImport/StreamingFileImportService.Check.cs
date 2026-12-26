// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.Infrastructure;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    public async Task<ImportResult?> CheckImportAsync(ImportRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (DetectFormat(request.FileName) is not (SupportedFileFormat.GeoJson or SupportedFileFormat.Csv) || request.FileStream is not { CanSeek: true })
        {
            throw new NotSupportedException("Only seekable GeoJSON and CSV data can be checked before an import.");
        }

        try
        {
            return await CheckSourceAsync(request, cancellationToken) ?? await CheckTargetAsync(request, cancellationToken);
        }
        catch (Exception ex) when (ImportRefusal(ex, request.TableName) is { } refusal)
        {
            return Refused(request, refusal.Message, refusal.Code);
        }
    }

    private static (string Message, string Code)? ImportRefusal(Exception exception, string tableName) => exception switch
    {
        CsvImportOptionsException => (exception.Message, ImportValidationErrorCodes.CsvOptionsInvalid),
        ImportTableOwnershipException => (ImportTableOwnershipException.CreateSafeMessage(tableName), ImportTableOwnershipException.Code),
        ImportTargetExistsException => (exception.Message, ImportValidationErrorCodes.TargetExists),
        ImportTargetPublishedElsewhereException => (exception.Message, ImportValidationErrorCodes.TargetPublishedElsewhere),
        ImportSridValidationException srid => (srid.Message, srid.Issues[0].Code),
        _ when IsUnreadableSource(exception) => (UnreadableSourceMessage(exception), ImportFailureCodes.SourceUnreadable),
        _ => null,
    };

    private async Task<ImportResult?> CheckSourceAsync(ImportRequest request, CancellationToken cancellationToken)
    {
        var (source, format) = (request.FileStream!, DetectFormat(request.FileName)!.Value);
        var detectedSrid = await DetectCrsStreamingAsync(source, format, cancellationToken);
        var crs = ResolveSourceCrs(new(request, format, source)
        {
            DetectedSrid = ReadsOnlyMappedCsvColumns(format, request.CsvOptions) ? null : detectedSrid,
            Warnings = [],
        });
        if (crs.Srid is not { } sourceSrid)
        {
            return Refused(request, crs.RefusalMessage, ImportValidationErrorCodes.SourceSridRequired);
        }

        var sridIssues = await ValidateImportSridsAsync(sourceSrid, request.TargetSrid ?? sourceSrid, cancellationToken);
        if (sridIssues.Count > 0)
        {
            return Refused(request, sridIssues[0].Message, sridIssues[0].Code);
        }

        if (format == SupportedFileFormat.GeoJson
            && FileRefusingGeoJsonIssue(await _geoJsonReader.ValidateAsync(source, cancellationToken)) is { } issue)
        {
            return Refused(request, issue.Message, issue.Code);
        }

        return await HasReadableFeatureAsync(request, format, cancellationToken)
            ? null
            : Refused(request, "No readable features found in the data", ImportValidationErrorCodes.EmptyDataset);
    }

    // Reads every row, because a later row can still make the whole file unreadable.
    private async Task<bool> HasReadableFeatureAsync(ImportRequest request, SupportedFileFormat format, CancellationToken cancellationToken)
    {
        var context = new FeatureReadContext(request.FileStream!, format, request.LoadMode)
        {
            Request = request with { CsvOptions = WithoutGeocoding(request.CsvOptions) },
            CsvDiagnostics = format == SupportedFileFormat.Csv ? new CsvGeometryDiagnostics() : null,
        };
        var found = false;
        await foreach (var _ in new UnreadableSourceFeatures(_limits)
            .Readable(ReadImportFeatures(context, cancellationToken), cancellationToken).WithCancellation(cancellationToken))
        {
            found = true;
        }

        return found;
    }

    // Checking calls no geocoding provider; the addresses are looked up once, by the import.
    private static CsvImportOptions? WithoutGeocoding(CsvImportOptions? options)
        => options?.AddressGeocoder is null
            ? options
            : options with { AddressGeocoder = static (_, _) => Task.FromResult<CsvGeocodedAddress?>(new CsvGeocodedAddress(0, 0)) };

    private async Task<ImportResult?> CheckTargetAsync(ImportRequest request, CancellationToken cancellationToken)
    {
        await using var lease = await OpenConnectionAsync(cancellationToken);
        var schema = ResolveTargetSchema(request.TargetSchema);
        var table = await ResolvePhysicalTableNameAsync(lease.Connection, schema, request.TableName, cancellationToken);
        await using var transaction = await lease.Connection.BeginTransactionAsync(cancellationToken);
        await EnsureTargetAcceptsLoadAsync(transaction, new(request, schema, table), cancellationToken);
        return null;
    }

    private static ImportResult Refused(ImportRequest request, string message, string code)
        => ImportResult.CreateFailure(
            request.TableName, SupportedFileFormat.GeoJson, message, TimeSpan.Zero, [], code, [ImportValidationIssue.Create(code, message)]);
}
