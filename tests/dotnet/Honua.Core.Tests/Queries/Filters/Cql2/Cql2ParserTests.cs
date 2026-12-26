// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Linq;
using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Core.Tests.Queries.Filters.Cql2;

public class Cql2ParserTests
{
    private readonly Cql2Parser _parser = new();

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SimplePropertyComparison_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "name = 'John'";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)result;
        binary.Operator.Should().Be(BinaryOperator.Equal);
        binary.Left.Should().BeOfType<PropertyReference>();
        binary.Right.Should().BeOfType<Literal>();

        var left = (PropertyReference)binary.Left;
        var right = (Literal)binary.Right;
        left.PropertyName.Should().Be("name");
        right.Value.Should().Be("John");
        right.Type.Should().Be(LiteralType.Text);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("age != 2")]
    [InlineData("age!=2")]
    [InlineData("age <> 2")]
    public void Parse_InequalitySpellings_ReturnsCanonicalNotEqualExpression(string cql)
    {
        var result = _parser.Parse(cql);
        var json = new Cql2JsonParser().Parse(
            """{"op":"!=","args":[{"property":"age"},2]}""");

        var binary = result.Should().BeOfType<BinaryExpression>().Subject;
        var jsonBinary = json.Should().BeOfType<BinaryExpression>().Subject;
        binary.Operator.Should().Be(BinaryOperator.NotEqual);
        jsonBinary.Operator.Should().Be(binary.Operator);
        binary.Left.Should().BeOfType<PropertyReference>().Subject.PropertyName.Should().Be("age");
        jsonBinary.Left.Should().BeOfType<PropertyReference>().Subject.PropertyName.Should().Be("age");
        binary.Right.Should().BeOfType<Literal>().Subject.Value.Should().Be(2.0);
        Convert.ToDouble(jsonBinary.Right.Should().BeOfType<Literal>().Subject.Value,
            System.Globalization.CultureInfo.InvariantCulture).Should().Be(2.0);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("age ! 2")]
    [InlineData("age ! = 2")]
    [InlineData("age !! 2")]
    [InlineData("age !> 2")]
    [InlineData("age !")]
    public void Parse_MalformedExclamationOperator_ThrowsArgumentException(string cql)
    {
        var act = () => _parser.Parse(cql);

        act.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NumericComparison_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "age >= 18";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)result;
        binary.Operator.Should().Be(BinaryOperator.GreaterThanOrEqual);

        var left = (PropertyReference)binary.Left;
        var right = (Literal)binary.Right;
        left.PropertyName.Should().Be("age");
        right.Value.Should().Be(18.0);
        right.Type.Should().Be(LiteralType.Number);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_BooleanLogic_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "age >= 18 AND name LIKE 'John%'";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<BinaryExpression>();
        var andExpr = (BinaryExpression)result;
        andExpr.Operator.Should().Be(BinaryOperator.And);

        // Left side: age >= 18
        var leftBinary = (BinaryExpression)andExpr.Left;
        leftBinary.Operator.Should().Be(BinaryOperator.GreaterThanOrEqual);

        // Right side: name LIKE 'John%'
        var rightBinary = (BinaryExpression)andExpr.Right;
        rightBinary.Operator.Should().Be(BinaryOperator.Like);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NestedParentheses_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "(age >= 18 AND age < 65) OR retired = TRUE";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<BinaryExpression>();
        var orExpr = (BinaryExpression)result;
        orExpr.Operator.Should().Be(BinaryOperator.Or);

        // Left side should be the parenthesized AND expression
        orExpr.Left.Should().BeOfType<BinaryExpression>();
        var leftAnd = (BinaryExpression)orExpr.Left;
        leftAnd.Operator.Should().Be(BinaryOperator.And);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_NotExpression_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "NOT deleted = TRUE";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<UnaryExpression>();
        var unary = (UnaryExpression)result;
        unary.Operator.Should().Be(UnaryOperator.Not);
        unary.Operand.Should().BeOfType<BinaryExpression>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_IsNull_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "description IS NULL";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<UnaryExpression>();
        var unary = (UnaryExpression)result;
        unary.Operator.Should().Be(UnaryOperator.IsNull);
        unary.Operand.Should().BeOfType<PropertyReference>();

        var property = (PropertyReference)unary.Operand;
        property.PropertyName.Should().Be("description");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_IsNotNull_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "description IS NOT NULL";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<UnaryExpression>();
        var unary = (UnaryExpression)result;
        unary.Operator.Should().Be(UnaryOperator.IsNotNull);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_InClause_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "status IN ('active', 'pending', 'completed')";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)result;
        binary.Operator.Should().Be(BinaryOperator.In);
        binary.Left.Should().BeOfType<PropertyReference>();
        binary.Right.Should().BeOfType<ValueList>();

        var valueList = (ValueList)binary.Right;
        valueList.Values.Should().HaveCount(3);
        ((Literal)valueList.Values[0]).Value.Should().Be("active");
        ((Literal)valueList.Values[1]).Value.Should().Be("pending");
        ((Literal)valueList.Values[2]).Value.Should().Be("completed");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SpatialIntersects_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "S_INTERSECTS(geom, POINT(1 2))";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<SpatialPredicate>();
        var spatial = (SpatialPredicate)result;
        spatial.Operator.Should().Be(SpatialOperator.Intersects);
        spatial.Left.Should().BeOfType<PropertyReference>();
        spatial.Right.Should().BeOfType<GeometryLiteral>();

        var geometryProperty = (PropertyReference)spatial.Left;
        var geometry = (GeometryLiteral)spatial.Right;

        geometryProperty.PropertyName.Should().Be("geom");
        geometry.Srid.Should().Be(4326); // Default SRID if not specified by NTS
        geometry.OriginalFormat.Should().StartWith("POINT");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SpatialIntersects_IsNotGeodesic()
    {
        // CQL2 S_INTERSECTS has planar-in-CRS semantics; only the OData parser marks
        // its geo.intersects predicates geodesic. Keeping the flag false here is what
        // scopes the geography routing in the SQL translators to OData.
        var result = _parser.Parse("S_INTERSECTS(geom, POINT(1 2))");

        result.Should().BeOfType<SpatialPredicate>();
        ((SpatialPredicate)result).Geodesic.Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [SecurityTest("Ensures deeply nested CQL2 text expressions are rejected before exhausting the stack.")]
    [Fact]
    public void Parse_WithNestedParenthesesBeyondLimit_ThrowsArgumentException()
    {
        var cql = string.Concat(Enumerable.Repeat("(", FilterParserGuard.MaxExpressionDepth + 1)) +
            "name = 'deep'" +
            string.Concat(Enumerable.Repeat(")", FilterParserGuard.MaxExpressionDepth + 1));

        var act = () => _parser.Parse(cql);

        var ex = act.Should().Throw<ArgumentException>().Which;
        ex.Message.Should().Contain("Failed to parse CQL2 expression");
        ex.InnerException.Should().NotBeNull();
        ex.InnerException!.Message.Should().Contain(
            $"maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("AND")]
    [InlineData("OR")]
    public void Parse_FlatLogicalSequenceBeyondOperandLimit_ThrowsArgumentException(string keyword)
    {
        var cql = string.Join($" {keyword} ", Enumerable.Repeat("name = 'a'", FilterParserGuard.MaxExpressionDepth + 1));

        var act = () => _parser.Parse(cql);

        var ex = act.Should().Throw<ArgumentException>().Which;
        ex.InnerException.Should().NotBeNull();
        ex.InnerException!.Message.Should().Contain(
            $"maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("name IN ({0})")]
    [InlineData("A_CONTAINS(tags, ({0}))")]
    [InlineData("f({0}) = 1")]
    public void Parse_ValueListBeyondSizeLimit_ThrowsArgumentException(string template)
    {
        var values = string.Join(",", Enumerable.Repeat("1", FilterParserGuard.MaxInListSize + 1));

        var act = () => _parser.Parse(string.Format(System.Globalization.CultureInfo.InvariantCulture, template, values));

        var ex = act.Should().Throw<ArgumentException>().Which;
        ex.InnerException.Should().NotBeNull();
        ex.InnerException!.Message.Should().Contain($"maximum of {FilterParserGuard.MaxInListSize} values");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_FlatLogicalSequenceWithinDepthLimit_ReturnsLeftDeepChain()
    {
        // N comparison operands fold into a tree of depth N + 1.
        var cql = string.Join(" AND ", Enumerable.Repeat("name = 'a'", FilterParserGuard.MaxExpressionDepth - 1));

        var result = _parser.Parse(cql);

        result.Should().BeOfType<BinaryExpression>().Which.Operator.Should().Be(BinaryOperator.And);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_FlatArithmeticSequenceBeyondDepthLimit_ThrowsArgumentException()
    {
        var cql = "size" + string.Concat(Enumerable.Repeat(" + 1", FilterParserGuard.MaxExpressionDepth + 1)) + " > 0";

        var act = () => _parser.Parse(cql);

        var ex = act.Should().Throw<ArgumentException>().Which;
        ex.InnerException.Should().NotBeNull();
        ex.InnerException!.Message.Should().Contain(
            $"maximum nesting depth of {FilterParserGuard.MaxExpressionDepth}");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_SpatialDWithin_ReturnsDistancePredicate()
    {
        // Arrange
        const string cql = "S_DWITHIN(geom, POINT(1 2), 100)";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<SpatialDistancePredicate>();
        var spatial = (SpatialDistancePredicate)result;
        spatial.Operator.Should().Be(SpatialOperator.DWithin);
        spatial.Left.Should().BeOfType<PropertyReference>();
        spatial.Right.Should().BeOfType<GeometryLiteral>();
        spatial.Distance.Should().BeOfType<Literal>();
        spatial.DistanceInMeters.Should().BeTrue("the vendor S_DWITHIN class reads the third argument as meters");
        spatial.Geodesic.Should().BeTrue("the vendor class measures on the ellipsoid in every CRS");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("name = 'O''Brien'", "O'Brien")] // Escaped single quote
    [InlineData("value = 42.5", 42.5)] // Decimal number
    [InlineData("active = TRUE", true)] // Boolean true
    [InlineData("active = FALSE", false)] // Boolean false
    [InlineData("value = NULL", null)] // Null value
    public void Parse_LiteralValues_ReturnsCorrectValues(string cql, object? expectedValue)
    {
        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)result;
        var literal = (Literal)binary.Right;
        literal.Value.Should().Be(expectedValue);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_ComplexNestedExpression_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "(name LIKE 'John%' AND age > 25) OR (city = 'Seattle' AND state = 'WA')";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<BinaryExpression>();
        var orExpr = (BinaryExpression)result;
        orExpr.Operator.Should().Be(BinaryOperator.Or);

        // Both sides should be AND expressions
        orExpr.Left.Should().BeOfType<BinaryExpression>();
        orExpr.Right.Should().BeOfType<BinaryExpression>();

        var leftAnd = (BinaryExpression)orExpr.Left;
        var rightAnd = (BinaryExpression)orExpr.Right;

        leftAnd.Operator.Should().Be(BinaryOperator.And);
        rightAnd.Operator.Should().Be(BinaryOperator.And);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_BetweenWithText_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "name BETWEEN 'A' AND 'Z'";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<BinaryExpression>();
        var andExpr = (BinaryExpression)result;
        andExpr.Operator.Should().Be(BinaryOperator.And);

        var lower = (BinaryExpression)andExpr.Left;
        var upper = (BinaryExpression)andExpr.Right;

        lower.Operator.Should().Be(BinaryOperator.GreaterThanOrEqual);
        ((Literal)lower.Right).Value.Should().Be("A");

        upper.Operator.Should().Be(BinaryOperator.LessThanOrEqual);
        ((Literal)upper.Right).Value.Should().Be("Z");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_ArithmeticExpression_ReturnsCorrectAST()
    {
        // Arrange
        const string cql = "population / 2 + 1 >= 10";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<BinaryExpression>();
        var comparison = (BinaryExpression)result;
        comparison.Operator.Should().Be(BinaryOperator.GreaterThanOrEqual);

        var addExpr = (BinaryExpression)comparison.Left;
        addExpr.Operator.Should().Be(BinaryOperator.Add);

        var divideExpr = (BinaryExpression)addExpr.Left;
        divideExpr.Operator.Should().Be(BinaryOperator.Divide);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_TemporalPredicateWithInterval_ReturnsTemporalPredicate()
    {
        // Arrange
        const string cql = "T_INTERSECTS(timestamp, INTERVAL('2020-01-01','2020-12-31'))";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<TemporalPredicate>();
        var temporal = (TemporalPredicate)result;
        temporal.Operator.Should().Be(TemporalOperator.Intersects);
        temporal.Right.Should().BeOfType<IntervalLiteral>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_ArrayPredicate_ReturnsArrayPredicate()
    {
        // Arrange
        const string cql = "A_CONTAINS(tags, ('a','b'))";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<ArrayPredicate>();
        var arrayPredicate = (ArrayPredicate)result;
        arrayPredicate.Operator.Should().Be(ArrayOperator.Contains);
        arrayPredicate.Right.Should().BeOfType<ArrayLiteral>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_CaseInsensitiveLike_ReturnsFunctionCall()
    {
        // Arrange
        const string cql = "name LIKE CASEI('Foo%')";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<BinaryExpression>();
        var binary = (BinaryExpression)result;
        binary.Operator.Should().Be(BinaryOperator.Like);
        binary.Right.Should().BeOfType<FunctionCall>();

        var function = (FunctionCall)binary.Right;
        function.FunctionName.Should().Be("CASEI");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_BboxLiteral_ReturnsGeometryLiteral()
    {
        // Arrange
        const string cql = "S_INTERSECTS(geom, BBOX(0,0,1,1))";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        result.Should().BeOfType<SpatialPredicate>();
        var spatial = (SpatialPredicate)result;
        spatial.Right.Should().BeOfType<GeometryLiteral>();

        var geometry = (GeometryLiteral)spatial.Right;
        geometry.OriginalFormat.Should().StartWith("BBOX");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_Bbox_AntimeridianCrossing_ReturnsMultiPolygonGeometry()
    {
        const string cql = "S_INTERSECTS(geom, BBOX(170,-10,-170,10))";

        var result = _parser.Parse(cql);

        result.Should().BeOfType<SpatialPredicate>();
        var spatial = (SpatialPredicate)result;
        var geometry = (GeometryLiteral)spatial.Right;

        var parsed = new WKBReader().Read(geometry.Wkb);
        parsed.Should().BeOfType<MultiPolygon>();
        ((MultiPolygon)parsed).NumGeometries.Should().Be(2);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_Bbox_OutOfRangeGeographicCoordinates_ThrowsArgumentException()
    {
        const string cql = "S_INTERSECTS(geom, BBOX(200,-10,-170,10))";

        var action = () => _parser.Parse(cql);

        var exception = action.Should().Throw<ArgumentException>().Which;
        exception.Message.Should().StartWith("Failed to parse CQL2 expression.");
        exception.InnerException.Should().BeOfType<ArgumentException>()
            .Which.Message.Should().Contain("Invalid BBOX coordinates");
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("S_INTERSECTS(geom, BBOX(385000, 5810000, 395000, 5820000))")]
    [InlineData("S_INTERSECTS(geom, BBOX(35, -120, 40, -115))")]
    public void Parse_Bbox_ProjectedAndNorthEastCoordinates_DefersCrsRangeValidationToFilterProcessor(string cql)
    {
        var result = _parser.Parse(cql);

        var spatial = result.Should().BeOfType<SpatialPredicate>().Subject;
        spatial.Right.Should().BeOfType<GeometryLiteral>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_Bbox3D_ThrowsArgumentException()
    {
        const string cql = "S_INTERSECTS(geom, BBOX(-180, -90, -1000, 180, 90, 1000))";

        var action = () => _parser.Parse(cql);

        var exception = action.Should().Throw<ArgumentException>().Which;
        exception.Message.Should().StartWith("Failed to parse CQL2 expression.");
        exception.InnerException.Should().BeOfType<ArgumentException>()
            .Which.Message.Should().Contain("3D bounding boxes are not supported");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_BboxInvalidValueCount_ThrowsArgumentException()
    {
        // 5 values is not valid for BBOX.
        const string cql = "S_INTERSECTS(geom, BBOX(0, 0, 1, 1, 2))";

        var action = () => _parser.Parse(cql);
        var exception = action.Should().Throw<ArgumentException>().Which;
        exception.Message.Should().StartWith("Failed to parse CQL2 expression.");
        exception.ParamName.Should().Be("cql2Text");
        exception.InnerException.Should().BeOfType<ArgumentException>()
            .Which.Message.Should().Contain("got 5");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_Exponent_IsRightAssociative()
    {
        // Arrange
        const string cql = "2 ^ 3 ^ 2 = 512";

        // Act
        var result = _parser.Parse(cql);

        // Assert
        var comparison = result.Should().BeOfType<BinaryExpression>().Subject;
        comparison.Operator.Should().Be(BinaryOperator.Equal);
        var power = comparison.Left.Should().BeOfType<BinaryExpression>().Subject;
        power.Operator.Should().Be(BinaryOperator.Power);
        power.Right.Should().BeOfType<BinaryExpression>();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_ParenthesizedArithmeticComparison_ReturnsExpectedExpressionTree()
    {
        var result = _parser.Parse("(population + 1) > 10");

        var comparison = result.Should().BeOfType<BinaryExpression>().Subject;
        comparison.Operator.Should().Be(BinaryOperator.GreaterThan);
        var add = comparison.Left.Should().BeOfType<BinaryExpression>().Subject;
        add.Operator.Should().Be(BinaryOperator.Add);
        add.Left.Should().BeOfType<PropertyReference>().Which.PropertyName.Should().Be("population");
        add.Right.Should().BeOfType<Literal>().Which.Value.Should().Be(1L);
        comparison.Right.Should().BeOfType<Literal>().Which.Value.Should().Be(10L);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("(population + 1) * 2 > 10", typeof(BinaryExpression), "GreaterThan")]
    [InlineData("((population + 1) * 2) > 10", typeof(BinaryExpression), "GreaterThan")]
    [InlineData("((population + 1) > 10) AND status = 'active'", typeof(BinaryExpression), "And")]
    [InlineData("(population + 1) BETWEEN 10 AND 20", typeof(BinaryExpression), "And")]
    [InlineData("(population + 1) IN (10, 20)", typeof(BinaryExpression), "In")]
    [InlineData("(population + 1) IS NOT NULL", typeof(UnaryExpression), "IsNotNull")]
    public void Parse_ParenthesizedArithmeticVariants_Succeed(string cql, Type expectedRootType, string expectedOperator)
    {
        var result = _parser.Parse(cql);

        result.Should().BeOfType(expectedRootType);
        var actualOperator = result switch
        {
            BinaryExpression binary => binary.Operator.ToString(),
            UnaryExpression unary => unary.Operator.ToString(),
            _ => string.Empty
        };
        actualOperator.Should().Be(expectedOperator);
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Parse_EmptyOrNullInput_ThrowsArgumentException(string? cql)
    {
        // Act & Assert
        var action = () => _parser.Parse(cql!);
        action.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("name =")]  // Incomplete expression
    [InlineData("AND name = 'John'")] // Invalid start
    [InlineData("name = 'John' AND")] // Incomplete end
    [InlineData("(name = 'John'")] // Unclosed parenthesis
    [InlineData("name = 'John')")] // Unmatched parenthesis
    [InlineData("name == 'John'")] // Invalid operator
    [InlineData("CASEI('x')")] // Non-boolean scalar function root
    [InlineData("ACCENTI('x')")] // Non-boolean scalar function root
    [InlineData("LOWER('abc')")] // Non-boolean scalar function root
    [InlineData("1 + 2")] // Non-boolean arithmetic root
    [InlineData("-5")] // Non-boolean unary negate root
    [InlineData("NOT 1")] // Non-boolean NOT operand
    [InlineData("TRUE AND 1")] // Non-boolean AND operand
    [InlineData("FALSE OR 'abc'")] // Non-boolean OR operand
    [InlineData("123 LIKE '%a%'")] // Non-string LIKE target
    [InlineData("LENGTH('a') LIKE 'a%'")] // Numeric function LIKE target
    [InlineData("'a' BETWEEN 1 AND 2")] // Incompatible BETWEEN literal types
    [InlineData("(1 + 2) BETWEEN 'a' AND 'z'")] // Arithmetic target with string BETWEEN bounds
    [InlineData("1 / 0 = 1")] // Division by zero
    [InlineData("1 % 0 = 0")] // Modulo by zero
    [InlineData("1 DIV 0 = 1")] // Integer division by zero
    [InlineData("1 / (2 - 2) = 1")] // Constant-folded division by zero
    [InlineData("1 / ABS(0) = 1")] // Function-folded division by zero
    [InlineData("MOD(1, 0) = 0")] // MOD function division by zero
    [InlineData("IIF(TRUE, TRUE, 1)")] // Non-boolean IIF branch
    [InlineData("NULLIF(TRUE, 1)")] // Non-boolean NULLIF branch
    public void Parse_InvalidSyntax_ThrowsArgumentException(string cql)
    {
        // Act & Assert
        var action = () => _parser.Parse(cql);
        action.Should().Throw<ArgumentException>();
    }

    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData("IIF(TRUE, TRUE, NULL)")]
    [InlineData("IIF(TRUE, NULL, FALSE)")]
    [InlineData("NULLIF(TRUE, NULL)")]
    [InlineData("1 / ((1 / 2) * 2 - 1) = -1")]
    [InlineData("amount BETWEEN '0.1' AND 1")]
    public void Parse_ValidConditionalNullBranchesAndIntegerDivision_Succeeds(string cql)
    {
        var action = () => _parser.Parse(cql);
        action.Should().NotThrow();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_Int64MinValue_ProducesExactLongLiteral()
    {
        var binary = _parser.Parse("number = -9223372036854775808").Should().BeOfType<BinaryExpression>().Subject;
        var literal = binary.Right.Should().BeOfType<Literal>().Subject;

        literal.Value.Should().BeOfType<long>().Which.Should().Be(long.MinValue);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Parse_WholeNumberAboveInt64Max_ProducesExactDecimalLiteral()
    {
        var binary = _parser.Parse("number = 9223372036854775808").Should().BeOfType<BinaryExpression>().Subject;
        var literal = binary.Right.Should().BeOfType<Literal>().Subject;

        literal.Value.Should().BeOfType<decimal>().Which.Should().Be(9223372036854775808m);
    }
}
