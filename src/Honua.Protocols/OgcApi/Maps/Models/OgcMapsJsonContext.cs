// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;
using Honua.Protocols.Ogc.Common;

namespace Honua.Protocols.Ogc.Api.Maps.Models;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(LandingPage))]
[JsonSerializable(typeof(ConformanceDeclaration))]
[JsonSerializable(typeof(Link))]
[JsonSerializable(typeof(System.Collections.Immutable.ImmutableArray<Link>))]
[JsonSerializable(typeof(OgcMapsConformance))]
[JsonSerializable(typeof(OgcMapRequest))]
[JsonSerializable(typeof(OgcLink))]
[JsonSerializable(typeof(TileSetsList))]
[JsonSerializable(typeof(TileSet))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(double[][]))]
[JsonSerializable(typeof(string[][]))]
internal sealed partial class OgcMapsJsonContext : JsonSerializerContext
{
}
