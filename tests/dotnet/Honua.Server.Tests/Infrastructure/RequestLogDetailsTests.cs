// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using Honua.Infrastructure.Logging;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Honua.Server.Tests.Infrastructure;

public sealed class RequestLogDetailsTests
{
    [UnitTheory]
    [InlineData("?where=owner%3D%27Smith%27&$top=5&time:lte=2026", "where,$top,time:lte")]
    [InlineData("?f=json&c2VjcmV0dmFsdWU", "f")]
    [InlineData("?f=json&c2VjcmV0dmFsdWU=", "f")]
    [InlineData("?f=json&c2VjcmV0dmFsdWUxMg==", "f")]
    [InlineData("?f=json&owner%0Aname=1&a%20b=2&7up=3", "f")]
    [InlineData("?f=json&aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa=1", "f")]
    [InlineData("", "")]
    public void QueryParameterNames_KeepsPlainNamesOfParametersWithAValue(string queryString, string expected)
    {
        var names = RequestLogDetails.QueryParameterNames(new QueryCollection(QueryHelpers.ParseQuery(queryString)));

        Assert.Equal(expected.Split(',').Order(), names.Split(',').Order());
    }

    [UnitTest]
    public void QueryParameterNames_ManyParameters_StopsAtTheLimit()
    {
        var queryString = "?" + string.Join('&', Enumerable.Range(0, 100).Select(index => $"p{index}=1"));

        var names = RequestLogDetails.QueryParameterNames(new QueryCollection(QueryHelpers.ParseQuery(queryString)));

        Assert.Equal(32, names.Split(',').Length);
    }

    [UnitTest]
    public void CallerId_ApiKey_IsTheIdOfTheKey()
    {
        var keyId = Guid.NewGuid().ToString("D");
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("api_key_id", keyId), new Claim(ClaimTypes.Name, "city-gis")], "ApiKey")),
        };

        Assert.Equal(keyId, RequestLogDetails.CallerId(context));
    }
}
