// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace Honua.Architecture.Tests;

[Trait("Category", "Architecture")]
public sealed partial class SyncOverAsyncRatchetTests
{
    private const string RelativeBaseline = "tests/dotnet/Honua.Architecture.Tests/sync-over-async-baseline.txt";

    private static readonly string[] _requiredSynchronousBoundaries =
    [
        // ASP.NET Data Protection's synchronous IXmlEncryptor and IXmlDecryptor interfaces
        // delegate to managed wrapping providers with asynchronous transports.
        "src/Honua.Jobs/Features/Security/ManagedKeyRingProtection.cs\t"
        + "=> new(EncryptAsync(plaintextElement).GetAwaiter().GetResult(), typeof(ManagedKeyRingDecryptor));",
        "src/Honua.Jobs/Features/Security/ManagedKeyRingProtection.cs\t"
        + "=> services.GetRequiredService<ManagedKeyRingProtection>().DecryptAsync(encryptedElement).GetAwaiter().GetResult();",
        // Synchronous approval mapping requires a live custody check before it stores or releases a secret.
        "src/Honua.Server/Features/Operations/PostgresOperationSecretStore.cs\t"
        + "private void VerifyCustody() => protection.VerifyCustodyAsync(CancellationToken.None).GetAwaiter().GetResult();",
    ];

    [ArchitectureTest]
    public void BlockingTaskWaits_MustMatchTheBaseline()
    {
        var actual = Scan();
        var expected = SourceTextRatchet.ReadEntries(BaselinePath()).Concat(_requiredSynchronousBoundaries).ToArray();
        var added = actual.Except(expected, StringComparer.Ordinal).OrderBy(line => line, StringComparer.Ordinal).ToArray();
        var stale = expected.Except(actual, StringComparer.Ordinal).OrderBy(line => line, StringComparer.Ordinal).ToArray();

        string.Join('\n', added).Should().BeEmpty();
        string.Join('\n', stale).Should().BeEmpty();
    }

    [ArchitectureTest]
    public void SyncOverAsyncBaseline_MustNotGrowFromTheCheckedOutBase()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var current = SourceTextRatchet.ReadEntries(BaselinePath());
        var prior = SourceTextRatchet.ReadParentEntries(root, RelativeBaseline);
        if (prior is null)
        {
            return;
        }

        var added = current.Except(prior, StringComparer.Ordinal).OrderBy(line => line, StringComparer.Ordinal).ToArray();
        string.Join('\n', added).Should().BeEmpty();
    }

    private static string BaselinePath()
        => SourceTextRatchet.AbsolutePath(ArchitectureTestHelpers.ResolveRepositoryRoot(), RelativeBaseline);

    internal static string[] Scan()
    {
        var root = ArchitectureTestHelpers.ResolveRepositoryRoot();
        var src = ArchitectureTestHelpers.CombinePath(root, "src");
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var line in File.ReadLines(file))
            {
                var stripped = line.TrimStart();
                if (stripped.StartsWith("//", StringComparison.Ordinal) ||
                    stripped.StartsWith('*') ||
                    stripped.StartsWith("/*", StringComparison.Ordinal))
                {
                    continue;
                }

                var code = line.Split("//", 2)[0];
                if (BlockingCall().IsMatch(code))
                {
                    var key = relative + "\t" + code.Trim();
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }
        }

        return counts
            .Select(pair => pair.Value == 1 ? pair.Key : pair.Key + "\tx" + pair.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToArray();
    }

    [Theory]
    [InlineData("task.Wait();")]
    [InlineData("_pending.Wait();")]
    [InlineData("SaveAsync().Wait();")]
    [InlineData("tasks[0].Wait();")]
    public void BlockingCall_MatchesBlockingWaitCalls(string code)
    {
        MatchesBlockingCall(code).Should().BeTrue();
    }

    [Theory]
    [InlineData("await task;")]
    [InlineData("DontWait();")]
    public void BlockingCall_IgnoresNonBlockingCalls(string code)
    {
        MatchesBlockingCall(code).Should().BeFalse();
    }

    internal static bool MatchesBlockingCall(string code) => BlockingCall().IsMatch(code);

    [GeneratedRegex(
        """\.Wait\(\)|(?<![A-Za-z0-9_])(?:GetAwaiter\(\)\.GetResult\(\)|Task\.WaitAll\(|Task\.WaitAny\(|[A-Za-z_][A-Za-z0-9_]*Task\.Result\b|[A-Za-z_][A-Za-z0-9_]*Async\s*\([^;\n]*\)\s*\.Result\b)""",
        RegexOptions.CultureInvariant)]
    private static partial Regex BlockingCall();
}
