// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Raster;

public sealed class RasterJsonExpressionTests
{
    // protects=both expression forms are one language, so they share cache entries; fails_when=an array form lowers to other
    // nodes than its infix twin; no_claim=forms the infix language has no spelling for.
    [UnitTheory]
    [InlineData("""["/",["-",["band",4],["band",3]],["+",["band",4],["band",3]]]""", "(b4-b3)/(b4+b3)")]
    [InlineData("""["+",["band",1],["band",2],3]""", "b1+b2+3")]
    [InlineData("""["case",[">",["band",1],10],1,["<=",["band",1],5],2,3]""", "where(b1>10,1,where(b1<=5,2,3))")]
    [InlineData("""["max",["^",["band",1],2],["ln",["band",2]],["pi"]]""", "max(max(b1**2,log(b2)),pi)")]
    [InlineData("""["any",["!",["band",1]],["all",["band",2],["==",["band",3],0]]]""", "~b1|(b2&(b3==0))")]
    [InlineData("""["-",["asset","red",1]]""", "-red_b1")]
    [InlineData("""["clip",["arctan2",["band",1],["band",2]],0,["e"]]""", "clip(arctan2(b1,b2),0,e)")]
    [InlineData("""[["band",3],["band",2],["band",1]]""", "b3;b2;b1")]
    [InlineData("4.5", "4.5")]
    [InlineData("""["*",["band",1],-1]""", "b1*-1")]
    [InlineData("""["+",["band",1],-0.5]""", "b1+-0.5")]
    public void TryBind_ExpressionJson_HashesLikeItsInfixForm(string json, string infix)
    {
        var fromJson = Bind("expressionJson", json);
        var fromInfix = Bind("expression", infix);

        fromJson.Error.Should().BeNull();
        fromJson.Spec!.ToCanonicalJson().Should().Be(fromInfix.Spec!.ToCanonicalJson());
        fromJson.Spec.CanonicalHash.Should().Be(fromInfix.Spec.CanonicalHash);
    }

    public static TheoryData<string, string> OverLimit { get; } = new()
    {
        { $"[\"+\",{string.Join(',', Enumerable.Repeat("1", 65))}]", string.Empty },
        { Nest(17), string.Concat(Enumerable.Repeat("/1", 17)) },
        { $"[\"+\",{string.Join(',', Enumerable.Range(1, 17).Select(static band => $"[\"band\",{band}]"))}]", "/17" },
        { "[1,2,3,4,5]", "/4" },
        { $"[\"+\",1,{new string(' ', RasterExpressionLimits.MaxJsonBytes)}2]", string.Empty },
    };

    // protects=the array form cannot cost more than the infix form; fails_when=a limit is dropped or the pointer names the
    // wrong entry; no_claim=time spent evaluating an accepted expression.
    [UnitTheory]
    [MemberData(nameof(OverLimit))]
    public void TryBind_ExpressionJsonOverALimit_PointsAtTheEntry(string json, string place)
    {
        var error = Bind("expressionJson", json).Error!;

        error.Code.Should().Be("expression_invalid");
        error.JsonPointer.Should().Be(place);
    }

    // protects=limits do not refuse what they allow; fails_when=a limit is off by one; no_claim=combinations of limits.
    [UnitTest]
    public void TryBind_ExpressionJsonAtItsLimits_IsAccepted()
    {
        Bind("expressionJson", Nest(16)).Error.Should().BeNull();
        Bind("expressionJson", $"[\"+\",{string.Join(',', Enumerable.Repeat("1", 64))}]").Error.Should().BeNull();
        Bind("expressionJson", "[1,2,3,4]").Error.Should().BeNull();
    }

    // protects=both expression forms share one depth limit; fails_when=a flat list of cases nests deeper than the text form
    // may; no_claim=other operators, which nest as they are written.
    [UnitTest]
    public void TryBind_Cases_CountTowardsTheDepthLimit()
    {
        Bind("expressionJson", Cases(16)).Error.Should().BeNull();
        Bind("expressionJson", Cases(17)).Error!.JsonPointer.Should().Be("/33");

        static string Cases(int pairs) => $"[\"case\",{string.Join(',', Enumerable.Repeat("1,2", pairs))},[\"band\",1]]";
    }

    // protects=authors find their mistake; fails_when=malformed input is accepted, throws another exception or loses its
    // location; no_claim=the wording of the message.
    [UnitTheory]
    [InlineData("""["/",["band",1],["nope",2]]""", "/2/0")]
    [InlineData("""["band",0]""", "/1")]
    [InlineData("""["band","1"]""", "/1")]
    [InlineData("""["band",1.5]""", "/1")]
    [InlineData("""["asset","",1]""", "/1")]
    [InlineData("""["+",1]""", "")]
    [InlineData("""["case",1,2]""", "")]
    [InlineData("""["abs",1,2]""", "")]
    [InlineData("""["+",1,"b1"]""", "/2")]
    [InlineData("""["+",1,[]]""", "/2")]
    [InlineData("""["*",2,1e999]""", "/2")]
    [InlineData("""{"band":1}""", "")]
    [InlineData("[]", "")]
    [InlineData("null", "")]
    [InlineData("""["\ud800",1]""", "/0")]
    [InlineData("""["asset","\ud800",1]""", "/1")]
    [InlineData("[1,", "")]
    [InlineData("", "")]
    public void TryBind_MalformedExpressionJson_PointsAtTheMistake(string json, string place)
    {
        var error = Bind("expressionJson", json).Error!;

        error.Code.Should().Be("expression_invalid");
        error.JsonPointer.Should().Be(place);
        error.Position.Should().BeNull();
    }

    // protects=a request never renders one of two different expressions; fails_when=one form silently
    // wins; no_claim=equivalent formulas written differently.
    [UnitTest]
    public void TryBind_BothExpressionForms_MustAgree()
    {
        var agreeing = Bind("expression", "b1 + 1", "expressionJson", """["+",["band",1],1]""");
        var conflicting = Bind("expression", "b1 + 1", "expressionJson", """["+",["band",1],2]""");

        agreeing.Error.Should().BeNull();
        conflicting.Error!.Code.Should().Be("conflicting_parameter");
        conflicting.Error.Message.Should().Contain("'expression'").And.Contain("'expressionJson'");
    }

    // protects=authors find an infix mistake; fails_when=the position is lost or wrong; no_claim=the wording of the message.
    [UnitTheory]
    [InlineData("b1 +* 2", 4)]
    [InlineData("foo(b1)", 0)]
    [InlineData("b1 b2", 3)]
    public void TryBind_MalformedInfixExpression_ReportsThePosition(string infix, int position)
    {
        var error = Bind("expression", infix).Error!;

        (error.Code, error.Position, error.JsonPointer).Should().Be(("expression_invalid", position, null));
    }

    private static string Nest(int depth)
        => string.Concat(Enumerable.Repeat("[\"-\",", depth)) + "1" + new string(']', depth);

    private static RasterRenderSpecBindResult Bind(params string[] pairs)
        => RasterRenderSpecQueryBinder.TryBind(pairs.Chunk(2).ToDictionary(
            static pair => pair[0],
            static pair => (IReadOnlyList<string>)[pair[1]]));
}
