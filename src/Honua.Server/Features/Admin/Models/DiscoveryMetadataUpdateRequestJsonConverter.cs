// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace Honua.Server.Features.Admin.Models;

public sealed class DiscoveryMetadataUpdateRequestJsonConverter : JsonConverter<DiscoveryMetadataUpdateRequest>
{
    public override DiscoveryMetadataUpdateRequest Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var document = JsonDocument.ParseValue(ref reader);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new JsonException("A discovery metadata object with an etag is required.");
        }

        var fields = new Dictionary<string, JsonElement>(options.PropertyNameCaseInsensitive
            ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var property in root.EnumerateObject())
        {
            fields[property.Name] = property.Value;
        }
        if (!fields.TryGetValue("etag", out var etag) || etag.ValueKind != JsonValueKind.String)
        {
            throw new JsonException("A discovery metadata etag string is required.");
        }

        var context = new DiscoveryMetadataJsonContext(new JsonSerializerOptions(options));
        var request = new DiscoveryMetadataUpdateRequest
        {
            Etag = etag.GetString()!,
        };
        request = ReadCoreFields(fields, request, context);
        request = ReadDescriptiveFields(fields, request, context);
        return ReadGovernanceFields(fields, request, context);
    }

    private static DiscoveryMetadataUpdateRequest ReadCoreFields(
        Dictionary<string, JsonElement> fields,
        DiscoveryMetadataUpdateRequest request,
        DiscoveryMetadataJsonContext context)
    {
        if (fields.TryGetValue("title", out var title))
        {
            request = request with { Title = DeserializeField(title, context.String) };
        }
        if (fields.TryGetValue("description", out var description))
        {
            request = request with { Description = DeserializeField(description, context.String) };
        }
        if (fields.TryGetValue("keywords", out var keywords))
        {
            request = request with { Keywords = DeserializeField(keywords, context.StringArray) };
        }
        if (fields.TryGetValue("customFields", out var customFields))
        {
            request = request with
            {
                CustomFields = DeserializeField(customFields, context.IReadOnlyDictionaryStringJsonElement),
            };
        }
        return request;
    }

    private static DiscoveryMetadataUpdateRequest ReadDescriptiveFields(
        Dictionary<string, JsonElement> fields,
        DiscoveryMetadataUpdateRequest request,
        DiscoveryMetadataJsonContext context)
    {
        if (fields.TryGetValue("themes", out var themes))
        {
            request = request with { Themes = DeserializeField(themes, context.StringArray) };
        }
        if (fields.TryGetValue("language", out var language))
        {
            request = request with { Language = DeserializeField(language, context.String) };
        }
        if (fields.TryGetValue("license", out var license))
        {
            request = request with { License = DeserializeField(license, context.String) };
        }
        if (fields.TryGetValue("attribution", out var attribution))
        {
            request = request with { Attribution = DeserializeField(attribution, context.String) };
        }
        return request;
    }

    private static DiscoveryMetadataUpdateRequest ReadGovernanceFields(
        Dictionary<string, JsonElement> fields,
        DiscoveryMetadataUpdateRequest request,
        DiscoveryMetadataJsonContext context)
    {
        if (fields.TryGetValue("publisher", out var publisher))
        {
            request = request with { Publisher = DeserializeField(publisher, context.String) };
        }
        if (fields.TryGetValue("contactPoint", out var contactPoint))
        {
            request = request with { ContactPoint = DeserializeField(contactPoint, context.DiscoveryContactPoint) };
        }
        if (fields.TryGetValue("fees", out var fees))
        {
            request = request with { Fees = DeserializeField(fees, context.String) };
        }
        if (fields.TryGetValue("accessConstraints", out var accessConstraints))
        {
            request = request with { AccessConstraints = DeserializeField(accessConstraints, context.String) };
        }
        if (fields.TryGetValue("links", out var links))
        {
            request = request with { Links = DeserializeField(links, context.MetadataV2LinkArray) };
        }
        return request;
    }

    private static T? DeserializeField<T>(JsonElement value, JsonTypeInfo<T> typeInfo) =>
        value.Deserialize(typeInfo);

    public override void Write(Utf8JsonWriter writer, DiscoveryMetadataUpdateRequest value, JsonSerializerOptions options)
    {
        var context = DiscoveryMetadataJsonContext.Default;
        writer.WriteStartObject();
        writer.WriteString("etag", value.Etag);
        if (value.TitleSpecified)
        {
            writer.WriteString("title", value.Title);
        }
        if (value.DescriptionSpecified)
        {
            writer.WriteString("description", value.Description);
        }
        if (value.KeywordsSpecified)
        {
            writer.WritePropertyName("keywords");
            JsonSerializer.Serialize(writer, value.Keywords, context.StringArray);
        }
        if (value.CustomFields is not null)
        {
            writer.WritePropertyName("customFields");
            JsonSerializer.Serialize(writer, value.CustomFields, context.IReadOnlyDictionaryStringJsonElement);
        }
        WriteDescriptiveFields(writer, value, context);
        WriteGovernanceFields(writer, value, context);
        writer.WriteEndObject();
    }

    private static void WriteDescriptiveFields(
        Utf8JsonWriter writer,
        DiscoveryMetadataUpdateRequest value,
        DiscoveryMetadataJsonContext context)
    {
        if (value.HasThemes)
        {
            writer.WritePropertyName("themes");
            JsonSerializer.Serialize(writer, value.Themes, context.StringArray);
        }
        if (value.HasLanguage)
        {
            writer.WriteString("language", value.Language);
        }
        if (value.HasLicense)
        {
            writer.WriteString("license", value.License);
        }
        if (value.HasAttribution)
        {
            writer.WriteString("attribution", value.Attribution);
        }
    }

    private static void WriteGovernanceFields(
        Utf8JsonWriter writer,
        DiscoveryMetadataUpdateRequest value,
        DiscoveryMetadataJsonContext context)
    {
        if (value.HasPublisher)
        {
            writer.WriteString("publisher", value.Publisher);
        }
        if (value.HasContactPoint)
        {
            writer.WritePropertyName("contactPoint");
            JsonSerializer.Serialize(writer, value.ContactPoint, context.DiscoveryContactPoint);
        }
        if (value.HasFees)
        {
            writer.WriteString("fees", value.Fees);
        }
        if (value.HasAccessConstraints)
        {
            writer.WriteString("accessConstraints", value.AccessConstraints);
        }
        if (value.HasLinks)
        {
            writer.WritePropertyName("links");
            JsonSerializer.Serialize(writer, value.Links, context.MetadataV2LinkArray);
        }
    }
}
