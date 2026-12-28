// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Features.Styling.Abstractions;
using Honua.Infrastructure.Helpers;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Infrastructure.Rendering;

// A served style document must not name a withheld field (publisher-hidden, or masked for this caller) or list its class values.
// In style documents any string that names such a field counts, so an unrecognised expression form drops styling rather than leaking.
internal static partial class StyleDocumentWithheldFields
{
    private static readonly string[] MapLibreStyledProperties = ["paint", "layout"];

    // A field name that equals a layout keyword ("none") must not flip a hidden layer visible.
    private const string MapLibreVisibilityProperty = "visibility";

    private const string MirroredLayerStylePrefix = "style-layer-";

    private const string PromoteIdProperty = "promoteId";

    internal const string EmptyMapLibreStyle = """{"version":8,"sources":{},"layers":[]}""";

    internal const string EmptySldStyle = """<?xml version="1.0" encoding="UTF-8"?><StyledLayerDescriptor xmlns="http://www.opengis.net/sld" version="1.0.0" />""";

    private const int MaxSldCharacters = 2 * 1024 * 1024;
    private const int MaxSldElementDepth = 64;

    private static readonly HashSet<string> FieldReferenceProperties = new(StringComparer.OrdinalIgnoreCase)
    {
        "field",
        "field1",
        "field2",
        "field3",
        "fields",
        "normalizationField",
        "normalizeField",
        "tooltipField",
        "fieldName",
        "rotationField",
    };

    // Hidden fields plus every field the caller's masks name, including masked names the schema does not declare.
    public static async Task<IReadOnlySet<string>> ResolveAsync(
        HttpContext context, MetadataV2Object resource, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(resource);
        var withheld = new HashSet<string>(resource.HiddenSchemaFieldNames(), StringComparer.OrdinalIgnoreCase);
        if (context.RequestServices.GetService<IFieldMaskSource>() is { } masks)
        {
            withheld.UnionWith(await masks.ResolveAsync(resource, cancellationToken).ConfigureAwait(false));
        }

        return withheld;
    }

    // A layer's stylesheet uses that layer's withheld fields; a standalone catalog style unions withheld fields across bound layers.
    public static async Task<OgcStylesheet> WithoutWithheldStylesheetAsync(HttpContext context, string styleId, OgcStylesheet stylesheet)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(stylesheet);
        var cancellationToken = context.RequestAborted;
        if (context.RequestServices.GetService<IMetadataV2GraphProvider>() is not { } graphProvider)
        {
            return stylesheet;
        }

        var snapshot = await graphProvider.GetCurrentAsync(cancellationToken).ConfigureAwait(false);
        var styledResources = await ResolveStylesheetResourcesAsync(context, snapshot, styleId).ConfigureAwait(false);
        if (styledResources.Length == 0)
        {
            return stylesheet;
        }

        var combined = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var styled in styledResources)
        {
            combined.UnionWith(await ResolveAsync(context, styled, cancellationToken).ConfigureAwait(false));
        }

        return StripStylesheet(stylesheet, combined);
    }

    private static async Task<MetadataV2Object[]> ResolveStylesheetResourcesAsync(
        HttpContext context, MetadataV2GraphSnapshot snapshot, string styleId)
    {
        if (ParseMirroredLayerId(styleId) is null
            && context.RequestServices.GetService<IStyleCatalog>() is { } catalog
            && await catalog.GetStyleAsync(styleId, context.RequestAborted).ConfigureAwait(false) is not null)
        {
            return await ResolveBoundCatalogResourcesAsync(context, snapshot, styleId).ConfigureAwait(false);
        }

        var styledResources = ResolveStyledResources(snapshot, styleId);
        return styledResources.Length > 0
            ? styledResources
            : await ResolveBoundCatalogResourcesAsync(context, snapshot, styleId).ConfigureAwait(false);
    }

    public static async Task<OgcStylesheet> WithoutWithheldStylesheetAsync(
        HttpContext context, MetadataV2Object resource, OgcStylesheet stylesheet)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(resource);
        ArgumentNullException.ThrowIfNull(stylesheet);
        var withheld = await ResolveAsync(context, resource, context.RequestAborted).ConfigureAwait(false);
        return StripStylesheet(stylesheet, withheld);
    }

    private static OgcStylesheet StripStylesheet(OgcStylesheet stylesheet, IReadOnlySet<string> withheld)
    {
        if (withheld.Count == 0)
        {
            return stylesheet;
        }

        return stylesheet.Encoding switch
        {
            OgcStyleEncoding.GlStyle => stylesheet with
            {
                Content = WithoutWithheldMapLibre(stylesheet.Content, withheld) ?? EmptyMapLibreStyle,
            },
            OgcStyleEncoding.GeoServicesDrawingInfo => stylesheet with
            {
                Content = WithoutWithheldDrawingInfo(stylesheet.Content, withheld),
            },
            _ => StripSldStylesheet(stylesheet, withheld),
        };
    }

    // The canonical style names the layers this caller may not see, including those SLD could not express, so neither the
    // rules nor the diagnostics name one. Without it no diagnostic can be attributed, so none is served.
    private static OgcStylesheet StripSldStylesheet(OgcStylesheet stylesheet, IReadOnlySet<string> withheld)
    {
        if (stylesheet.CanonicalMapLibreJson is not { } canonical || TryParse(canonical) is not JsonObject style)
        {
            return stylesheet with { Content = WithoutWithheldSld(stylesheet.Content, withheld), Diagnostics = null };
        }

        var withheldLayerIds = (style["layers"] as JsonArray)?.OfType<JsonObject>()
            .Where(layer => IsWithheldLayer(layer, withheld))
            .Select(static layer => layer["id"] is JsonValue id && id.TryGetValue<string>(out var text) ? text : null)
            .Where(static id => !string.IsNullOrWhiteSpace(id))
            .Select(static id => id!)
            .ToHashSet(StringComparer.Ordinal) ?? [];
        return stylesheet with
        {
            Content = WithoutWithheldSld(stylesheet.Content, withheld, withheldLayerIds),
            Diagnostics = stylesheet.Diagnostics?
                .Where(diagnostic => !withheldLayerIds.Any(id => NamesStyleLayer(diagnostic, id)))
                .ToArray(),
        };
    }

    // Diagnostics name a style layer as "[id]" after the construct or as "'id'" in the message.
    private static bool NamesStyleLayer(string diagnostic, string layerId)
        => diagnostic.Contains($"[{layerId}]", StringComparison.Ordinal)
            || diagnostic.Contains($"'{layerId}'", StringComparison.Ordinal);

    private static bool IsWithheldLayer(JsonObject layer, IReadOnlySet<string> withheld)
        => StyleReferences(layer["filter"], withheld);

    private static async Task<MetadataV2Object[]> ResolveBoundCatalogResourcesAsync(
        HttpContext context, MetadataV2GraphSnapshot snapshot, string styleId)
    {
        if (context.RequestServices.GetService<IStyleCatalog>() is not { } catalog)
        {
            return [];
        }

        var associations = await catalog.ListAssociationsAsync(context.RequestAborted).ConfigureAwait(false);
        return [.. associations
            .Where(association => string.Equals(association.StyleId, styleId, StringComparison.Ordinal))
            .SelectMany(association => snapshot.ResourcesForStorageLayer(association.LayerId))
            .DistinctBy(static resource => resource.Metadata.Id)];
    }

    // A layer's own style is catalogued under its catalog id, or mirrored as "style-layer-{storage layer id}".
    internal static MetadataV2Object? ResolveStyledResource(MetadataV2GraphSnapshot snapshot, string styleId)
        => ParseMirroredLayerId(styleId) is { } layerId
            && snapshot.Index.ResourcesByStorageLayerId.TryGetValue(layerId, out var mirrored)
                ? mirrored
                : LayerStyleIds.Resolve(snapshot, styleId);

    private static MetadataV2Object[] ResolveStyledResources(MetadataV2GraphSnapshot snapshot, string styleId)
    {
        if (ParseMirroredLayerId(styleId) is { } layerId
            && snapshot.ResourcesForStorageLayer(layerId).ToArray() is { Length: > 0 } mirrored)
        {
            return mirrored;
        }

        return LayerStyleIds.Resolve(snapshot, styleId) is { } styled ? [styled] : [];
    }

    private static int? ParseMirroredLayerId(string styleId)
        => styleId.StartsWith(MirroredLayerStylePrefix, StringComparison.Ordinal)
            && int.TryParse(styleId.AsSpan(MirroredLayerStylePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var layerId)
            && string.Equals(styleId, MirroredLayerStylePrefix + layerId.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
                ? layerId
                : null;

    // A style layer filtered on a withheld field is dropped (its features carry no such attribute for this caller);
    // a paint or layout property reading one is dropped, so the renderer default applies. Null when the style is not JSON.
    public static string? WithoutWithheldMapLibre(string styleJson, IReadOnlySet<string> withheld)
    {
        ArgumentNullException.ThrowIfNull(withheld);
        if (withheld.Count == 0)
        {
            return styleJson;
        }

        if (TryParse(styleJson) is not JsonObject style)
        {
            return null;
        }

        // Only a source's feature-id property names a field; its type, url and tile templates must survive.
        foreach (var source in (style["sources"] as JsonObject)?.Select(entry => entry.Value).OfType<JsonObject>() ?? [])
        {
            if (source[PromoteIdProperty] is { } promoteId && StyleReferences(promoteId, withheld))
            {
                source.Remove(PromoteIdProperty);
            }
        }

        if (StyleReferences(style["metadata"], withheld))
        {
            style.Remove("metadata");
        }

        return StripMapLibreLayers(style, withheld);
    }

    private static string StripMapLibreLayers(JsonObject style, IReadOnlySet<string> withheld)
    {
        if (style["layers"] is JsonArray layers)
        {
            style["layers"] = new JsonArray([.. layers.OfType<JsonObject>()
                .Where(layer => !IsWithheldLayer(layer, withheld))
                .Select(layer => WithoutReferencingProperties((JsonObject)layer.DeepClone(), withheld))]);
            return style.ToJsonString();
        }

        if (style["type"] is not null)
        {
            if (IsWithheldLayer(style, withheld))
            {
                return EmptyMapLibreStyle;
            }

            WithoutReferencingProperties(style, withheld);
        }

        return style.ToJsonString();
    }

    // A renderer naming a withheld field falls back to its default symbol, or is removed; label classes naming one are dropped.
    public static string WithoutWithheldDrawingInfo(string drawingInfoJson, IReadOnlySet<string> withheld)
    {
        ArgumentNullException.ThrowIfNull(withheld);
        if (withheld.Count == 0)
        {
            return drawingInfoJson;
        }

        if (TryParse(drawingInfoJson) is not JsonObject drawingInfo)
        {
            return "{}";
        }

        if (drawingInfo["renderer"] is JsonObject renderer && StyleReferences(renderer, withheld))
        {
            if (renderer["defaultSymbol"] is JsonObject symbol && !StyleReferences(symbol, withheld))
            {
                drawingInfo["renderer"] = new JsonObject { ["type"] = "simple", ["symbol"] = symbol.DeepClone() };
            }
            else
            {
                drawingInfo.Remove("renderer");
            }
        }

        if (drawingInfo["labelingInfo"] is JsonArray labels)
        {
            drawingInfo["labelingInfo"] = new JsonArray([.. labels
                .Where(label => !StyleReferences(label, withheld))
                .Select(label => label?.DeepClone())]);
        }

        return drawingInfo.ToJsonString();
    }

    // A rule filtered on a withheld field is dropped; a symbolizer reading one (a label, a rotation) is dropped from its rule.
    // A rule named after a withheld style layer is dropped even when SLD could not carry the layer's filter.
    public static string WithoutWithheldSld(string sld, IReadOnlySet<string> withheld, IReadOnlySet<string>? withheldRuleNames = null)
    {
        ArgumentNullException.ThrowIfNull(withheld);
        if (withheld.Count == 0)
        {
            return sld;
        }

        if (TryParseSecureSld(sld) is not { } document)
        {
            return EmptySldStyle;
        }

        var referencing = document.Descendants()
            .Where(element => SldElementReferences(element, withheld))
            .Select(RemovalTarget)
            .Concat(document.Descendants().Where(element => IsRuleNamed(element, withheldRuleNames)))
            .Distinct()
            .ToArray();
        foreach (var element in referencing.Where(element => !element.Ancestors().Any(referencing.Contains)))
        {
            element.Remove();
        }

        var body = OutputXmlWriter.SerializeDocument(document);
        return document.Declaration is { } declaration ? declaration + body : body;
    }

    private static XDocument? TryParseSecureSld(string sld)
    {
        if (string.IsNullOrWhiteSpace(sld) || sld.Length > MaxSldCharacters)
        {
            return null;
        }

        try
        {
            if (!HasBoundedElementDepth(sld))
            {
                return null;
            }

            return SecureXmlDocumentParser.Parse(sld, LoadOptions.PreserveWhitespace);
        }
        catch (XmlException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static bool HasBoundedElementDepth(string xml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = MaxSldCharacters
        };

        using var stringReader = new StringReader(xml);
        using var reader = XmlReader.Create(stringReader, settings);
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.Depth > MaxSldElementDepth)
            {
                return false;
            }
        }

        return true;
    }

    // GSR metadata rule: a field-reference property naming the field, or an Arcade, label, template or SQL where reference.
    public static bool NamesWithheldField(string? propertyName, string value, IReadOnlySet<string> withheld)
    {
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(withheld);
        if (propertyName is not null
            && FieldReferenceProperties.Contains(propertyName)
            && withheld.Contains(value.Trim()))
        {
            return true;
        }

        var pattern = string.Equals(propertyName, "where", StringComparison.OrdinalIgnoreCase)
            ? SqlIdentifier()
            : ExpressionFieldReference();
        return pattern.Matches(value).Any(match => withheld.Contains(match.Groups["name"].Value.Trim()));
    }

    private static JsonNode? TryParse(string json)
    {
        try
        {
            return JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            // A stored document that is not JSON is served by the caller's own fallback, never as written.
            return null;
        }
    }

    private static bool SldElementReferences(XElement element, IReadOnlySet<string> withheld)
        => element.Name.LocalName == "PropertyName"
            ? withheld.Contains(element.Value.Trim())
            : !element.HasElements && NamesWithheldField(null, element.Value, withheld);

    private static bool IsRuleNamed(XElement element, IReadOnlySet<string>? names)
        => names is { Count: > 0 }
            && element.Name.LocalName == "Rule"
            && element.Elements().Any(child => child.Name.LocalName == "Name" && names.Contains(child.Value));

    private static XElement RemovalTarget(XElement reference)
    {
        var ancestors = reference.Ancestors().ToArray();
        var rule = ancestors.FirstOrDefault(element => element.Name.LocalName == "Rule");
        var symbolizer = ancestors.FirstOrDefault(element => element.Name.LocalName.EndsWith("Symbolizer", StringComparison.Ordinal));
        return symbolizer is not null && rule is not null && symbolizer.Ancestors().Contains(rule)
            ? symbolizer
            : rule ?? reference;
    }

    private static JsonObject WithoutReferencingProperties(JsonObject layer, IReadOnlySet<string> withheld)
    {
        foreach (var styled in MapLibreStyledProperties.Select(name => layer[name]).OfType<JsonObject>())
        {
            RemoveReferencing(styled, withheld);
        }

        return layer;
    }

    private static void RemoveReferencing(JsonObject properties, IReadOnlySet<string> withheld)
    {
        var referencing = properties
            .Where(property => property.Key != MapLibreVisibilityProperty && StyleReferences(property.Value, withheld))
            .Select(property => property.Key)
            .ToArray();
        foreach (var name in referencing)
        {
            properties.Remove(name);
        }
    }

    private static bool StyleReferences(JsonNode? node, IReadOnlySet<string> withheld, string? propertyName = null) => node switch
    {
        JsonObject value => value.Any(property => StyleReferences(property.Value, withheld, property.Key)),
        JsonArray items => items.Any(item => StyleReferences(item, withheld, propertyName)),
        JsonValue value when value.TryGetValue<string>(out var text)
            => withheld.Contains(text.Trim()) || NamesWithheldField(propertyName, text, withheld),
        _ => false,
    };

    // Arcade ($feature.name, $feature["name"], DomainName($feature, "name")), label ([name]) and template ({name}) references.
    [GeneratedRegex(
        """\$feature\.(?<name>[A-Za-z_]\w*)|\$feature\[\s*["'](?<name>[^"']+)["']\s*\]|\$feature\s*,\s*["'](?<name>[^"']+)["']|\[(?<name>[^\[\]]+)\]|\{(?<name>[^{}]+)\}""",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 100)]
    private static partial Regex ExpressionFieldReference();

    [GeneratedRegex("""(?<name>[A-Za-z_]\w*)""", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 100)]
    private static partial Regex SqlIdentifier();
}
