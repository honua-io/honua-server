// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Import.FileImport;

internal static partial class ImportEndpoints
{
    private static Task ExecuteIdempotentStagedImportAsync(
        HttpContext context,
        ImportExecutionRequest request,
        CancellationToken cancellationToken)
        => ImportIdempotency.RunAsync(context, new ImportIdempotentCall
        {
            Operation = "upload",
            ComputeFingerprint = () => ImportRequestFingerprint.ComputeAsync(
                new ImportFingerprintSource { FilePath = request.File.LocalFilePath, Options = DescribeImportOptions(request) },
                cancellationToken),
            Execute = () => ExecuteStagedImportAsync(context, request, cancellationToken),
        }, cancellationToken);

    private static Task HandleIdempotentImportFileFromObjectStore(HttpContext context)
        => ImportIdempotency.RunAsync(context, new ImportIdempotentCall
        {
            Operation = "upload-object",
            ComputeFingerprint = () => ImportRequestFingerprint.OfJsonBodyAsync(context),
            Execute = () => HandleImportFileFromObjectStore(context),
        }, context.RequestAborted);

    private static (string Name, string? Value)[] DescribeImportOptions(ImportExecutionRequest request) =>
    [
        ("fileName", request.File.FileName),
        ("tableName", request.TableName),
        ("targetSchema", request.TargetSchema),
        ("sourceSrid", request.SourceSrid?.ToString(CultureInfo.InvariantCulture)),
        ("sourceLayer", request.SourceLayer),
        ("targetSrid", request.TargetSrid?.ToString(CultureInfo.InvariantCulture)),
        ("datumTransformationWkid", request.DatumTransformationWkid?.ToString(CultureInfo.InvariantCulture)),
        ("datumTransformationName", request.DatumTransformationName),
        ("coordinateEpoch", request.CoordinateEpoch?.ToString("R", CultureInfo.InvariantCulture)),
        ("overwriteExisting", request.OverwriteExisting ? "true" : "false"),
        ("forceBackground", request.ForceBackground ? "true" : "false"),
        ("trackProgress", request.TrackProgress ? "true" : "false"),
    ];
}
