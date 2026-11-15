// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Text.RegularExpressions;
using FluentAssertions;

namespace Honua.Architecture.Tests;

/// <summary>
/// Guards the contract between the nightly image and full-matrix certification
/// (honua-io/honua-release#376 R18): the nightly images the newest certified trunk
/// sha, publishes the per-sha tags the release resolver looks up, and a dispatched
/// full matrix runs every certification lane ci.yml declares.
/// </summary>
public sealed partial class NightlyImageCertificationTests
{
    private const string NightlyPath = ".github/workflows/nightly-container-build.yml";
    private const string CiPath = ".github/workflows/ci.yml";
    private const string SelectorPath = "scripts/ci/select-certified-nightly-sha.py";
    private const string CandidateSha = "${{ needs.select-candidate.outputs.sha }}";
    private const string CandidateSha7 = "${{ needs.select-candidate.outputs.sha7 }}";

    // honua-release certification/full-matrix-checks.yaml requires exactly these check-run names.
    private static readonly string[] ResolverLanes =
    [
        "Build & Format Check",
        ".NET Foundation Tests",
        "Python Integration Tests",
        "Test Suite Summary",
        "CI Gate",
    ];

    private static readonly string[] BuildJobs =
    [
        "mirror-base-images",
        "build-aot",
        "build-lambda-aot",
        "verify-functions-aot",
        "build-jit",
        "compose-executor",
    ];

    [ArchitectureTest]
    public void NightlyBuild_ShouldImageTheSelectedCertifiedSha_NeverTheCronHead()
    {
        var nightly = Read(NightlyPath);

        var select = Job(nightly, "select-candidate");
        select.Should().Contain("python3 scripts/ci/select-certified-nightly-sha.test.py",
            "the selector proves its own certification rule before it chooses anything");
        select.Should().Contain("python3 " + SelectorPath);
        select.Should().Contain("--workflow .github/workflows/ci.yml");
        select.Should().Contain("--limit 100", "the walk is bounded like the resolver's");
        select.Should().Contain("--sha \"${REQUESTED_SHA:-}\"");
        select.Should().NotContain("\n    if:", "trunk selection must run on every schedule and dispatch");

        // The only path that hands the build its own head uncertified is a non-trunk
        // branch proof, and that path publishes nothing.
        var headPath = select.IndexOf("echo \"sha=${GITHUB_SHA}\"", StringComparison.Ordinal);
        var branchGuard = select.IndexOf("if [ \"${GITHUB_REF}\" != \"refs/heads/trunk\" ]; then", StringComparison.Ordinal);
        branchGuard.Should().BeGreaterThan(-1);
        headPath.Should().BeGreaterThan(branchGuard, "github.sha may only be imaged uncertified off trunk");
        var trunkSelection = select.IndexOf("--limit 100", branchGuard, StringComparison.Ordinal);
        trunkSelection.Should().BeGreaterThan(branchGuard);
        select[branchGuard..trunkSelection]
            .Should().Contain("exit 0", "the trunk path must fall through to certification, never to HEAD");

        foreach (var job in BuildJobs)
        {
            var block = Job(nightly, job);
            NeedsOf(block).Should().Contain("select-candidate", job);
            block.Should().Contain($"ref: {CandidateSha}", $"{job} must check out the certified candidate");
            block.Should().NotContain("${{ github.sha }}", job);
        }

        nightly.Should().NotContain("type=sha", "metadata-action sha tags name github.sha, not the candidate");
        nightly.Should().NotContain("HONUA_GIT_SHA=${{ github.sha }}");
        nightly.Should().Contain($"HONUA_GIT_SHA={CandidateSha}", Exactly.Times(4),
            "AOT, Lambda AOT, Functions AOT and JIT are all stamped with the candidate sha");
        nightly.Should().Contain($"labels: |\n            org.opencontainers.image.revision={CandidateSha}\n", Exactly.Times(5),
            "the serving variants and Compose executor must bind their config revision to the candidate sha");
        nightly.Should().Contain($"annotations: |\n            org.opencontainers.image.revision={CandidateSha}\n", Exactly.Times(4),
            "metadata-action's default revision annotation names github.sha too; it must name the candidate");
        nightly.Should().Contain("annotations: ${{ steps.meta.outputs.annotations }}", Exactly.Times(4));
        nightly.Should().Contain("--annotation \"index:org.opencontainers.image.revision=${CANDIDATE_SHA}\"", Exactly.Times(3),
            "every published multi-arch index is annotated with the candidate sha");
        nightly.Should().Contain("uses: actions/checkout@", Exactly.Times(10),
            "only the selector itself checks out the workflow revision; every build, including the Compose executor, checks out the candidate");
        nightly.Should().Contain($"ref: {CandidateSha}", Exactly.Times(9),
            "six builds plus the three manifest jobs' sparse checkout of the immutable-tag guard");
        foreach (var manifest in new[] { "manifest-aot", "manifest-lambda-aot", "manifest-jit" })
        {
            var block = Job(nightly, manifest);
            block.Should().Contain($"ref: {CandidateSha}", manifest);
            block.Should().Contain("sparse-checkout: scripts/ci/immutable-container-tags.py", manifest);
            block.Should().NotContain("${{ github.sha }}", manifest);
        }

        foreach (var trunkOnly in new[] { "build-aot", "build-jit", "manifest-aot", "manifest-lambda-aot", "manifest-jit", "compose-executor" })
        {
            IfOf(Job(nightly, trunkOnly)).Should().Contain("needs.select-candidate.outputs.publish == 'true'",
                $"{trunkOnly} publishes channel tags, which only a trunk or candidate-tag run at the certified sha may move");
        }

        nightly.Should().NotContain("github.ref == 'refs/heads/trunk'",
            "channel publication is decided once, by select-candidate's publish output");
    }

    [ArchitectureTest]
    public void NightlyBuild_ShouldRunAtTheSelectedSha_SoProvenanceNamesTheImagedCommit()
    {
        // honua-io/honua-release#520: run 38072453832 was dispatched at 652f7ed, imaged
        // 99cd5e3, and its Sigstore and BuildKit provenance named 652f7ed. Provenance can
        // only bind to the run's own commit, so the build must RUN at the candidate.
        var nightly = Read(NightlyPath);
        var select = Job(nightly, "select-candidate");

        // Hand-off: a trunk run whose head is not the candidate tags it and re-dispatches.
        select.Should().Contain("mode: ${{ steps.route.outputs.mode }}");
        select.Should().Contain("steps.route.outputs.publish == 'true' && steps.existing.outputs.imaged != '1'");
        var route = Step(select, "Route the build to a run at the selected sha");
        var handoff = Step(select, "Tag the selected sha and re-dispatch this workflow at it");
        handoff.Should().Contain("tag=\"nightly-candidate-${CANDIDATE_SHA:0:7}\"");
        route.Should().Contain("refs/tags/nightly-candidate-*) mode=build-candidate ;;",
            "a candidate-tag run builds and never re-dispatches, so the hand-off cannot loop");
        route.Should().Contain("if [ \"${CANDIDATE_SHA}\" = \"${GITHUB_SHA}\" ]; then mode=build-trunk; else mode=redirect; fi",
            "only a trunk run whose head is not the candidate hands off");
        route.Should().Contain("if [ \"${mode}\" != redirect ] && [ \"${CANDIDATE_SHA}\" != \"${GITHUB_SHA}\" ]; then");
        handoff.Should().Contain("select(.status != \"completed\")", "a queued or running candidate build is not duplicated");
        select.Should().Contain("--already-imaged", "registry tags, including partial failed runs and trunk-head builds, are authoritative");

        // A candidate-tag run images exactly its own commit, re-proving certification.
        var selectStep = select[select.IndexOf("id: select", StringComparison.Ordinal)..select.IndexOf("id: route", StringComparison.Ordinal)];
        selectStep.Should().Contain("\"refs/tags/nightly-candidate-${GITHUB_SHA:0:7}\"");
        selectStep.Should().Contain("--sha \"${GITHUB_SHA}\"");

        // honua-io/honua-server#6613 (founder decision D10): the Actions token cannot create a
        // candidate tag whose workflow files differ from trunk head (403, it can never hold
        // `workflows`). It is read-only in every job; the two hand-off writes use a short-lived,
        // repository-scoped GitHub App token, and a missing app fails by name, never by fallback.
        Regex.IsMatch(nightly, @"^\s+(contents|actions): write$", RegexOptions.Multiline).Should().BeFalse(
            "no job grants the Actions token a write to contents or actions");
        select.Should().Contain("      actions: read\n      checks: read\n      contents: read\n");

        var require = Step(select, "Require the release GitHub App for the candidate hand-off");
        var mint = Step(select, "Mint the release GitHub App token for the candidate hand-off");
        foreach (var step in new[] { require, mint, handoff })
        {
            step.Should().Contain("        if: steps.route.outputs.mode == 'redirect' && steps.existing.outputs.imaged != '1'\n",
                "only a hand-off needs the app; trunk-head, candidate-tag and proof runs never touch it");
        }

        select.IndexOf(require, StringComparison.Ordinal).Should().BeLessThan(select.IndexOf(mint, StringComparison.Ordinal));
        select.IndexOf(mint, StringComparison.Ordinal).Should().BeLessThan(select.IndexOf(handoff, StringComparison.Ordinal));
        require.Should().Contain("HAS_APP_ID: ${{ secrets.HONUA_RELEASE_APP_ID != '' }}");
        require.Should().Contain("HAS_APP_PRIVATE_KEY: ${{ secrets.HONUA_RELEASE_APP_PRIVATE_KEY != '' }}");
        require.Should().Contain("missing+=(HONUA_RELEASE_APP_ID)");
        require.Should().Contain("missing+=(HONUA_RELEASE_APP_PRIVATE_KEY)");
        require.Should().Contain("::error::Nightly candidate hand-off needs the honua-release GitHub App");
        require.Should().Contain("Contents: write, Workflows: write and Actions: write; install it on honua-server only",
            "the failure names the exact setup the founder must perform");
        require.Should().Contain("exit 1");
        require.Should().NotContain("secrets.HONUA_RELEASE_APP_PRIVATE_KEY }}", "the key never enters the guard's environment");

        mint.Should().Contain("id: handoff-token");
        mint.Should().Contain("uses: actions/create-github-app-token@64ab729a6294000f5aa4a4bc0b73d1f32bc45510 # v3.3.0");
        mint.Should().Contain("app-id: ${{ secrets.HONUA_RELEASE_APP_ID }}");
        mint.Should().Contain("private-key: ${{ secrets.HONUA_RELEASE_APP_PRIVATE_KEY }}");
        mint.Should().Contain("repositories: honua-server\n");
        mint.Should().Contain("permission-contents: write\n");
        mint.Should().Contain("permission-workflows: write\n");
        mint.Should().Contain("permission-actions: write\n");
        Regex.Count(mint, @"permission-[a-z-]+:").Should().Be(3, "the token is scoped to exactly the hand-off's writes");
        mint.Should().NotContain("continue-on-error");

        // Reads use the Actions token; only the tag create and the dispatch use the app token.
        handoff.Should().Contain("GH_TOKEN: ${{ github.token }}");
        handoff.Should().Contain("HANDOFF_TOKEN: ${{ steps.handoff-token.outputs.token }}");
        handoff.Should().Contain("GH_TOKEN=\"${HANDOFF_TOKEN}\" gh api -X POST \"repos/${GITHUB_REPOSITORY}/git/refs\" \\\n              -f ref=\"refs/tags/${tag}\" -f sha=\"${CANDIDATE_SHA}\"");
        handoff.Should().Contain("GH_TOKEN=\"${HANDOFF_TOKEN}\" gh workflow run nightly-container-build.yml --repo \"${GITHUB_REPOSITORY}\" --ref \"${tag}\"");
        Regex.Count(handoff, @"gh api -X POST").Should().Be(1);
        Regex.Count(handoff, @"gh workflow run").Should().Be(1);
        route.Should().NotContain("GH_TOKEN", "routing decides the mode and holds no token");

        // Candidate-tag runs share trunk base mirrors, one build per candidate sha.
        nightly.Should().Contain("!startsWith(github.ref, 'refs/tags/nightly-candidate-')) && format('/proof-{0}', github.run_id)");
        nightly.Should().Contain("format('candidate-{0}', github.sha)");
        nightly.Should().Contain("cancel-in-progress: ${{ !startsWith(github.ref, 'refs/tags/nightly-candidate-') }}");

        // Safety net: every build and attest job refuses a candidate other than github.sha.
        foreach (var job in BuildJobs.Concat(["manifest-aot", "manifest-lambda-aot", "manifest-jit"]))
        {
            var block = Job(nightly, job);
            var steps = block[block.IndexOf("    steps:\n", StringComparison.Ordinal)..];
            steps.Should().StartWith("    steps:\n      - name: Refuse a candidate that is not this run's commit\n",
                $"{job} must refuse before it builds, mirrors or attests anything");
            steps.Should().Contain("if [ \"${CANDIDATE_SHA}\" != \"${GITHUB_SHA}\" ]; then", job);
        }

        foreach (var job in new[] { "mirror-base-images", "verify-functions-aot" })
        {
            IfOf(Job(nightly, job)).Should().Be("needs.select-candidate.outputs.mode != 'redirect' && needs.select-candidate.outputs.imaged != '1'",
                $"{job} must not build in a run that handed the candidate off");
        }
    }

    [ArchitectureTest]
    public void NightlyBuild_ShouldPublishDefaultTagsFromAot()
    {
        var nightly = Read(NightlyPath);

        // The AOT index owns the default tags; JIT is published under -jit tags.
        var aotManifest = Job(nightly, "manifest-aot");
        aotManifest.Should().Contain("nightly-aot|trunk-aot) default_tag=\"${repository}:${tag_name%-aot}\" ;;");
        aotManifest.Should().Contain("nightly-aot-*) default_tag=\"${repository}:nightly-${tag_name#nightly-aot-}\" ;;");
        aotManifest.Should().Contain("printf '%s\\n' \"$tag\" \"$default_tag\" | python3 scripts/ci/immutable-container-tags.py",
            "the default tag and the -aot tag must name one index");

        const string fullStoreOnly = ",enable=${{ matrix.store_suffix != '' }}";
        var jitManifest = Job(nightly, "manifest-jit");
        foreach (var tag in new[]
                 {
                     "type=raw,value=nightly${{ matrix.store_suffix }}",
                     "type=raw,value=nightly-${{ needs.mirror-base-images.outputs.build_date }}${{ matrix.store_suffix }}",
                     $"type=raw,value=nightly-{CandidateSha7}${{{{ matrix.store_suffix }}}}",
                     "type=raw,value=trunk${{ matrix.store_suffix }}",
                 })
        {
            jitManifest.Should().Contain(tag + fullStoreOnly, "JIT may publish a default-named tag only for the full store");
        }

        jitManifest.Should().Contain($"type=raw,value=nightly-jit-{CandidateSha7}${{{{ matrix.store_suffix }}}}\n");
        jitManifest.Should().NotContain("nightly|trunk) source_tag=");

        var executor = Job(nightly, "compose-executor");
        executor.Should().Contain("needs: [select-candidate, manifest-aot]");
        executor.Should().Contain("build-args: HONUA_SERVER_IMAGE=${{ needs.manifest-aot.outputs.image }}");
        nightly.Should().NotContain("needs.manifest-jit.outputs");
    }

    [ArchitectureTest]
    public void NightlyBuild_ShouldPublishTheTagsTheReleaseResolverLooksUp()
    {
        var nightly = Read(NightlyPath);
        Job(nightly, "build-aot").Should().Contain($"type=raw,value=nightly-aot-{CandidateSha7}");
        var aotManifest = Job(nightly, "manifest-aot");
        aotManifest.Should().Contain($"type=raw,value=nightly-aot-{CandidateSha7}");
        aotManifest.Should().NotContain($"type=raw,value=nightly-{CandidateSha7}",
            "the default name is derived from the -aot tag in the manifest step so that both name one index");
        aotManifest.Should().Contain("if [[ ! \"$aot_digest\" =~ ^sha256:[0-9a-f]{64}$ || \"$default_digest\" != \"$aot_digest\" ]]; then");

        // nightly-lambda-aot-<sha7>-<arch>, read by the resolver for amd64.
        var lambda = Job(nightly, "build-lambda-aot");
        lambda.Should().Contain($"type=raw,value=nightly-lambda-aot-{CandidateSha7}");
        lambda.Should().Contain("suffix=-${{ matrix.arch }}");
        lambda.Should().Contain("- arch: amd64");
        lambda.Should().Contain("- arch: arm64");
        Job(nightly, "manifest-lambda-aot").Should().Contain($"type=raw,value=nightly-lambda-aot-{CandidateSha7}");

        // Date and channel tags survive alongside the per-sha tags. The dated AOT tag is the source the
        // manifest-aot mapping also publishes as nightly-<date> (NightlyBuild_ShouldPublishDefaultTagsFromAot).
        foreach (var tag in new[]
                 {
                     "type=raw,value=nightly-aot-${{ needs.mirror-base-images.outputs.build_date }}",
                     "type=raw,value=nightly-lambda-aot-${{ needs.mirror-base-images.outputs.build_date }}",
                     "type=raw,value=nightly-jit-${{ needs.mirror-base-images.outputs.build_date }}",
                     "type=raw,value=nightly-aot\n",
                     "type=raw,value=nightly-lambda-aot\n",
                     $"type=raw,value=nightly-jit-{CandidateSha7}",
                     $"type=raw,value=nightly-functions-aot-{CandidateSha7}",
                 })
        {
            nightly.Should().Contain(tag);
        }

        foreach (var staging in new[]
                 {
                     "boundary-candidate-nightly-aot-${{ matrix.arch }}-${{ github.run_id }}-${{ github.run_attempt }}",
                     "boundary-candidate-nightly-lambda-aot-${{ matrix.arch }}-${{ github.run_id }}-${{ github.run_attempt }}",
                     "boundary-candidate-nightly-functions-aot-${{ github.run_id }}-${{ github.run_attempt }}",
                 })
        {
            nightly.Should().Contain(staging);
        }
    }

    [ArchitectureTest]
    public void NightlyBuild_ShouldVerifyTheCandidateWithThisWorkflowRevisionsTooling()
    {
        var nightly = Read(NightlyPath);

        foreach (var job in new[] { "build-aot", "build-lambda-aot", "verify-functions-aot" })
        {
            var block = Job(nightly, job);
            block.Should().Contain("git archive \"${GITHUB_SHA}\" scripts/ci/verify-serving-image-boundary.py scripts/ci/promote-verified-image.py",
                $"{job} calls the verifier with this revision's flags, so it must run this revision's verifier");
            block.Should().Contain("working-directory: ${{ runner.temp }}/nightly-tooling", Exactly.Twice(),
                $"{job} verifies and promotes from the staged tooling");
        }

        Job(nightly, "mirror-base-images").Should().Contain(
            "if [ -n \"$current\" ] && [ \"$current\" = \"${src##*@}\" ]; then",
            "a mirror tag already at the pinned digest is not pulled from the upstream registry again");
        Job(nightly, "mirror-base-images").Should().Contain(
            "scripts/ci/base-image-mirrors.sh --verify \"${RUNNER_TEMP}/nightly-container-build.yml\"",
            "the running workflow consumes the mirror tags; the candidate's Dockerfiles produce them");
    }

    [ArchitectureTest]
    public async Task CiWorkflow_ShouldDeclareTheCertificationLanesOnce()
    {
        var ci = Read(CiPath);

        var declaration = LaneDeclaration().Match(ci);
        declaration.Success.Should().BeTrue("ci.yml declares CERTIFICATION_LANE_JOBS in its workflow-level env");
        var names = declaration.Groups["jobs"].Value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(job => JobName(ci, job))
            .ToArray();
        names.Should().Equal(ResolverLanes, "the nightly selector and honua-release's resolver require the same lanes");

        foreach (var consumer in new[] { SelectorPath, NightlyPath })
        {
            var text = Read(consumer);
            foreach (var lane in ResolverLanes)
            {
                text.Should().NotContain($"\"{lane}\"", $"{consumer} must read the lane list from ci.yml, not re-declare it");
            }
        }

        await RunPython("scripts/ci/select-certified-nightly-sha.test.py");
        await RunPython("scripts/ci/test_container_version.py");
        await RunPython("scripts/ci/test_immutable_container_tags.py");
    }

    [ArchitectureTest]
    public void CiWorkflow_CertificationLanesShouldNotBeGatedAwayFromWorkflowDispatch()
    {
        var ci = Read(CiPath);

        foreach (var job in new[] { "build", "dotnet-foundation-tests", "python-integration-tests", "test-all", "ci-gate" })
        {
            var condition = IfOf(Job(ci, job));
            condition.Should().NotContain("github.event_name == 'schedule'", job);
            condition.Should().NotContain("github.event_name == 'pull_request'", job);
            condition.Should().NotContain("github.event_name != 'workflow_dispatch'", job);
        }

        IfOf(Job(ci, "build")).Should().Contain("needs.changes.outputs.build_changes == 'true'");
        IfOf(Job(ci, "dotnet-foundation-tests")).Should().Contain("needs.changes.outputs.integration_changes == 'true'");
        IfOf(Job(ci, "python-integration-tests")).Should().Contain("needs.changes.outputs.full_ci == 'true'");
    }

    [ArchitectureTest]
    public async Task CiChangeDetection_ShouldRunTheFullMatrixWhenTheRouterResolvesRunAll()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        // An empty range is the 7aad613 re-dispatch (selective_base == HEAD): the
        // router answers run_all, so every certification lane must run.
        var trailingEmpty = await RunChangeDetection("workflow_dispatch", "HEAD...HEAD", trailingSelective: true);
        trailingEmpty["build_changes"].Should().Be("true");
        trailingEmpty["integration_changes"].Should().Be("true");
        trailingEmpty["full_ci"].Should().Be("true");
        trailingEmpty["postgres_matrix"].Should().Contain("postgis/postgis:18-3.6");

        var scheduled = await RunChangeDetection("schedule", "HEAD...HEAD", trailingSelective: false);
        scheduled["full_ci"].Should().Be("true");

        // A diff the runner cannot compute fails safe to the full lane on a dispatch.
        var unavailable = await RunChangeDetection("workflow_dispatch", "0000000000000000000000000000000000000000...HEAD", trailingSelective: true);
        unavailable["full_ci"].Should().Be("true");
        unavailable["build_changes"].Should().Be("true");

        // Pull requests keep their path-based skipping.
        var pullRequest = await RunChangeDetection("pull_request", "HEAD...HEAD", trailingSelective: false);
        pullRequest["build_changes"].Should().Be("false");
        pullRequest["integration_changes"].Should().Be("false");
        pullRequest["full_ci"].Should().Be("false");
        (await RunChangeDetection("pull_request", "0000000000000000000000000000000000000000...HEAD", trailingSelective: false))["full_ci"]
            .Should().Be("false");
    }

    private static async Task<Dictionary<string, string>> RunChangeDetection(string eventName, string range, bool trailingSelective)
    {
        var ci = Read(CiPath);
        var changes = Job(ci, "changes");
        var start = changes.IndexOf("- name: Check for non-test changes", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1);
        var runStart = changes.IndexOf("        run: |\n", start, StringComparison.Ordinal) + "        run: |\n".Length;
        var script = string.Join('\n', changes[runStart..]
            .Split('\n')
            .TakeWhile(line => line.Length == 0 || line.StartsWith("          ", StringComparison.Ordinal))
            .Select(line => line.Length == 0 ? line : line[10..]));

        var expressions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["steps.diff.outputs.range"] = range,
            ["github.event_name"] = eventName,
            ["inputs.full_ci"] = "false",
            ["steps.diff.outputs.trailing_selective"] = trailingSelective ? "true" : "false",
        };
        script = Expression().Replace(script, match =>
        {
            expressions.TryGetValue(match.Groups["expr"].Value, out var value)
                .Should().BeTrue($"the change-detection step uses an expression this test must model: {match.Value}");
            return value!;
        });

        var scratch = Directory.CreateTempSubdirectory("ci-changes-");
        try
        {
            var scriptPath = Path.Join(scratch.FullName, "changes.sh");
            var outputPath = Path.Join(scratch.FullName, "output");
            File.WriteAllText(scriptPath, script);
            File.WriteAllText(outputPath, string.Empty);

            var startInfo = new ProcessStartInfo("bash")
            {
                WorkingDirectory = ArchitectureTestHelpers.ResolveRepositoryRoot(),
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            startInfo.ArgumentList.Add(scriptPath);
            startInfo.Environment["GITHUB_OUTPUT"] = outputPath;
            startInfo.Environment["GITHUB_REF_NAME"] = "trunk";
            startInfo.Environment["PR_LABELS_JSON"] = "[]";
            startInfo.Environment["TRAILING_SELECTIVE_BASE"] = trailingSelective ? new string('a', 40) : string.Empty;

            using var process = Process.Start(startInfo)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            process.ExitCode.Should().Be(0, $"change detection must succeed. stdout: {await stdout}; stderr: {await stderr}");

            return (await File.ReadAllLinesAsync(outputPath))
                .Where(line => line.Contains('=', StringComparison.Ordinal))
                .Select(line => line.Split('=', 2))
                .GroupBy(pair => pair[0], StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Last()[1], StringComparer.Ordinal);
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static async Task RunPython(string script)
    {
        var startInfo = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
        {
            WorkingDirectory = ArchitectureTestHelpers.ResolveRepositoryRoot(),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(script);
        using var process = Process.Start(startInfo)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        process.ExitCode.Should().Be(0, $"{script} must pass. stdout: {await stdout}; stderr: {await stderr}");
    }

    private static string Read(string relativePath) =>
        File.ReadAllText(Path.Join(ArchitectureTestHelpers.ResolveRepositoryRoot(), relativePath)).ReplaceLineEndings("\n");

    private static string Job(string workflow, string jobId)
    {
        var start = workflow.IndexOf($"\n  {jobId}:\n", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, $"job '{jobId}' must exist");
        var next = NextJob().Match(workflow, start + jobId.Length + 4);
        return next.Success ? workflow[(start + 1)..next.Index] : workflow[(start + 1)..];
    }

    private static string Step(string job, string name)
    {
        var start = job.IndexOf($"\n      - name: {name}\n", StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, $"step '{name}' must exist");
        var next = job.IndexOf("\n      - name: ", start + 1, StringComparison.Ordinal);
        return next > -1 ? job[(start + 1)..(next + 1)] : job[(start + 1)..];
    }

    private static string JobName(string workflow, string jobId)
    {
        var name = Regex.Match(Job(workflow, jobId), @"^    name: (?<name>.+)$", RegexOptions.Multiline);
        name.Success.Should().BeTrue($"certification lane '{jobId}' needs a static name");
        return name.Groups["name"].Value.Trim();
    }

    private static string IfOf(string job)
    {
        var condition = Regex.Match(job, @"^    if: (?<if>.+)$", RegexOptions.Multiline);
        return condition.Success ? condition.Groups["if"].Value : string.Empty;
    }

    private static string NeedsOf(string job)
    {
        var needs = Regex.Match(job, @"^    needs: (?<needs>.+)$", RegexOptions.Multiline);
        return needs.Success ? needs.Groups["needs"].Value : string.Empty;
    }

    [GeneratedRegex(@"^  CERTIFICATION_LANE_JOBS: '(?<jobs>[^']+)'$", RegexOptions.Multiline)]
    private static partial Regex LaneDeclaration();

    [GeneratedRegex(@"\n  [A-Za-z0-9_-]+:\n")]
    private static partial Regex NextJob();

    [GeneratedRegex(@"\$\{\{\s*(?<expr>[^}]+?)\s*\}\}")]
    private static partial Regex Expression();
}
