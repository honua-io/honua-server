// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Import.FileImport;

internal static partial class ImportEndpoints
{
    // The import owns the staged file once it runs; a replay or refusal never starts it, so the
    // file is removed here instead.
    private static async Task ExecuteIdempotentStagedImportAsync(
        HttpContext context,
        ImportExecutionRequest request,
        CancellationToken cancellationToken)
    {
        var importStarted = false;
        try
        {
            await ImportIdempotency.RunAsync(context, new ImportIdempotentCall
            {
                Operation = "upload",
                ComputeFingerprint = () => ImportRequestFingerprint.ComputeAsync(
                    new ImportFingerprintSource { FilePath = request.File.LocalFilePath, Options = DescribeImportOptions(request) },
                    cancellationToken),
                Execute = requestId =>
                {
                    importStarted = true;
                    return ExecuteStagedImportAsync(context, request with { AppendOnceId = requestId }, cancellationToken);
                },
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (!importStarted)
            {
                MultipartParsingHelpers.TryDeleteFile(request.File.LocalFilePath);
            }
        }
    }

    // A stored result is only replayed to a caller who may still create imports.
    private static async Task HandleIdempotentImportFileFromObjectStore(HttpContext context)
    {
        if (HttpMethods.IsPost(context.Request.Method)
            && !await AuthorizeImportMutationAsync(context, context.RequestAborted).ConfigureAwait(false))
        {
            return;
        }

        await ImportIdempotency.RunAsync(context, new ImportIdempotentCall
        {
            Operation = "upload-object",
            ComputeFingerprint = () => ImportRequestFingerprint.OfJsonBodyAsync(context),
            Execute = requestId => HandleImportFileFromObjectStore(context, requestId),
        }, context.RequestAborted).ConfigureAwait(false);
    }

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
        ("csvEncoding", request.CsvEncoding),
        ("longitudeColumn", request.LongitudeColumn),
        ("latitudeColumn", request.LatitudeColumn),
        ("coordinateEpoch", request.CoordinateEpoch?.ToString("R", CultureInfo.InvariantCulture)),
        ("loadMode", request.LoadMode.ToString()),
        ("keyField", request.KeyField),
        ("forceBackground", request.ForceBackground ? "true" : "false"),
        ("trackProgress", request.TrackProgress ? "true" : "false"),
    ];
}
