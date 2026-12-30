// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Queries.Filters;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Fuzzing;
using Honua.TestKit.Helpers;
using Microsoft.Extensions.Options;
using NSubstitute;
using TestProtocols = Honua.TestKit.Constants.ProtocolNames;

namespace Honua.Server.Tests.Features.Protocols.OData;

[Protocol(TestProtocols.ODataV4)]
public sealed class ODataParserFuzzTests
{
    private const int Iterations = 10_000;
    private const string Alphabet = "()=,/'\"+-0123456789. $aA\t\n";

    private static readonly string[] Tokens = ["AND", "OR", " OR a", "NOT", "(", ")", "\"", "'", ",", "=", "$ref", "$value", "NaN", "1e400", "\0", "\ud800"];

    private static readonly MetadataV2Object FuzzResource = new()
    {
        Metadata = new MetadataV2ObjectMetadata { Id = "resource:fuzz", Name = "fuzz" },
        SchemaFields =
        [
            new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
            new MetadataV2Field { Name = "score", Type = MetadataV2FieldType.Double },
            new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String, Nullable = true }
        ]
    };

    private static readonly string[] OrderSeeds = ["name asc", "score desc, name asc", "name invalid", "123 asc", ",", "name asc extra", "a b c"];
    private static readonly string[] SelectSeeds = ["*", "name,score", "ObjectId,Geometry", "missing,name", ",,,", "doubleScore"];
    private static readonly string[] ComputeSeeds = ["score mul 2 as doubleScore", "floor(score add 1e400) as f", "score div 0 as z", "a as b, c as b"];
    private static readonly string[] PathSeeds = ["Layers", "Features", "Layers(1)/Features(2)/$value", "Features(LayerId=1,ObjectId=2)/$ref", "Features(1,2)", "/odata/Layers(0)/Features"];
    private static readonly string[] SearchSeeds = ["alpha AND beta", "\"hello world\" OR NOT gamma", "((a OR b) AND c)", "\"unclosed", "a OR b OR c", "NOT NOT a", "()"];
    private static readonly string[] DecimalSeeds = ["0", "-001.2500", "+1.5", "--1", "1.2.3", ".", "-0.000", "9999999999999999999999999999999999.12345"];

    private static readonly string[] TokenizerSeeds = ["a('x,y'),b(c(1,2)),'it''s'", "1", "true"];

    private static readonly FuzzTarget Adapter = new("ODataAdapter");
    private static readonly FuzzTarget Compute = new("ODataCompute");
    private static readonly FuzzTarget Path = new("ODataPath");
    private static readonly FuzzTarget Search = new("ODataSearch", typeof(ArgumentException));
    private static readonly FuzzTarget KeysetToken = new("ODataKeysetToken");
    private static readonly FuzzTarget OffsetToken = new("ODataOffsetToken");
    private static readonly FuzzTarget Tokenizer = new("ODataTokenizer");
    private static readonly FuzzTarget DecimalText = new("ODataDecimalText");

    [UnitTest]
    public async Task ODataQueryParameterAdapter_ChangedOptions_AreConvertedOrRefusedForAKnownReason()
    {
        var random = new Random(20260416);
        var mutator = new FuzzMutator(random, Tokens, Alphabet);
        var log = new RecordingLogger<ODataQueryParameterAdapter>();
        var adapter = new ODataQueryParameterAdapter(
            Substitute.For<IFilterExpressionService>(), Options.Create(new ODataOptions()), log);
        var findings = new FuzzFindings();
        await findings.RepeatAsync(Iterations, async i =>
        {
            var query = new ODataQueryParameters
            {
                OrderBy = mutator.Next(OrderSeeds, i),
                Select = mutator.Next(SelectSeeds, i),
                Compute = mutator.Next(ComputeSeeds, i),
                Top = random.Next(-5, 50000),
                Skip = random.Next(-5, 100)
            };
            var input = $"$orderby={query.OrderBy} $select={query.Select} $compute={query.Compute}";
            log.Clear();
            await findings.CheckAsync(Adapter, input, async () =>
                (await adapter.ConvertAsync(query, FuzzResource, CancellationToken.None)).IsSuccess);

            // The adapter answers an unexpected exception with a general failure, so only its log shows one.
            if (log.Entries.FirstOrDefault(static entry => entry.Exception is { } logged
                && (logged is not ArgumentException || FuzzFindings.FindHiddenBug(logged) is not null)) is { } unexpected)
            {
                findings.Record($"ODataAdapter:{unexpected.Exception!.GetType().Name}", $"{unexpected.Exception.Message} | {input}");
            }
        });

        findings.AssertEmpty();
    }

    [UnitTest]
    public void ODataComputeService_ChangedExpressions_NeverGiveANonFiniteValue()
        => Fuzz(Compute, (20260423, ComputeSeeds), (findings, text) =>
        {
            if (!ODataComputeService.TryParse(text, out var expressions, out _))
            {
                return false;
            }

            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { ["score"] = 1e308 };
            if (expressions.Any(expression => ODataComputeService.Evaluate(row, expression) is { } value && !double.IsFinite(value)))
            {
                findings.Record("ODataCompute:non-finite", text);
            }

            return true;
        });

    [UnitTest]
    public void ODataPathParser_ChangedPaths_AreReadOrRefused()
        => Fuzz(Path, (20260424, PathSeeds), static text => ODataPathParser.TryParse(text, out _, out _));

    [UnitTest]
    public void ODataSearchService_ChangedExpressions_AreReadOrRefused()
        => Fuzz(Search, (20260425, SearchSeeds), static text => ODataSearchService.ParseSearchExpression(text) is not null);

    [UnitTest]
    public void ODataSkipTokenService_ChangedTokens_AreReadOrRefused()
    {
        var scope = new ODataSkipTokenScope(null, "disc", null);
        string[] seeds = [ODataSkipTokenService.EncodeKeyset(12, scope), ODataSkipTokenService.Encode(40, null, null, "disc"), "0", "-1", "abc", "==", "k"];
        Fuzz(KeysetToken, (20260426, seeds), text => ODataSkipTokenService.DecodeKeyset(text, scope) is not null);
        Fuzz(OffsetToken, (20260427, seeds), static text => ODataSkipTokenService.TryDecode(text, null, null, "disc", out _, out _));
    }

    [UnitTest]
    public void ODataTokenizer_ChangedLists_AreSplitWithoutFailing()
        => Fuzz(Tokenizer, (20260428, TokenizerSeeds), static text =>
        {
            _ = ODataParsingUtilities.HasEmptyCommaSeparatedToken(text);
            _ = ODataParsingUtilities.TryParseOptionalInt(text, "$top", out _, out _);
            _ = ODataParsingUtilities.TryParseOptionalBool(text, "$count", out _, out _);
            return ODataQueryTokenizer.SplitTopLevel(text).Count > 0;
        });

    [UnitTest]
    public void ODataDecimalText_ChangedNumbers_KeepTheirValueAsText()
        => Fuzz(DecimalText, (20260429, DecimalSeeds), static (findings, text) =>
        {
            var parsed = ODataDecimalText.Parse(text);
            if (parsed is not null && ODataDecimalText.Parse(parsed.ToString())?.CompareTo(parsed) != 0)
            {
                findings.Record("ODataDecimalText:round-trip", $"{text} -> {parsed}");
            }

            return parsed is not null;
        });

    private static void Fuzz(FuzzTarget target, (int RandomSeed, string[] Texts) seeds, Func<string, bool> parse)
        => Fuzz(target, seeds, (_, text) => parse(text));

    private static void Fuzz(FuzzTarget target, (int RandomSeed, string[] Texts) seeds, Func<FuzzFindings, string, bool> parse)
    {
        var mutator = new FuzzMutator(new Random(seeds.RandomSeed), Tokens, Alphabet);
        var findings = new FuzzFindings();
        findings.Repeat(Iterations, i =>
        {
            var text = mutator.Next(seeds.Texts, i);
            findings.Check(target, text, () => parse(findings, text));
        });

        findings.AssertEmpty();
    }
}
