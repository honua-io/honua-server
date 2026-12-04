// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.ObjectStore;
using Honua.Infrastructure.Security;

namespace Honua.Import.FileImport;

// The checks an uploaded file passes before it is imported, applied to an object-store source.
internal static partial class ImportObjectStoreCoordinator
{
    private const string OctetStream = "application/octet-stream";

    private sealed record StagedObject(string Path, string FileName, ImportObjectHead Head);

    private static ImportObjectStoreProblem? NameRefusal(string fileName)
    {
        if (string.Equals(Path.GetExtension(fileName), ".shp", StringComparison.OrdinalIgnoreCase))
        {
            return Refused(ImportEndpoints.BareShapefileMessage);
        }

        var name = FileUploadSecurity.ValidateFileName(fileName);
        var validation = name.IsValid ? FileUploadSecurity.ValidateFileExtension(fileName) : name;
        return validation.IsValid ? null : Refused(validation.ErrorMessage);
    }

    private static ImportObjectStoreProblem? MemoryRefusal(SupportedFileFormat format, long sizeBytes, ImportLimits limits)
        => limits.FitsInMemoryBoundReader(format, sizeBytes)
            ? null
            : new ImportObjectStoreProblem
            {
                StatusCode = StatusCodes.Status413PayloadTooLarge,
                Title = "Object store source is too large",
                Detail = limits.InMemoryLimitMessage(format),
                Code = ImportObjectStoreProblems.TooLarge,
            };

    private static async Task<ImportObjectStoreProblem?> ContentRefusalAsync(
        StagedObject staged,
        long? maxScanBytes,
        CancellationToken cancellationToken)
    {
        var passed = false;
        try
        {
            var validation = await FileUploadSecurity.ValidateFileContentAsync(
                staged.FileName,
                string.IsNullOrWhiteSpace(staged.Head.ContentType) ? OctetStream : staged.Head.ContentType,
                staged.Head.SizeBytes,
                () => File.OpenRead(staged.Path),
                maxScanBytes,
                cancellationToken).ConfigureAwait(false);
            passed = validation.IsValid;
            return passed ? null : Refused(validation.ErrorMessage);
        }
        finally
        {
            // The staged file is handed on only when the scan passes; a refusal or a cancelled scan removes it.
            if (!passed)
            {
                TryDelete(staged.Path);
            }
        }
    }

    private static ImportObjectStoreProblem Refused(string? detail)
        => new()
        {
            StatusCode = StatusCodes.Status400BadRequest,
            Title = "Object store source was refused",
            Detail = detail ?? "File validation failed.",
        };
}
