// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.Admin.Domain;

public static class LayerFieldConfigurationExtensions
{
    // A graph projected from the V1 catalog carries no alias, domain or visibility settings, so the field store's
    // settings stand in for the fields the graph has not configured. Configured graph fields always win: they are
    // what the protocols serve, and a published domain or source alias is recorded only there.
    public static IReadOnlyList<MetadataV2Field> WithStoredSettings(
        this IReadOnlyList<MetadataV2Field> fields, IReadOnlyList<LayerFieldConfiguration> stored)
        => stored.Count == 0
            ? fields
            : [.. fields.Select(field => IsUnconfigured(field) && stored.ForField(field.Name) is { } settings
                ? field with { Alias = settings.Alias, Domain = settings.Domain, Hidden = settings.Hidden }
                : field)];

    // The name in the same letter case comes first.
    public static LayerFieldConfiguration? ForField(this IReadOnlyList<LayerFieldConfiguration> stored, string fieldName)
        => stored.FirstOrDefault(settings => settings.Name.Equals(fieldName, StringComparison.Ordinal))
           ?? stored.FirstOrDefault(settings => settings.Name.Equals(fieldName, StringComparison.OrdinalIgnoreCase));

    private static bool IsUnconfigured(MetadataV2Field field)
        => field.Alias is null && field.Domain is null && !field.Hidden;
}
