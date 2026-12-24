// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text.Json;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Db.Postgres.Features.Admin;

// The settings operators saved on a layer's fields. A field list rebuilt from the source takes its structure from the
// source and its settings from here. The settings of a field the source dropped wait until the field comes back.
internal sealed record PublishedFieldSettings
{
    private static readonly string[] StructuralRoles = ["id.primary", "geometry.primary"];

    private sealed record ConfiguredField(MetadataV2Field Field)
    {
        public bool HasSavedAlias { get; init; }

        public bool HasSavedDomain { get; init; }

        public bool IsWorthKeeping => HasSavedAlias || HasSavedDomain || Field.Hidden;

        // A domain that only came from the source is the source's to bring back.
        public MetadataV2Field WhenRemoved => HasSavedDomain ? Field : Field with { Domain = null };
    }

    private sealed record FieldMatch(MetadataV2Field Source, ConfiguredField? Configured);

    public IReadOnlyList<LayerFieldConfiguration> Stored { get; init; } = [];

    public IReadOnlyList<MetadataV2Field> Removed { get; init; } = [];

    // Stands in for the published fields of a layer that has no metadata graph resource.
    public IReadOnlyList<MetadataV2Field> StoredFields =>
        [.. Stored.Select(settings => new MetadataV2Field
        {
            Name = settings.Name,
            Alias = settings.Alias,
            Domain = settings.Domain,
            Hidden = settings.Hidden
        })];

    // Every rebuilt field takes the settings it had, or those it had when the source dropped it.
    public CarriedFieldSettings CarryToRebuilt(IReadOnlyList<MetadataV2Field> published, IReadOnlyList<MetadataV2Field> rebuilt)
    {
        var configured = Configured(published);
        var removed = ConfiguredWhenRemoved();
        return Carry(configured, [.. rebuilt.Select(field =>
            new FieldMatch(field, FindFor(field, configured) ?? FindFor(field, removed)))]);
    }

    // Fields that stayed published already have their settings; only a field that comes back takes them from here.
    public CarriedFieldSettings CarryToReturning(IReadOnlyList<MetadataV2Field> published, IReadOnlyList<MetadataV2Field> resynced)
    {
        var configured = Configured(published);
        var removed = ConfiguredWhenRemoved();
        return Carry(configured, [.. resynced.Select(field =>
            new FieldMatch(field, FindFor(field, configured) is null ? FindFor(field, removed) : null))]);
    }

    private CarriedFieldSettings Carry(IReadOnlyList<ConfiguredField> published, IReadOnlyList<FieldMatch> matches)
    {
        var fields = new List<MetadataV2Field>(matches.Count);
        var updates = new List<LayerFieldConfigurationUpdate>();
        var warnings = new List<string>();
        foreach (var (source, configured) in matches)
        {
            if (configured is null)
            {
                fields.Add(source);
                continue;
            }

            var carried = WithSettings(source, configured);
            fields.Add(carried);
            if (configured.IsWorthKeeping)
            {
                updates.Add(new LayerFieldConfigurationUpdate(carried.Name, carried.Alias, carried.Domain, carried.Hidden)
                {
                    KeepsAlias = !configured.HasSavedAlias,
                    KeepsDomain = !configured.HasSavedDomain,
                });
            }

            if (LosesDomain(configured, carried))
            {
                warnings.Add($"The domain of field '{carried.Name}' was removed because the source no longer has it or it does not suit the field's type.");
            }
        }

        return new CarriedFieldSettings(fields, updates, StillRemoved(published, matches)) { Warnings = warnings };
    }

    private MetadataV2Field[] StillRemoved(IReadOnlyList<ConfiguredField> published, IReadOnlyList<FieldMatch> matches)
        => [.. published.Where(field => field.IsWorthKeeping && !IsPublished(field.Field, matches)).Select(static field => field.WhenRemoved)
            .Concat(Removed.Where(field => !IsPublished(field, matches)))
            .DistinctBy(ColumnOf, StringComparer.Ordinal)];

    private static bool IsPublished(MetadataV2Field field, IReadOnlyList<FieldMatch> matches)
        => matches.Any(match => ReferenceEquals(match.Configured?.Field, field)
            || ReadsSameColumn(field, match.Source, StringComparison.Ordinal));

    private IReadOnlyList<ConfiguredField> Configured(IReadOnlyList<MetadataV2Field> published)
        => [.. published.WithStoredSettings(Stored).Select(field => new ConfiguredField(field)
        {
            HasSavedAlias = Stored.ForField(field.Name)?.Alias is { } alias && alias == field.Alias,
            HasSavedDomain = Stored.ForField(field.Name)?.Domain is not null,
        })];

    private IReadOnlyList<ConfiguredField> ConfiguredWhenRemoved()
        => [.. Removed.Select(static field => new ConfiguredField(field)
        {
            HasSavedAlias = true,
            HasSavedDomain = field.Domain is not null,
        })];

    // A column that changed only its letter case is the same field. When several earlier columns differ from it
    // only by case, the one with the narrowest visibility decides.
    private static ConfiguredField? FindFor(MetadataV2Field source, IReadOnlyList<ConfiguredField> candidates)
        => candidates.FirstOrDefault(candidate => ReadsSameColumn(candidate.Field, source, StringComparison.Ordinal))
           ?? candidates
               .Where(candidate => ReadsSameColumn(candidate.Field, source, StringComparison.OrdinalIgnoreCase))
               .OrderByDescending(static candidate => candidate.Field.Hidden)
               .FirstOrDefault();

    // Fields saved before source columns were recorded are known only by their public name.
    private static bool ReadsSameColumn(MetadataV2Field earlier, MetadataV2Field source, StringComparison comparison)
        => ColumnOf(earlier).Equals(ColumnOf(source), comparison)
           || (earlier.SourceColumn is null && earlier.Name.Equals(source.Name, comparison));

    private static string ColumnOf(MetadataV2Field field) => field.SourceColumn ?? field.Name;

    private static MetadataV2Field WithSettings(MetadataV2Field source, ConfiguredField configured)
    {
        var field = configured.Field;
        return field with
        {
            Name = source.Name,
            TypeValue = source.TypeValue,
            Nullable = source.Nullable,
            Length = source.Length,
            Precision = source.Precision,
            Scale = source.Scale,
            SqlType = source.SqlType,
            SourceColumn = source.SourceColumn,
            Title = field.Title is null ? source.Title : KeepUnlessRespelled(field.Title, source.Title),
            Alias = ResolveAlias(source, field),
            Description = field.Description ?? source.Description,
            SemanticRoles = [.. source.SemanticRoles, .. field.SemanticRoles.Except(StructuralRoles, StringComparer.OrdinalIgnoreCase)],
            EditableValue = source.Editable ? field.EditableValue : false,
            DefaultValue = field.Type == source.Type ? field.DefaultValue : source.DefaultValue,
            Domain = ResolveDomain(source, configured),
        };
    }

    private static bool LosesDomain(ConfiguredField configured, MetadataV2Field carried)
        => configured.Field.Domain is { } domain
           && !ReferenceEquals(carried.Domain, domain)
           && (configured.HasSavedDomain || carried.Domain is null);

    // Publishing sets the alias to the title, so an alias that differs from the title was chosen, even by letter case.
    private static string? ResolveAlias(MetadataV2Field source, MetadataV2Field field)
    {
        if (field.Alias != field.Title)
        {
            return field.Alias;
        }

        return field.Alias is null ? source.Alias : KeepUnlessRespelled(field.Alias, source.Alias);
    }

    private static string? KeepUnlessRespelled(string? saved, string? fromSource)
        => string.Equals(saved, fromSource, StringComparison.OrdinalIgnoreCase) ? fromSource : saved;

    // A saved domain replaces the source's; a domain that was only published follows the source's.
    private static MetadataV2FieldDomain? ResolveDomain(MetadataV2Field source, ConfiguredField configured)
    {
        var (field, saved) = (configured.Field, configured.HasSavedDomain ? configured.Field.Domain : null);
        return saved is not null
               && (field.Type == source.Type || field.Type == MetadataV2FieldType.Unknown || SuitsType(saved, source.Type))
            ? saved
            : source.Domain;
    }

    private static bool SuitsType(MetadataV2FieldDomain domain, MetadataV2FieldType type)
    {
        var values = domain.CodedValues.Select(static value => value.Code).Concat(domain.Range ?? []);
        return type switch
        {
            MetadataV2FieldType.Integer => values.All(static value => IsWholeNumber(value, int.MinValue, int.MaxValue)),
            MetadataV2FieldType.BigInteger => values.All(static value => IsWholeNumber(value, long.MinValue, long.MaxValue)),
            MetadataV2FieldType.Double or MetadataV2FieldType.Float or MetadataV2FieldType.Decimal => values.All(IsNumber),
            MetadataV2FieldType.String => domain.Range is null && values.All(static value => value.ValueKind == JsonValueKind.String),
            _ => false,
        };
    }

    private static bool IsWholeNumber(JsonElement value, long minimum, long maximum)
        => decimal.TryParse(NumberText(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
           && decimal.Truncate(number) == number && number >= minimum && number <= maximum;

    private static bool IsNumber(JsonElement value)
        => double.TryParse(NumberText(value), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
           && double.IsFinite(number);

    private static string? NumberText(JsonElement value)
        => value.ValueKind is JsonValueKind.String ? value.GetString() : value.GetRawText();
}

// The fields with their settings, the settings to store beside them, and the fields whose settings still wait.
internal sealed record CarriedFieldSettings(
    IReadOnlyList<MetadataV2Field> Fields,
    IReadOnlyList<LayerFieldConfigurationUpdate> Updates,
    IReadOnlyList<MetadataV2Field> Removed)
{
    public IReadOnlyList<string> Warnings { get; init; } = [];
}
