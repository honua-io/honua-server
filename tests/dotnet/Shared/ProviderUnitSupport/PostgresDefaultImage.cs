// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;

namespace Honua.Tests.ProviderUnitSupport;

internal static partial class PostgresDefaultImage
{
    private const string FixtureRelativePath = "tests/dotnet/Honua.TestKit.Postgres/PostgresFixture.cs";

    public static string Value { get; } = ReadFromFixture();

    private static string ReadFromFixture()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Join(directory.FullName, FixtureRelativePath);
            if (File.Exists(candidate))
            {
                var match = DefaultImagePattern().Match(File.ReadAllText(candidate));
                if (match.Success)
                {
                    return match.Groups[1].Value;
                }

                throw new InvalidOperationException($"Could not find DefaultImage in {candidate}.");
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not locate {FixtureRelativePath} above {AppContext.BaseDirectory}.");
    }

    [GeneratedRegex("public\\s+const\\s+string\\s+DefaultImage\\s*=\\s*\"([^\"]+)\"\\s*;")]
    private static partial Regex DefaultImagePattern();
}
