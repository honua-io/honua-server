// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json.Serialization;

namespace Honua.Architecture.Tests.FeatureCatalog;

internal sealed class FeatureCatalog
{
    public string SchemaVersion { get; init; } = string.Empty;

    public string Generator { get; init; } = string.Empty;

    public string TrackingIssue { get; init; } = string.Empty;

    public string Slice { get; init; } = string.Empty;

    public FeatureCatalogEntry[] Entries { get; init; } = [];
}

internal sealed class FeatureCatalogEntry
{
    public string Id { get; init; } = string.Empty;

    public string Route { get; init; } = string.Empty;

    public string Method { get; init; } = string.Empty;

    public string Family { get; init; } = string.Empty;

    public string Protocol { get; init; } = string.Empty;

    public string CodeLocation { get; init; } = string.Empty;

    public string[] ProvingTests { get; init; } = [];

    public string[] SecurityTests { get; init; } = [];

    public string ProofLedgerSurface { get; init; } = string.Empty;

    public string Maturity { get; init; } = string.Empty;

    public string Capability { get; init; } = string.Empty;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.SnakeCaseLower,
    WriteIndented = true)]
[JsonSerializable(typeof(FeatureCatalog))]
internal sealed partial class FeatureCatalogJsonContext : JsonSerializerContext
{
}
