// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;
using Honua.Core.Features.FileImport.Abstractions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;

namespace Honua.Core.Features.FileImport.Abstractions;

public interface IFileImportService
{
    SupportedFileFormat? DetectFormat(string fileName);

    string[] GetSupportedExtensions();

    Task<ImportResult> ImportFileAsync(ImportRequest request, CancellationToken cancellationToken = default);

    Task<ImportResult> ImportFileAsync(ImportRequest request, IProgress<ImportProgress>? progress, CancellationToken cancellationToken = default);

    // Reads the data and looks at the target without writing anything. Returns the failure the import would report, or null.
    Task<ImportResult?> CheckImportAsync(ImportRequest request, CancellationToken cancellationToken = default)
        => Task.FromResult<ImportResult?>(null);

    Task<FilePreview> PreviewFileAsync(Stream fileStream, string fileName, CancellationToken cancellationToken = default);

    // Samples the chosen layer of a GeoPackage or File Geodatabase, or CSV with the named columns.
    Task<FilePreview> PreviewFileAsync(FilePreviewRequest request, CancellationToken cancellationToken = default)
        => PreviewFileAsync(request.FileStream, request.FileName, cancellationToken);

    ImportLimits Limits { get; }
}

public sealed record FilePreviewRequest(Stream FileStream, string FileName)
{
    public string? SourceLayer { get; init; }

    public CsvImportOptions? CsvOptions { get; init; }
}


public sealed record FilePreview
{
    public required SupportedFileFormat Format { get; init; }

    public int TotalFeatureCount { get; init; }

    public int? DetectedSrid { get; init; }

    public ImportCoordinateSystem? CoordinateSystem { get; init; }

    public Dictionary<string, object?> SampleProperties { get; init; } = new();

    public string[] AvailableLayers { get; init; } = Array.Empty<string>();

    public string[] Warnings { get; init; } = Array.Empty<string>();
}
