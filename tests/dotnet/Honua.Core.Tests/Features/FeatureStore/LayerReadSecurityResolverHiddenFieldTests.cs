// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed class LayerReadSecurityResolverHiddenFieldTests
{
    private const int StorageLayerId = 19;

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ApplyAsync_EmptyEnforcedMaskedFields_StillUnionsHiddenSchemaFieldsAndSourceColumns()
    {
        var resource = CreateHiddenFieldResource();
        var resolver = new LayerReadSecurityResolver(
            new FixedGraphProvider(BuildSnapshot(resource, [])),
            filterExpressionService: null,
            rlsFilterSource: null,
            fieldMaskSource: null);
        var query = new FeatureQuery { EnforcedMaskedFields = ImmutableArray<string>.Empty };

        var applied = await resolver.ApplyAsync(resource, query, CancellationToken.None);

        applied.EnforcedMaskedFields.Should().NotBeNull();
        applied.EnforcedMaskedFields!.Value.Should().BeEquivalentTo(["internal_notes", "raw_internal_notes"]);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("internal_notes")]
    [InlineData("raw_internal_notes")]
    public async Task ApplyAsync_PrePopulatedEnforcedMaskedFields_RejectsOrderByOnHiddenSchemaField(string orderField)
    {
        var resource = CreateHiddenFieldResource();
        var resolver = new LayerReadSecurityResolver(
            new FixedGraphProvider(BuildSnapshot(resource, [])),
            filterExpressionService: null,
            rlsFilterSource: null,
            fieldMaskSource: null);
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = ["policy_secret"],
            OrderBy = [new OrderByClause(orderField, ascending: true)],
        };

        var act = () => resolver.ApplyAsync(resource, query, CancellationToken.None);

        await act.Should().ThrowAsync<MaskedFieldReferenceException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ApplyAsync_PrePopulatedEnforcedMaskedFields_PreservesExistingMasksAndUnionsHiddenFields()
    {
        var resource = CreateHiddenFieldResource();
        var resolver = new LayerReadSecurityResolver(
            new FixedGraphProvider(BuildSnapshot(resource, [])),
            filterExpressionService: null,
            rlsFilterSource: null,
            fieldMaskSource: null);
        var query = new FeatureQuery { EnforcedMaskedFields = ["policy_secret"] };

        var applied = await resolver.ApplyAsync(resource, query, CancellationToken.None);

        applied.EnforcedMaskedFields.Should().NotBeNull();
        applied.EnforcedMaskedFields!.Value.Should().BeEquivalentTo(
            ["policy_secret", "internal_notes", "raw_internal_notes"]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ApplyAsync_PrePopulatedEnforcedMaskedFields_DoesNotExpandCallerMaskToShadowedPublishedField()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-shadow", Name = "shadowed_items" },
            Type = MetadataV2ObjectType.FeatureDataset,
            StorageBindingIds = ["binding-hidden"],
            SchemaFields =
            [
                new MetadataV2Field { Name = "staff_priority", SourceColumn = "priority", Type = MetadataV2FieldType.Integer },
                new MetadataV2Field { Name = "priority", SourceColumn = "display_priority", Type = MetadataV2FieldType.Integer },
            ],
        };
        var resolver = new LayerReadSecurityResolver(
            new FixedGraphProvider(BuildSnapshot(resource, [])),
            filterExpressionService: null,
            rlsFilterSource: null,
            fieldMaskSource: null);
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = ["staff_priority"],
            OrderBy = [new OrderByClause("priority", ascending: true)],
        };

        var applied = await resolver.ApplyAsync(resource, query, CancellationToken.None);

        applied.EnforcedMaskedFields.Should().NotBeNull();
        applied.EnforcedMaskedFields!.Value.Should().BeEquivalentTo(["staff_priority"]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ApplyAsync_PolicyMaskOnFieldWhoseSourceColumnShadowsVisiblePublishedField_DoesNotMaskVisibleField()
    {
        var resource = CreateShadowedSourceColumnResource();
        var resolver = new LayerReadSecurityResolver(
            new FixedGraphProvider(BuildSnapshot(resource, [])),
            filterExpressionService: null,
            rlsFilterSource: null,
            fieldMaskSource: new FixedFieldMaskSource(["staff_priority", "secret_note"]));
        var query = new FeatureQuery
        {
            OrderBy = [new OrderByClause("priority", ascending: true)],
        };

        var applied = await resolver.ApplyAsync(resource, query, CancellationToken.None);

        applied.EnforcedMaskedFields.Should().NotBeNull();
        applied.EnforcedMaskedFields!.Value.Should().BeEquivalentTo(
            ["staff_priority", "secret_note", "raw_secret_note"]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ApplyAsync_HiddenFieldWhoseSourceColumnShadowsVisiblePublishedField_DoesNotMaskVisibleField()
    {
        var baseResource = CreateShadowedSourceColumnResource();
        var resource = baseResource with
        {
            SchemaFields =
            [
                .. baseResource.SchemaFields.Select(field =>
                    field.Name == "staff_priority" ? field with { Hidden = true } : field)
            ]
        };
        var resolver = new LayerReadSecurityResolver(
            new FixedGraphProvider(BuildSnapshot(resource, [])),
            filterExpressionService: null,
            rlsFilterSource: null,
            fieldMaskSource: null);
        var query = new FeatureQuery
        {
            OrderBy = [new OrderByClause("priority", ascending: true)],
        };

        var applied = await resolver.ApplyAsync(resource, query, CancellationToken.None);

        applied.EnforcedMaskedFields.Should().NotBeNull();
        applied.EnforcedMaskedFields!.Value.Should().BeEquivalentTo(["staff_priority"]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ApplyAsync_PolicyMaskOnShadowedPublishedField_WithholdsUnshadowedSourceColumn()
    {
        var resource = CreateShadowedSourceColumnResource();
        var resolver = new LayerReadSecurityResolver(
            new FixedGraphProvider(BuildSnapshot(resource, [])),
            filterExpressionService: null,
            rlsFilterSource: null,
            fieldMaskSource: new FixedFieldMaskSource(["priority"]));

        var applied = await resolver.ApplyAsync(
            resource,
            new FeatureQuery { OrderBy = [new OrderByClause("staff_priority", ascending: true)] },
            CancellationToken.None);
        applied.EnforcedMaskedFields.Should().NotBeNull();
        applied.EnforcedMaskedFields!.Value.Should().BeEquivalentTo(["priority", "display_priority"]);

        var rejectPublished = () => resolver.ApplyAsync(
            resource,
            new FeatureQuery { OrderBy = [new OrderByClause("priority", ascending: true)] },
            CancellationToken.None);
        var rejectPhysical = () => resolver.ApplyAsync(
            resource,
            new FeatureQuery { OrderBy = [new OrderByClause("display_priority", ascending: true)] },
            CancellationToken.None);
        await rejectPublished.Should().ThrowAsync<MaskedFieldReferenceException>();
        await rejectPhysical.Should().ThrowAsync<MaskedFieldReferenceException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ApplyAsync_PolicyMaskOnUnshadowedPhysicalColumn_WithholdsLogicalFieldWithoutBlockingShadowedPublishedField()
    {
        var resource = CreateShadowedSourceColumnResource();
        var resolver = new LayerReadSecurityResolver(
            new FixedGraphProvider(BuildSnapshot(resource, [])),
            filterExpressionService: null,
            rlsFilterSource: null,
            fieldMaskSource: new FixedFieldMaskSource(["staff_priority", "raw_secret_note"]));

        var applied = await resolver.ApplyAsync(
            resource,
            new FeatureQuery { OrderBy = [new OrderByClause("priority", ascending: true)] },
            CancellationToken.None);

        applied.EnforcedMaskedFields.Should().NotBeNull();
        applied.EnforcedMaskedFields!.Value.Should().BeEquivalentTo(
            ["staff_priority", "raw_secret_note", "secret_note"]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ResolveEnforcedSqlFilterForOnlyLayerAsync_AppliesSingleLayerAndFailsClosedWhenAmbiguous()
    {
        var resource = CreateHiddenFieldResource();
        var first = CreatePublication("pub-1", "region = 'north'", 0);
        var second = CreatePublication("pub-2", "region = 'south'", 1);
        var filters = new ConstantFilterService();
        var rls = new FixedRlsSource(new SqlFragment("owner = @p0", ["alice"]));

        var singleResolver = new LayerReadSecurityResolver(
            new FixedGraphProvider(BuildSnapshot(resource, [first])),
            filters,
            rls,
            fieldMaskSource: null);
        var single = await singleResolver.ResolveEnforcedSqlFilterForOnlyLayerAsync(StorageLayerId, CancellationToken.None);

        single.Should().NotBeNull();
        single!.Sql.Should().Contain("owner = @p1");
        single.Parameters.Should().Equal("region = 'north'", "alice");

        var ambiguousResolver = new LayerReadSecurityResolver(
            new FixedGraphProvider(BuildSnapshot(resource, [first, second])),
            filters,
            rls,
            fieldMaskSource: null);
        var ambiguous = () => ambiguousResolver.ResolveEnforcedSqlFilterForOnlyLayerAsync(StorageLayerId, CancellationToken.None);
        await ambiguous.Should().ThrowAsync<PublishedLayerNotNamedException>();

        using var scoped = LayerDefinitionFilterScope.Push(second);
        var scopedFilter = await ambiguousResolver.ResolveEnforcedSqlFilterForOnlyLayerAsync(StorageLayerId, CancellationToken.None);
        scopedFilter.Should().NotBeNull();
        scopedFilter!.Parameters.Should().Equal("region = 'south'", "alice");
    }

    private static MetadataV2Object CreateShadowedSourceColumnResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-shadow", Name = "shadowed_items" },
        Type = MetadataV2ObjectType.FeatureDataset,
        StorageBindingIds = ["binding-hidden"],
        SchemaFields =
        [
            new MetadataV2Field { Name = "staff_priority", SourceColumn = "priority", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "priority", SourceColumn = "display_priority", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "secret_note", SourceColumn = "raw_secret_note", Type = MetadataV2FieldType.String },
        ],
    };

    private static MetadataV2Object CreateHiddenFieldResource() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "res-hidden", Name = "hidden_items" },
        Type = MetadataV2ObjectType.FeatureDataset,
        StorageBindingIds = ["binding-hidden"],
        SchemaFields =
        [
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "policy_secret", SourceColumn = "raw_policy_secret", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "internal_notes", SourceColumn = "raw_internal_notes", Type = MetadataV2FieldType.String, Hidden = true },
        ],
    };

    private static MetadataV2Layer CreatePublication(string id, string expression, int layerIndex) => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = id, Name = id },
        ServiceId = "svc-hidden",
        ResourceId = "res-hidden",
        StorageBindingId = "binding-hidden",
        LayerIndex = layerIndex,
        PermanentFilter = new MetadataV2PermanentFilter
        {
            Expression = expression,
            Language = MetadataV2PermanentFilterLanguages.GeoServicesSql,
        },
    };

    private static MetadataV2GraphSnapshot BuildSnapshot(MetadataV2Object resource, MetadataV2Layer[] publications)
    {
        var graph = new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            Services = [new MetadataV2Service { Metadata = new MetadataV2ObjectMetadata { Id = "svc-hidden", Name = "svc" } }],
            Resources = [resource],
            Publications = publications,
            StorageBindings =
            [
                new MetadataV2StorageBinding
                {
                    Metadata = new MetadataV2ObjectMetadata { Id = "binding-hidden", Name = "binding-hidden" },
                    ResourceId = resource.Metadata.Id,
                    StorageType = MetadataV2StorageType.RelationalTable,
                    Locator = "public.hidden_items",
                    StorageLayerId = StorageLayerId,
                },
            ],
        };
        return new MetadataV2GraphSnapshot(graph, "test", DateTimeOffset.UtcNow);
    }

    private sealed class FixedGraphProvider(MetadataV2GraphSnapshot snapshot) : IMetadataV2GraphProvider
    {
        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(snapshot);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(null);
    }

    private sealed class FixedRlsSource(SqlFragment? fragment) : IRowLevelSecurityFilterSource
    {
        public Task<SqlFragment?> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken)
            => Task.FromResult(fragment);
    }

    private sealed class FixedFieldMaskSource(ImmutableArray<string> fields) : IFieldMaskSource
    {
        public Task<ImmutableArray<string>> ResolveAsync(MetadataV2Object resource, CancellationToken cancellationToken)
            => Task.FromResult(fields);
    }

    private sealed class ConstantFilterService : IFilterExpressionService
    {
        public FilterParseResult Parse(FilterLanguage language, string? filterText)
            => FilterParseResult.Success(new PropertyReference(filterText ?? string.Empty));

        public FilterParseResult ParseAndNormalize(FilterLanguage language, string? filterText, MetadataV2Object resource)
            => FilterParseResult.Success(new PropertyReference(filterText ?? string.Empty));

        public FilterExpression Normalize(FilterExpression expression, MetadataV2Object resource)
            => expression;

        public FilterTranslationResult Translate(FilterExpression? expression, MetadataV2Object resource)
        {
            var property = (PropertyReference)expression!;
            return FilterTranslationResult.Success(expression, new SqlFragment("filter_expr = @p0", [property.PropertyName]));
        }
    }
}
