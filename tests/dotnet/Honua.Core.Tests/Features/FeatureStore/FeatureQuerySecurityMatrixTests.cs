// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Queries.Filters;

namespace Honua.Core.Tests.Features.FeatureStore;

public sealed class FeatureQuerySecurityMatrixTests
{
    public static IEnumerable<object[]> MaskedQueryCases()
    {
        yield return ["primary where", new FeatureQuery { Where = "secret = 1" }];
        yield return ["public object IDs", new FeatureQuery
        {
            PublicIdAttributeName = "secret",
            ReturnPublicObjectIds = true
        }];
        // OGC CQL2 is translated before it reaches the shared provider seam. These
        // JSONB accessor shapes cover filter and per-field queryable predicates on
        // storage-backed OGC Features resources.
        yield return ["OGC CQL2 text filter", new FeatureQuery
        {
            SqlFilter = new SqlFragment("\"attributes\" ->> 'secret' LIKE @p0", ["1%"])
        }];
        yield return ["OGC CQL2 JSON numeric filter", new FeatureQuery
        {
            SqlFilter = new SqlFragment(
                "NULLIF(\"attributes\" ->> 'secret', '')::integer >= @p0",
                [100])
        }];
        yield return ["OGC queryable parameter", new FeatureQuery
        {
            SqlFilter = new SqlFragment("\"attributes\" ->> 'secret' = @p0", ["classified"])
        }];
        yield return ["outStatistics", new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Max,
                OnStatisticField = "secret",
                OutStatisticFieldName = "max_secret"
            })
        }];
        yield return ["groupBy", new FeatureQuery
        {
            GroupByFields = ImmutableArray.Create("secret")
        }];
        yield return ["having", new FeatureQuery
        {
            Having = ImmutableArray.Create(new HavingCondition
            {
                StatisticType = StatisticType.Count,
                OnStatisticField = "secret",
                Operator = HavingComparisonOperator.GreaterThan,
                Value = 0
            })
        }];
        yield return ["orderBy", new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(new OrderByClause("secret"))
        }];
        yield return ["OGC sortby", new FeatureQuery
        {
            OrderBy = ImmutableArray.Create(new OrderByClause("secret", ascending: false))
        }];
        yield return ["storage mapped statistics", new FeatureQuery
        {
            OutStatistics = ImmutableArray.Create(new StatisticDefinition
            {
                StatisticType = StatisticType.Min,
                OnStatisticField = "secret",
                OutStatisticFieldName = "min_secret"
            })
        }];
        yield return ["related records", new FeatureQuery { Where = "secret = 1" }];
        yield return ["temporal filter", new FeatureQuery
        {
            TemporalFilter = new TemporalFilter
            {
                PropertyName = "secret",
                PropertyType = TemporalPropertyType.DateTime
            }
        }];
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [MemberData(nameof(MaskedQueryCases))]
    public void EveryReadPathRejectsMaskedFieldReferences(string path, FeatureQuery query)
    {
        path.Should().NotBeNullOrWhiteSpace();
        var effectiveQuery = query with
        {
            EnforcedMaskedFields = ImmutableArray.Create("secret")
        };

        var act = () => FeatureQuerySecurity.Validate(effectiveQuery);

        act.Should().Throw<ArgumentException>().WithMessage("*secret*");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("outStatistics")]
    [InlineData("summary")]
    public void H3ReadPathRejectsMaskedFieldReferences(string path)
    {
        var query = new FeatureQuery
        {
            EnforcedMaskedFields = ImmutableArray.Create("secret")
        };
        var h3 = path == "outStatistics"
            ? new H3AggregationQuery
            {
                Resolution = 5,
                OutStatistics = ImmutableArray.Create(new StatisticDefinition
                {
                    StatisticType = StatisticType.Count,
                    OnStatisticField = "secret",
                    OutStatisticFieldName = "count_secret"
                })
            }
            : new H3AggregationQuery
            {
                Resolution = 5,
                SummaryDefinitions = ImmutableArray.Create(new SpatialAggregationSummaryDefinition
                {
                    Id = "secret_summary",
                    Kind = SpatialAggregationSummaryKind.Max,
                    Field = "secret"
                })
            };

        var act = () => FeatureQuerySecurity.ValidateH3(query, h3);

        act.Should().Throw<ArgumentException>().WithMessage("*secret*");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("numeric bins")]
    [InlineData("date bins")]
    public void BinReadPathsRejectMaskedFieldReferences(string path)
    {
        var query = new FeatureQuery { EnforcedMaskedFields = ["secret"] };
        Action act = path == "numeric bins"
            ? () => FeatureQuerySecurity.ValidateBins(query, new BinDefinition
            {
                Type = BinType.Classification,
                Field = "secret"
            })
            : () => FeatureQuerySecurity.ValidateDateBins(query, new DateBinDefinition
            {
                BinField = "secret"
            });

        act.Should().Throw<ArgumentException>().WithMessage("*secret*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void CollectFieldReferencesReturnsEveryFieldWhateverConsumesIt()
    {
        var negatedLike = new UnaryExpression(
            UnaryOperator.Not,
            new BinaryExpression(new PropertyReference("pattern"), BinaryOperator.Like, new Literal("x%", LiteralType.Text)));
        var membership = new BinaryExpression(
            new PropertyReference("member"),
            BinaryOperator.In,
            new ValueList([new FunctionCall("upper", [new PropertyReference("argument")])]));

        var fields = FeatureQuerySecurity.CollectFieldReferences(
            new BinaryExpression(negatedLike, BinaryOperator.And, membership));

        fields.Should().BeEquivalentTo("pattern", "member", "argument");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void JsonAccessorMatrixMatchesTheCompleteAttributeKey()
    {
        var masked = new FeatureQuery
        {
            EnforcedMaskedFields = ["secret"],
            Where = "attributes ->> 'secretary' = 'x'"
        };

        var act = () => FeatureQuerySecurity.Validate(masked);

        act.Should().NotThrow();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("owner", "alice", "alice", false, true)]
    [InlineData("other owner", "alice", "bob", false, false)]
    [InlineData("legacy row", null, "alice", false, false)]
    [InlineData("admin override", "alice", "bob", true, true)]
    public void ReplicaOwnershipMatrixEnforcesOwnerPolicy(
        string path,
        string? ownerId,
        string? principalId,
        bool isAdmin,
        bool expected)
    {
        path.Should().NotBeNullOrWhiteSpace();

        ReplicaSecurity.CanAccess(ownerId, principalId, isAdmin).Should().Be(expected);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("alice", "alice")]
    [InlineData("alice", "ALICE")]
    public void ReplicaStrictOwnerPolicyMatchesSameIdentityIgnoringCase(
        string ownerId,
        string principalId)
    {
        ReplicaSecurity.IsOwner(ownerId, principalId).Should().BeTrue();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("alice", "bob")]
    [InlineData(null, "alice")]
    [InlineData("", "alice")]
    [InlineData("   ", "alice")]
    [InlineData("alice", null)]
    [InlineData("alice", "")]
    [InlineData("alice", "   ")]
    public void ReplicaStrictOwnerPolicyRejectsMissingOrDifferentIdentity(
        string? ownerId,
        string? principalId)
    {
        ReplicaSecurity.IsOwner(ownerId, principalId).Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ReplicaChangeMatrixFiltersCurrentRowsAndFailsClosedForDeletes()
    {
        var changes = new[]
        {
            NewChange(1, FeatureChangeOperation.Insert),
            NewChange(2, FeatureChangeOperation.Update),
            NewChange(3, FeatureChangeOperation.Delete)
        };

        var filtered = ReplicaSecurity.FilterChangeIds(
            changes,
            new HashSet<long> { 1 },
            suppressDeletes: true);

        filtered.InsertIds.Should().Equal(1);
        filtered.UpdateIds.Should().BeEmpty();
        filtered.DeleteIds.Should().BeEmpty();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void ReplicaChangeMatrixClassifiesUpdatesAndDeletesFromThePreChangeImage()
    {
        // Ids 1-4: updates (before, now) = (in, in), (out, in), (in, out), (out, out).
        // Ids 5-6: deletes visible / not visible before. Id 7: an insert and id 8 an update without a
        // recorded image are left to the current-state classification.
        var changes = new[]
        {
            NewChange(1, FeatureChangeOperation.Update, preImageChangeId: 101),
            NewChange(2, FeatureChangeOperation.Update, preImageChangeId: 102),
            NewChange(3, FeatureChangeOperation.Update, preImageChangeId: 103),
            NewChange(4, FeatureChangeOperation.Update, preImageChangeId: 104),
            NewChange(5, FeatureChangeOperation.Delete, preImageChangeId: 105),
            NewChange(6, FeatureChangeOperation.Delete, preImageChangeId: 106),
            NewChange(7, FeatureChangeOperation.Insert),
            NewChange(8, FeatureChangeOperation.Update)
        };

        var classified = ReplicaSecurity.ClassifyWithPreChangeImage(
            changes,
            visibleCurrentIds: new HashSet<long> { 1, 2, 7, 8 },
            visibleBeforeIds: new HashSet<long> { 1, 3, 5, 8 });

        classified.InsertIds.Should().Equal(2);
        classified.UpdateIds.Should().Equal(1);
        classified.DeleteIds.Should().Equal(3, 5);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhereExceedingMaxFilterTextLength_ThrowsArgumentException()
    {
        var query = new FeatureQuery
        {
            Where = "name = '" + new string('a', FilterParserGuard.MaxFilterTextLength) + "'",
            EnforcedMaskedFields = ImmutableArray.Create("secret")
        };

        var act = () => FeatureQuerySecurity.Validate(query);

        act.Should().Throw<ArgumentException>()
            .WithMessage($"*maximum length of {FilterParserGuard.MaxFilterTextLength}*");
    }

    private static FeatureChange NewChange(long objectId, FeatureChangeOperation operation, long? preImageChangeId = null)
        => new()
        {
            ChangeId = objectId,
            Generation = objectId,
            LayerId = 1,
            ObjectId = objectId,
            Operation = operation,
            ChangedAt = DateTimeOffset.UtcNow,
            PreImageChangeId = preImageChangeId
        };
}
