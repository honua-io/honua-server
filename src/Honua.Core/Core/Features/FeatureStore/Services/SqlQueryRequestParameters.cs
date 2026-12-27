// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;

namespace Honua.Core.Features.FeatureStore.Services;

public readonly record struct SqlQueryParameterResolution(
    SqlQueryParameterValues? Parameters,
    string? ErrorMessage)
{
    public bool IsValid => ErrorMessage is null;
}

public static class SqlQueryRequestParameters
{
    public static SqlQueryParameterResolution ResolveViewParams(
        MetadataV2StorageBinding? binding,
        string? rawViewParams)
    {
        if (binding is not { StorageType: MetadataV2StorageType.SqlQuery, SqlQuery: { } sqlQuery })
        {
            return ValidateSyntaxOnlyWhenNonSqlQuery(rawViewParams);
        }

        try
        {
            var compiled = SqlQueryTemplateCompiler.Compile(sqlQuery);
            var parsed = SqlQueryParameterValidator.ParseViewParams(rawViewParams);
            var resolved = SqlQueryParameterValidator.ResolveBoundValues(compiled, parsed);
            return new SqlQueryParameterResolution(resolved.CanonicalValues, null);
        }
        catch (SqlQueryParameterException ex)
        {
            return new SqlQueryParameterResolution(null, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return new SqlQueryParameterResolution(null, ex.Message);
        }
    }

    public static SqlQueryParameterResolution ResolveOgcQueryParameters(
        MetadataV2StorageBinding? binding,
        IReadOnlyDictionary<string, string?> queryValues,
        IReadOnlySet<string>? excludedBareNames = null)
    {
        ArgumentNullException.ThrowIfNull(queryValues);

        if (binding is not { StorageType: MetadataV2StorageType.SqlQuery, SqlQuery: { } sqlQuery })
        {
            return new SqlQueryParameterResolution(null, null);
        }

        try
        {
            var compiled = SqlQueryTemplateCompiler.Compile(sqlQuery);
            var parsed = SqlQueryParameterValidator.ExtractOgcParameters(
                new OgcSqlParameterExtractionRequest(queryValues, sqlQuery, excludedBareNames));
            var resolved = SqlQueryParameterValidator.ResolveBoundValues(compiled, parsed);
            return new SqlQueryParameterResolution(resolved.CanonicalValues, null);
        }
        catch (SqlQueryParameterException ex)
        {
            return new SqlQueryParameterResolution(null, ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            return new SqlQueryParameterResolution(null, ex.Message);
        }
    }

    public static IReadOnlyCollection<string> AllowedOgcQueryParameters(
        MetadataV2StorageBinding? binding,
        IReadOnlySet<string> reservedAndFieldNames)
    {
        if (binding is not { StorageType: MetadataV2StorageType.SqlQuery, SqlQuery: { } sqlQuery })
        {
            return Array.Empty<string>();
        }

        var allowed = new List<string>(1 + (sqlQuery.Parameters.Count * 2)) { "viewparams" };
        foreach (var parameter in sqlQuery.Parameters)
        {
            allowed.Add(SqlQueryParameterValidator.OgcParameterPrefix + parameter.Name);
            if (!reservedAndFieldNames.Contains(parameter.Name))
            {
                allowed.Add(parameter.Name);
            }
        }

        return allowed;
    }

    private static SqlQueryParameterResolution ValidateSyntaxOnlyWhenNonSqlQuery(string? rawViewParams)
    {
        if (string.IsNullOrWhiteSpace(rawViewParams))
        {
            return new SqlQueryParameterResolution(null, null);
        }

        try
        {
            _ = SqlQueryParameterValidator.ParseViewParams(rawViewParams);
            return new SqlQueryParameterResolution(null, null);
        }
        catch (SqlQueryParameterException ex)
        {
            return new SqlQueryParameterResolution(null, ex.Message);
        }
    }
}
