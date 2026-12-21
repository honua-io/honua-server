// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Spec.Domain;
using Honua.Ai.Grounding.Spec;

namespace Honua.Server.Tests.Features.Grounding.Spec;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class SpecGroundingClarificationChainTests
{
    [Fact]
    public async Task Mutate_BufferMissingUnitAndCrs_CompletesAfterAnsweringBothCards()
    {
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(1, "Zones"));
        var spec = harness.Parse(
            """
            grammar "v1.0"
            source zones { type = "layer", ref = "catalog:layer:1" }
            """);
        var conversation = new Conversation(harness, spec, "buffer zones by 500");

        var unitCard = await conversation.SendAsync(answer: null);
        unitCard.Clarification!.Request.Questions[0].QuestionId.Should().Be("unit.selection");

        var crsCard = await conversation.SendAsync(Answer(
            unitCard.Clarification.Request.IntentId,
            ("unit.selection", ["m"])));
        crsCard.Clarification!.Request.Questions[0].QuestionId.Should().Be("crs.selection");

        var completed = await conversation.SendAsync(Answer(
            crsCard.Clarification.Request.IntentId,
            ("unit.selection", ["m"]),
            ("crs.selection", ["EPSG:3857"])));

        completed.ErrorKind.Should().BeNull(completed.ErrorMessage);
        using var payload = JsonDocument.Parse(completed.Mutation!.NextSpecCanonicalJson);
        var parameters = payload.RootElement.GetProperty("compute")[0].GetProperty("params");
        parameters.GetProperty("distance").GetProperty("unit").GetString().Should().Be("m");
        parameters.GetProperty("crs").GetString().Should().Be("EPSG:3857");
    }

    [Fact]
    public async Task Mutate_OnlyClauseNeedingValueAndColumn_CompletesAfterAnsweringBothCards()
    {
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(
            1,
            "Parcels",
            fields:
            [
                SpecGroundingTestSupport.Field("objectid", MetadataV2FieldType.Integer, nullable: false),
                SpecGroundingTestSupport.Field("zoning", MetadataV2FieldType.String, length: 16),
                SpecGroundingTestSupport.Field("owner", MetadataV2FieldType.String, length: 64)
            ]));
        var spec = harness.Parse(
            """
            grammar "v1.0"
            source parcels { type = "layer", ref = "catalog:layer:1" }
            """);
        var conversation = new Conversation(harness, spec, "only AE or VE");

        var valueCard = await conversation.SendAsync(answer: null);
        valueCard.Clarification!.Request.Questions[0].QuestionId.Should().Be("value.selection");

        var columnCard = await conversation.SendAsync(Answer(
            valueCard.Clarification.Request.IntentId,
            ("value.selection", ["VE"])));
        columnCard.Clarification!.Request.Questions[0].QuestionId.Should().Be("column.selection");

        var completed = await conversation.SendAsync(Answer(
            columnCard.Clarification.Request.IntentId,
            ("value.selection", ["VE"]),
            ("column.selection", ["zoning"])));

        completed.ErrorKind.Should().BeNull(completed.ErrorMessage);
        completed.Mutation!.NextSpec.Scopes.Should().ContainSingle()
            .Which.Where.Should().BeOfType<Cql2Expression>()
            .Which.Cql2Text.Should().Be("zoning = 'VE'");
    }

    [Fact]
    public async Task Mutate_EarlierAnswerResentWithStaleIntent_ReissuesFirstCard()
    {
        using var harness = new SpecGroundingHarness(SpecGroundingTestSupport.CreateLayer(1, "Zones"));
        var spec = harness.Parse(
            """
            grammar "v1.0"
            source zones { type = "layer", ref = "catalog:layer:1" }
            """);
        var conversation = new Conversation(harness, spec, "buffer zones by 500");
        var unitCard = await conversation.SendAsync(answer: null);

        var result = await conversation.SendAsync(Answer(
            "spec-grounding-stale",
            ("unit.selection", ["m"]),
            ("crs.selection", ["EPSG:3857"])));

        result.Mutation.Should().BeNull();
        result.Clarification!.Request.IntentId.Should().Be(unitCard.Clarification!.Request.IntentId);
    }

    private static ClarificationResponse Answer(string intentId, params (string QuestionId, string[] Values)[] answers)
        => new()
        {
            IntentId = intentId,
            Answers = answers.ToDictionary(
                answer => answer.QuestionId,
                answer => (IReadOnlyList<string>)answer.Values,
                StringComparer.Ordinal)
        };

    private sealed record Conversation(SpecGroundingHarness Harness, SpecDocument Spec, string Turn)
    {
        public Task<SpecGroundingResult> SendAsync(ClarificationResponse? answer)
            => Harness.Service.MutateAsync(Spec, Turn, context: null, answer, principal: null, CancellationToken.None);
    }
}
