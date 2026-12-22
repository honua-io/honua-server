// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.TestKit;

public static class MetadataV2FieldDomainFixtures
{
    public static MetadataV2FieldDomain CodedValue(string code)
        => new()
        {
            Type = "codedValue",
            CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement(code), Name = code }]
        };
}
