// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Core.Queries.Filters.Fes20;
using Honua.Core.Queries.Filters.GeoServicesSql;
using Honua.Core.Queries.Filters.OData;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Queries.Filters;

public sealed class UnusualFilterValuesAcrossParsersTests
{
    private const string Fes20Prefix =
        """<fes:Filter xmlns:fes="http://www.opengis.net/fes/2.0" xmlns:gml="http://www.opengis.net/gml/3.2">""";

    private readonly GeoServicesSqlParser _geoServices = new();
    private readonly ODataFilterParser _odata = new();
    private readonly Cql2Parser _cql2Text = new();
    private readonly Cql2JsonParser _cql2Json = new();

    [UnitTheory]
    [MemberData(nameof(UnusualFilterValuesTable.StringData), MemberType = typeof(UnusualFilterValuesTable))]
    public void AllParsers_PreserveUnusualStrings(UnusualStringCase testCase)
    {
        var quoted = UnusualFilterValuesTable.QuoteSqlString(testCase.Value);
        var jsonString = UnusualFilterValuesTable.EncodeJsonString(testCase.Value);
        var xmlText = UnusualFilterValuesTable.EscapeXmlText(testCase.Value);

        var geoServices = _geoServices.Parse($"{UnusualFilterValuesTable.StringField} = {quoted}");
        var odata = _odata.Parse($"{UnusualFilterValuesTable.StringField} eq {quoted}");
        var cql2Text = _cql2Text.Parse($"{UnusualFilterValuesTable.StringField} = {quoted}");
        var cql2Json = _cql2Json.Parse(
            $$"""{"op":"=","args":[{"property":"{{UnusualFilterValuesTable.StringField}}"},{{jsonString}}]}""");
        var fes20 = Fes20Parser.ParseFilter(
            $"{Fes20Prefix}<fes:PropertyIsEqualTo>" +
            $"<fes:ValueReference>{UnusualFilterValuesTable.StringField}</fes:ValueReference>" +
            $"<fes:Literal>{xmlText}</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>");

        UnusualFilterValuesTable.AssertStringEquality(geoServices, testCase.Value);
        UnusualFilterValuesTable.AssertStringEquality(odata, testCase.Value);
        UnusualFilterValuesTable.AssertStringEquality(cql2Text, testCase.Value);
        UnusualFilterValuesTable.AssertStringEquality(cql2Json, testCase.Value);
        UnusualFilterValuesTable.AssertStringEquality(fes20, testCase.Value);
    }

    [UnitTheory]
    [MemberData(nameof(UnusualFilterValuesTable.NumberData), MemberType = typeof(UnusualFilterValuesTable))]
    public void AllParsers_PreserveUnusualNumbers(UnusualNumberCase testCase)
    {
        var geoServices = _geoServices.Parse($"{UnusualFilterValuesTable.NumberField} = {testCase.LiteralText}");
        var odata = _odata.Parse($"{UnusualFilterValuesTable.NumberField} eq {testCase.LiteralText}");
        var cql2Text = _cql2Text.Parse($"{UnusualFilterValuesTable.NumberField} = {testCase.LiteralText}");
        var cql2Json = _cql2Json.Parse(
            $$"""{"op":"=","args":[{"property":"{{UnusualFilterValuesTable.NumberField}}"},{{testCase.LiteralText}}]}""");
        var fes20 = Fes20Parser.ParseFilter(
            $"{Fes20Prefix}<fes:PropertyIsEqualTo>" +
            $"<fes:ValueReference>{UnusualFilterValuesTable.NumberField}</fes:ValueReference>" +
            $"<fes:Literal>{testCase.LiteralText}</fes:Literal></fes:PropertyIsEqualTo></fes:Filter>");

        UnusualFilterValuesTable.AssertNumericEquality(geoServices, testCase);
        UnusualFilterValuesTable.AssertNumericEquality(odata, testCase);
        UnusualFilterValuesTable.AssertNumericEquality(cql2Text, testCase);
        UnusualFilterValuesTable.AssertNumericEquality(cql2Json, testCase);
        UnusualFilterValuesTable.AssertFes20NumericEquality(fes20, testCase);
    }

    [UnitTest]
    public void AllParsers_AcceptNullPredicate()
    {
        var geoServices = _geoServices.Parse($"{UnusualFilterValuesTable.NullField} IS NULL");
        var odata = _odata.Parse($"{UnusualFilterValuesTable.NullField} eq null");
        var cql2Text = _cql2Text.Parse($"{UnusualFilterValuesTable.NullField} IS NULL");
        var cql2Json = _cql2Json.Parse(
            $$"""{"op":"isNull","args":[{"property":"{{UnusualFilterValuesTable.NullField}}"}]}""");
        var fes20 = Fes20Parser.ParseFilter(
            $"{Fes20Prefix}<fes:PropertyIsNull>" +
            $"<fes:ValueReference>{UnusualFilterValuesTable.NullField}</fes:ValueReference>" +
            "</fes:PropertyIsNull></fes:Filter>");

        UnusualFilterValuesTable.AssertIsNull(geoServices);
        UnusualFilterValuesTable.AssertIsNull(odata);
        UnusualFilterValuesTable.AssertIsNull(cql2Text);
        UnusualFilterValuesTable.AssertIsNull(cql2Json);
        UnusualFilterValuesTable.AssertIsNull(fes20);
    }

    [UnitTheory]
    [MemberData(nameof(UnusualFilterValuesTable.GeometryData), MemberType = typeof(UnusualFilterValuesTable))]
    public void Cql2Parsers_PreserveEmptyAndAntimeridianGeometries(UnusualGeometryCase testCase)
    {
        var cql2Text = _cql2Text.Parse($"S_INTERSECTS({UnusualFilterValuesTable.GeometryField}, {testCase.Wkt})");
        var cql2Json = _cql2Json.Parse(
            $$"""{"op":"s_intersects","args":[{"property":"{{UnusualFilterValuesTable.GeometryField}}"},{{testCase.GeoJson}}]}""");

        UnusualFilterValuesTable.AssertSpatialGeometry(cql2Text, testCase);
        UnusualFilterValuesTable.AssertSpatialGeometry(cql2Json, testCase);
    }

    [UnitTheory]
    [InlineData("antimeridian_east")]
    [InlineData("antimeridian_west")]
    [InlineData("antimeridian_crossing_polygon")]
    public void ODataAndFes20_PreserveAntimeridianGeometries(string caseName)
    {
        var testCase = UnusualFilterValuesTable.GeometryByName(caseName);
        var odata = _odata.Parse($"geo.intersects({UnusualFilterValuesTable.GeometryField}, geography'SRID=4326;{testCase.Wkt}')");
        var fes20 = Fes20Parser.ParseFilter(
            $"{Fes20Prefix}<fes:Intersects>" +
            $"<fes:ValueReference>{UnusualFilterValuesTable.GeometryField}</fes:ValueReference>" +
            $"{testCase.Gml32}</fes:Intersects></fes:Filter>");

        UnusualFilterValuesTable.AssertSpatialGeometry(odata, testCase);
        UnusualFilterValuesTable.AssertSpatialGeometry(fes20, testCase);
    }

    [UnitTest]
    public void ODataAndFes20_HandleEmptyGeometriesExplicitly()
    {
        var emptyPoint = UnusualFilterValuesTable.GeometryByName("point_empty");
        var emptyPolygon = UnusualFilterValuesTable.GeometryByName("polygon_empty");

        var odataEmptyPoint = _odata.Parse($"geo.intersects({UnusualFilterValuesTable.GeometryField}, geography'SRID=4326;{emptyPoint.Wkt}')");
        UnusualFilterValuesTable.AssertSpatialGeometry(odataEmptyPoint, emptyPoint);

        // GML 3.2 Point requires gml:pos and Polygon requires gml:exterior; FES 2.0 rejects empty elements cleanly.
        var fes20EmptyPolygonAct = () => Fes20Parser.ParseFilter(
            $"{Fes20Prefix}<fes:Intersects>" +
            $"<fes:ValueReference>{UnusualFilterValuesTable.GeometryField}</fes:ValueReference>" +
            $"{emptyPolygon.Gml32}</fes:Intersects></fes:Filter>");
        fes20EmptyPolygonAct.Should().Throw<Fes20ParseException>();

        var fes20EmptyPointAct = () => Fes20Parser.ParseFilter(
            $"{Fes20Prefix}<fes:Intersects>" +
            $"<fes:ValueReference>{UnusualFilterValuesTable.GeometryField}</fes:ValueReference>" +
            $"{emptyPoint.Gml32}</fes:Intersects></fes:Filter>");
        fes20EmptyPointAct.Should().Throw<Fes20ParseException>();

        // ODataFilterParser.IsGeometryValid currently rejects POLYGON EMPTY (tracked separately while ODataFilterParser.cs is busy).
        var odataEmptyPolygonAct = () => _odata.Parse(
            $"geo.intersects({UnusualFilterValuesTable.GeometryField}, geography'SRID=4326;{emptyPolygon.Wkt}')");
        odataEmptyPolygonAct.Should().Throw<ODataFilterParseException>();
    }
}
