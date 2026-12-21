// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Scene.Domain;

public static class SceneAttributeFields
{
    public static bool IsSceneAttribute(this MetadataV2Field field)
    {
        ArgumentNullException.ThrowIfNull(field);
        return !field.Hidden && field.Type is MetadataV2FieldType.Integer or MetadataV2FieldType.BigInteger
            or MetadataV2FieldType.Double or MetadataV2FieldType.Float or MetadataV2FieldType.String;
    }
}
