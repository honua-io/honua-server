// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Domain;

namespace Honua.Core.Features.FileImport.Abstractions;

public interface IFileFormatDetectionService
{
    SupportedFileFormat? DetectFormat(string fileName);

    string[] GetSupportedExtensions();

    SupportedFileFormat? DetectFormatFromContent(ReadOnlySpan<byte> fileContent, string fileName);
}
