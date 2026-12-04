// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using Honua.Core.Features.Shared.Models;

namespace Honua.Server.Features.Protocols.Grpc;

// A stored JSON field value as json_value text, through the canonical attribute types.
internal static class GrpcJsonValueText
{
    public static string From(object value)
        => value is JsonElement element
            ? element.GetRawText()
            : JsonSerializer.Serialize(value, GrpcJsonValueContext.Default.Object);
}

[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(AotFeatureAttributeTypes))]
internal sealed partial class GrpcJsonValueContext : JsonSerializerContext
{
}
