// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Reflection;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using FluentAssertions;
using FluentAssertions.Execution;
using Honua.Protocols.GeoServices.Catalog;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.GeoServices;

// Metadata models omit currentVersion and fullVersion.
// /rest/info keeps one currentVersion field: the desktop GSR client's ImageServer reader requires that
// selector before it issues an image operation. fullVersion stays absent on every model.
public sealed class NoGeoServicesServerVersionTests
{
    private static readonly string[] ForbiddenWireNames = ["currentVersion", "fullVersion"];

    private static IEnumerable<(string TypeName, JsonTypeInfo TypeInfo)> MetadataResponseTypes()
    {
        // Anchor on a known GeoServices context to locate the production assembly, then discover
        // every JsonSerializerContext it declares and enumerate each context's generated
        // JsonTypeInfo<T> properties.
        var assembly = typeof(GeoservicesCatalogJsonContext).Assembly;

        var contextTypes = assembly.GetTypes()
            .Where(static type => type is { IsClass: true, IsAbstract: false }
                && typeof(JsonSerializerContext).IsAssignableFrom(type))
            .OrderBy(static type => type.Name, StringComparer.Ordinal);

        foreach (var contextType in contextTypes)
        {
            var defaultProperty = contextType.GetProperty(
                "Default", BindingFlags.Public | BindingFlags.Static);
            if (defaultProperty?.GetValue(null) is not JsonSerializerContext context)
            {
                continue;
            }

            var typeInfoProperties = contextType
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(static property => property.PropertyType.IsGenericType
                    && property.PropertyType.GetGenericTypeDefinition() == typeof(JsonTypeInfo<>))
                .OrderBy(static property => property.Name, StringComparer.Ordinal);

            foreach (var typeInfo in typeInfoProperties
                .Select(property => property.GetValue(context))
                .OfType<JsonTypeInfo>())
            {
                yield return ($"{contextType.Name}.{typeInfo.Type.Name}", typeInfo);
            }
        }
    }

    [UnitTest]
    public void MetadataResponses_DoNotAdvertiseGeoServicesServerVersion()
    {
        using var scope = new AssertionScope();

        var metadataResponseTypes = MetadataResponseTypes().ToArray();
        metadataResponseTypes.Should().NotBeEmpty(
            "the guard must discover the GeoServices serialization contexts; an empty set would "
            + "silently pass and re-open the hole this test exists to close.");

        foreach (var (typeName, typeInfo) in metadataResponseTypes)
        {
            var wireNames = typeInfo.Properties
                .Select(static property => property.Name)
                .ToArray();

            foreach (var forbidden in ForbiddenWireNames)
            {
                if (typeInfo.Type == typeof(RestInfoResponse)
                    && string.Equals(forbidden, "currentVersion", StringComparison.OrdinalIgnoreCase))
                {
                    wireNames.Should().ContainSingle(
                        wireName => string.Equals(wireName, forbidden, StringComparison.OrdinalIgnoreCase),
                        "the desktop GSR client's ImageServer reader requires exactly one /rest/info compatibility selector");
                    continue;
                }

                wireNames.Should().NotContain(
                    wireName => string.Equals(wireName, forbidden, StringComparison.OrdinalIgnoreCase),
                    $"{typeName} must not advertise an ArcGIS Server/Portal version (no '{forbidden}'); "
                    + "Honua is an independent GeoServices REST server and does not impersonate an ArcGIS release.");
            }
        }
    }
}
