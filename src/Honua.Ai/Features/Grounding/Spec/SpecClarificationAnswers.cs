// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Cryptography;
using System.Text;
using Honua.Core.Features.Geoprocessing.Domain;

namespace Honua.Ai.Grounding.Spec;

// Answers a client sent for one turn. A turn can need several cards in sequence, so a card issued
// after earlier answers carries an intent id that fingerprints those answers too. The client
// resends every answer with the latest intent id; an answer counts only once a card issued
// after it is answered with that card's own intent id.
internal sealed class SpecClarificationAnswers
{
    private readonly ClarificationResponse? _response;
    private readonly List<string> _acceptedAnswers = [];
    private readonly Dictionary<string, int> _answersTakenByQuestion = new(StringComparer.Ordinal);

    public SpecClarificationAnswers(ClarificationResponse? response)
    {
        _response = response;
    }

    public SpecClarificationEnvelope? FirstUnconfirmedCard { get; private set; }

    public SpecClarificationEnvelope Issue(SpecClarificationEnvelope card)
        => FirstUnconfirmedCard ?? WithAnswersSoFar(card);

    // A question asked again later in the turn takes the next value in its answer array.
    public bool TryTake(SpecClarificationEnvelope card, Func<string, bool> isAcceptable, out string answer)
    {
        answer = string.Empty;
        var questionId = card.Request.Questions[0].QuestionId;
        if (_response is null || !_response.Answers.TryGetValue(questionId, out var values))
        {
            return false;
        }

        var index = _answersTakenByQuestion.GetValueOrDefault(questionId);
        if (index >= values.Count || string.IsNullOrWhiteSpace(values[index]) || !isAcceptable(values[index]))
        {
            return false;
        }

        var issuedCard = WithAnswersSoFar(card);
        if (string.Equals(_response.IntentId, issuedCard.Request.IntentId, StringComparison.Ordinal))
        {
            FirstUnconfirmedCard = null;
        }
        else
        {
            FirstUnconfirmedCard ??= issuedCard;
        }

        answer = values[index];
        _answersTakenByQuestion[questionId] = index + 1;
        _acceptedAnswers.Add($"{card.Request.IntentId}|{questionId}={answer}");
        return true;
    }

    public static string IntentIdFor(string fingerprint)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint));
        return $"spec-grounding-{Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant()}";
    }

    private SpecClarificationEnvelope WithAnswersSoFar(SpecClarificationEnvelope card)
    {
        if (_acceptedAnswers.Count == 0)
        {
            return card;
        }

        var fingerprint = string.Join('\n', _acceptedAnswers.Prepend(card.Request.IntentId));
        return card with { Request = card.Request with { IntentId = IntentIdFor(fingerprint) } };
    }
}
