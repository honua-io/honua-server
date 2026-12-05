// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Import.Domain;

// The diagnostic columns the rejected-rows download adds to each row. They describe why a row was rejected,
// not the data, so an import of the corrected download drops them instead of publishing them as fields.
public static class ImportRejectedRowColumns
{
    public const string Row = "_honua_row";
    public const string Reason = "_honua_reason";
    public const string Field = "_honua_field";
    public const string GeometryText = "_honua_geometry";

    private static readonly HashSet<string> All = new(StringComparer.OrdinalIgnoreCase) { Row, Reason, Field, GeometryText };

    public static bool IsDiagnostic(string name) => All.Contains(name);
}
