// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.AttributeRules;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Core.Tests.Features;

public sealed class AuditWave3bCoreEditHardeningTests
{
    [UnitTest]
    public void RequestSecretReference_RejectsTraversalAndEnforcesPrefixBoundary()
    {
        RequestSecretReference.TryParse("vault:partners/acme/../prod/root-db", out _).Should().BeFalse();
        RequestSecretReference.TryParse("vault:partners/acme/%2e%2e/prod/root-db", out _).Should().BeFalse();
        RequestSecretReference.TryParse("vault:partners/acme/%2E%2E/prod/root-db", out _).Should().BeFalse();

        var inner = Substitute.For<IConnectionSecretResolver>();
        inner.GetSupportedProviders().Returns(["aws", "vault", "env"]);
        var resolver = new RequestSecretReferenceResolver(
            inner,
            new RequestSecretReferenceOptions
            {
                AllowedSecretReferencePrefixes = ["aws:partners/acme", "vault:partners/acme/"],
                AllowedEnvironmentVariablePrefixes = ["", "APP_"],
            },
            NullLogger<RequestSecretReferenceResolver>.Instance);

        resolver.Evaluate("aws:partners/acme").IsPermitted.Should().BeTrue();
        resolver.Evaluate("aws:partners/acme/db").IsPermitted.Should().BeTrue();
        resolver.Evaluate("aws:partners/acme-admin/master-key").IsPermitted.Should().BeFalse();
        resolver.Evaluate("vault:partners/acme/../prod/root-db").IsPermitted.Should().BeFalse();
        resolver.Evaluate("env:AWS_SECRET_ACCESS_KEY").IsPermitted.Should().BeFalse();
        resolver.Evaluate("env:APP_TOKEN").IsPermitted.Should().BeTrue();
    }

    [UnitTest]
    public void RequestSecretDestinationBinding_EnforcesSegmentBoundary()
    {
        var binding = new RequestSecretDestinationBinding
        {
            ReferencePrefix = "aws:partners/acme",
            Destinations = ["https://api.example.com"],
        };

        RequestSecretReference.TryParse("aws:partners/acme/key", out var sameSegment).Should().BeTrue();
        RequestSecretReference.TryParse("aws:partners/acme-admin/key", out var siblingPrefix).Should().BeTrue();

        binding.Covers(sameSegment).Should().BeTrue();
        binding.Covers(siblingPrefix).Should().BeFalse();
    }

    [UnitTheory]
    [InlineData("$feature.a / $feature.b", MetadataV2AttributeRuleType.Constraint)]
    [InlineData("$feature.missing > 0", MetadataV2AttributeRuleType.Constraint)]
    [InlineData("$feature.missing > 0", MetadataV2AttributeRuleType.Validation)]
    [InlineData("$feature.a / $feature.b > 1", MetadataV2AttributeRuleType.Exclusion)]
    public void AttributeRuleEngine_RuntimeEvaluationError_FailsClosed(string expression, MetadataV2AttributeRuleType type)
    {
        var sink = Substitute.For<IUnsupportedExpressionSink>();
        var rule = new MetadataV2AttributeRule
        {
            Name = "rule",
            Type = type,
            ScriptExpression = expression,
            ErrorMessage = "failed",
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "r", Name = "r" },
            AttributeRules = [rule],
        };
        var attributes = new Dictionary<string, object?> { ["a"] = 10, ["b"] = 0, ["missing"] = null };

        var result = AttributeRuleEngine.Apply(resource, attributes, AttributeRuleEditEvent.Insert, sink);

        result.IsValid.Should().BeFalse();
        result.Violations.Should().ContainSingle();
        sink.DidNotReceiveWithAnyArgs().OnUnsupported(default!, default!);
    }

    [UnitTest]
    public void AttributeMutationPolicy_ProtectedFieldNames_IncludesHiddenFields()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "r", Name = "r" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "visible", Type = MetadataV2FieldType.String, Editable = true, Hidden = false },
                new MetadataV2Field { Name = "secret_col", Type = MetadataV2FieldType.String, Editable = true, Hidden = true },
            ],
        };

        AttributeMutationPolicy.ProtectedFieldNames(resource).Should().Contain("secret_col").And.NotContain("visible");
    }

    [UnitTest]
    public void FeatureEditGate_EffectiveAttributes_RespectsExplicitRemovalsAndReplaceMode()
    {
        var stored = new Dictionary<long, Feature>
        {
            [5] = Feature.Create(5, null, ImmutableDictionary<string, object?>.Empty
                .Add("a", "old-a").Add("b", "old-b").Add("hidden", "keep")),
        };

        var patchFeature = Feature.Create(5, null, ImmutableDictionary<string, object?>.Empty) with
        {
            ExplicitAttributeRemovals = ["a"],
            PreserveOmittedMaskedAttributes = true,
        };
        var patched = FeatureEditGate.EffectiveAttributes(
            new FeatureEditRow(FeatureEditOperationKind.Update, 0) { ObjectId = 5, Feature = patchFeature }, stored);
        patched.Should().NotContainKey("a").And.Contain("b", "old-b");

        var replaceFeature = Feature.Create(5, null, ImmutableDictionary<string, object?>.Empty.Add("a", "new-a")) with
        {
            PreserveOmittedMaskedAttributes = false,
            PreservedAttributeNames = ["hidden"],
        };
        var replaced = FeatureEditGate.EffectiveAttributes(
            new FeatureEditRow(FeatureEditOperationKind.Update, 0) { ObjectId = 5, Feature = replaceFeature }, stored);
        replaced.Should().Contain("a", "new-a").And.Contain("hidden", "keep").And.NotContainKey("b");
    }

    [UnitTest]
    public void FeatureEditGate_UpdateAndDeleteSameTargetWithAttributeRules_RejectsBothRows()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "r", Name = "r" },
            SchemaFields = [new MetadataV2Field { Name = "qty", Type = MetadataV2FieldType.Integer }],
            AttributeRules = [new MetadataV2AttributeRule { Name = "pos", Type = MetadataV2AttributeRuleType.Constraint, ScriptExpression = "$feature.qty > 0" }],
        };
        var u1 = Feature.Create(9, null, ImmutableDictionary<string, object?>.Empty.Add("qty", 1));

        var prepared = FeatureEditGate.ApplyAttributeRules(
            new FeatureEditCheck(resource, new("r", 0), FeatureEditBatch.Create(updates: [u1], deletes: [9])));

        prepared.Rejections.Should().HaveCount(2);
    }

    [UnitTest]
    public void SubtypeDomainValidator_RevalidatesRetainedFieldRevertingToBaseDomain()
    {
        var resource = PipeResourceWithOverrideAndBase();
        var attrs = new Dictionary<string, object?> { ["pipe_type"] = 2, ["material"] = "Y" };

        SubtypeDomainValidator.Validate(resource, attrs).Should().NotBeNull();
    }

    [UnitTest]
    public void ContingentValueValidator_HandlesCaseMismatchedKeysAndRejectsNullMatchingEmptyString()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "r", Name = "r" },
            Subtypes = new MetadataV2Subtypes { SubtypeField = "kind", Subtypes = [] },
            ContingentValueGroups =
            [
                new MetadataV2ContingentValueGroup
                {
                    Name = "g",
                    Restrictive = true,
                    Fields = ["status"],
                    ContingentValues =
                    [
                        new MetadataV2ContingentValue
                        {
                            SubtypeCode = JsonSerializer.SerializeToElement(1),
                            Values = new Dictionary<string, MetadataV2ContingentFieldValue>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["status"] = new() { Type = "code", Code = JsonSerializer.SerializeToElement("ok") },
                            },
                        },
                    ],
                },
            ],
        };

        ContingentValueValidator.Validate(resource, new Dictionary<string, object?> { ["KIND"] = 1, ["STATUS"] = "bad" })
            .IsValid.Should().BeFalse();
        ContingentValueValidator.JsonElementMatches(null, JsonSerializer.SerializeToElement("")).Should().BeFalse();
    }

    [UnitTest]
    public void PermanentFilterResolver_NullFilterServiceWithPermanentFilter_Throws()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "r", Name = "r" },
            PermanentFilter = new MetadataV2PermanentFilter { Language = MetadataV2PermanentFilterLanguages.GeoServicesSql, Expression = "tenant = 'a'" },
        };

        var act = () => PermanentFilterResolver.Resolve(resource, filterExpressionService: null);

        act.Should().Throw<InvalidOperationException>();
    }

    [UnitTest]
    public void NonPostgresObjectIdConstraintNormalizer_IsNoOpWhere_RejectsUnbalancedAndStaysLinear()
    {
        NonPostgresObjectIdConstraintNormalizer.IsNoOpWhere("1=1").Should().BeTrue();
        NonPostgresObjectIdConstraintNormalizer.IsNoOpWhere("((1 = 1) AND (TRUE))").Should().BeTrue();
        NonPostgresObjectIdConstraintNormalizer.IsNoOpWhere("(((1=1").Should().BeFalse();
        NonPostgresObjectIdConstraintNormalizer.IsNoOpWhere("1=1))").Should().BeFalse();

        var hostile = new string('(', 45) + "x";
        var sw = Stopwatch.StartNew();
        NonPostgresObjectIdConstraintNormalizer.IsNoOpWhere(hostile).Should().BeFalse();
        sw.Stop();
        sw.ElapsedMilliseconds.Should().BeLessThan(100);
    }

    private static MetadataV2Object PipeResourceWithOverrideAndBase() => new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "pipes", Name = "pipes" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "pipe_type", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "material", Type = MetadataV2FieldType.String, Domain = CodedDomain("X") },
        ],
        Subtypes = new MetadataV2Subtypes
        {
            SubtypeField = "pipe_type",
            Subtypes =
            [
                new MetadataV2Subtype
                {
                    Code = JsonSerializer.SerializeToElement(1),
                    Name = "Override",
                    FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["material"] = new() { Domain = CodedDomain("Y") },
                    },
                },
                new MetadataV2Subtype { Code = JsonSerializer.SerializeToElement(2), Name = "Base" },
            ],
        },
    };

    private static MetadataV2FieldDomain CodedDomain(string code) => new()
    {
        Type = "codedValue",
        CodedValues = [new MetadataV2CodedValue { Code = JsonSerializer.SerializeToElement(code), Name = code }],
    };
}
