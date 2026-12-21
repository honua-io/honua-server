// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Geoprocessing.Cli;

internal static class ProcessParameterSpecExtensions
{
    private const string InlineDocumentParameterName = "inline";

    public static bool IsInlineDocument(this ProcessParameterSpec parameter)
        => string.Equals(parameter.Name, InlineDocumentParameterName, StringComparison.Ordinal);

    public static bool IsDocumentParameter(this ProcessParameterSpec parameter)
        => parameter.AcceptsGeoJsonDataUri || parameter.IsInlineDocument();
}
