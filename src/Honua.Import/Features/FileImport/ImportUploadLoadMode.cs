// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Core.Features.Import.Domain;

namespace Honua.Import.FileImport;

// The load modes an upload may state. Without one the upload creates a new table and refuses a
// table that already exists, so sending the same file twice never doubles a dataset.
[JsonConverter(typeof(ImportUploadLoadModeConverter))]
internal enum ImportUploadLoadMode
{
    CreateOnly,
    Append,
    Replace,
}

internal sealed class ImportUploadLoadModeConverter() : JsonStringEnumConverter<ImportUploadLoadMode>(allowIntegerValues: false);

internal static class ImportUploadLoadModes
{
    public const string FieldName = "LoadMode";

    public const string InvalidValueMessage = "Field 'LoadMode' must be CreateOnly, Append or Replace.";

    public static ImportUploadLoadMode? Find(string text)
        => Enum.GetValues<ImportUploadLoadMode>()
            .Select(static mode => (ImportUploadLoadMode?)mode)
            .FirstOrDefault(mode => string.Equals(mode.ToString(), text.Trim(), StringComparison.OrdinalIgnoreCase));

    public static ImportLoadMode ToLoadMode(this ImportUploadLoadMode mode) => mode switch
    {
        ImportUploadLoadMode.Append => ImportLoadMode.Append,
        ImportUploadLoadMode.Replace => ImportLoadMode.Replace,
        _ => ImportLoadMode.CreateOnly,
    };
}
