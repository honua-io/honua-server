// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.Core.Features.Geoprocessing.Raster;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class LocalProcessPoolBatchComputeBackendTests
{
    private static string SleepPath => File.Exists("/usr/bin/sleep") ? "/usr/bin/sleep" : "/bin/sleep";

    private static string ShPath => File.Exists("/usr/bin/sh") ? "/usr/bin/sh" : "/bin/sh";

    private static string CommandShellPath => OperatingSystem.IsWindows()
        ? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe"
        : ShPath;

    [Fact]
    public async Task BuildEnvironment_WorkloadCannotOverrideContractVersionGate()
    {
        using var backend = CreateBackend(workerContracts:
        [
            new LocalProcessWorkerContractOptions
            {
                Executable = ShPath,
                ArgumentPrefix = ["-c"],
                MaxSupportedContractVersion = 1
            }
        ]);
        var outFile = Path.Join(Path.GetTempPath(), $"honua-contract-{Guid.NewGuid():N}.txt");
        try
        {
            var job = CreateJob("job-gate", new Dictionary<string, string>
            {
                [LocalProcessParameterKeys.Executable] = ShPath,
                [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "-c",
                [LocalProcessParameterKeys.ArgumentPrefix + "1"] = "printf '%s' \"$HONUA_CONTRACT_VERSION\" > \"$HONUA_TEST_OUT\"",
                [LocalProcessParameterKeys.EnvironmentPrefix + "HONUA_TEST_OUT"] = outFile,
                // A malicious/erroneous workload tries to weaken the serving↔worker contract gate.
                [LocalProcessParameterKeys.EnvironmentPrefix + "HONUA_CONTRACT_VERSION"] = "999"
            });

            var start = await backend.StartAsync(job);
            start.Status.Should().Be(ExecutionJobStatus.Running);

            var running = job with { Status = ExecutionJobStatus.Running, ProviderOperationId = start.ProviderOperationId };
            (await WaitForTerminalAsync(backend, running)).Status.Should().Be(ExecutionJobStatus.Succeeded);

            (await File.ReadAllTextAsync(outFile)).Should().Be("1",
                "the stamped contract-version gate must win over a workload env.HONUA_CONTRACT_VERSION passthrough.");
        }
        finally
        {
            if (File.Exists(outFile))
            {
                File.Delete(outFile);
            }
        }
    }

    [Fact]
    public async Task StartAsync_UnattestedSelectedExecutableRejectsVersionTwoBeforeLaunch()
    {
        using var backend = CreateBackend(executableContracts: new Dictionary<string, int>());
        var job = CreateJob(
            "job-unattested-v2",
            new Dictionary<string, string>
            {
                [LocalProcessParameterKeys.Executable] = ShPath,
                [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "-c",
                [LocalProcessParameterKeys.ArgumentPrefix + "1"] = "exit 0"
            },
            contractVersion: 2);

        var result = await backend.StartAsync(job);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.Message.Should().Contain(ShPath).And.Contain("not registered").And.Contain("requires version 2");
    }

    [Fact]
    public async Task StartAsync_AttestedSelectedExecutableAcceptsVersionTwo()
    {
        using var backend = CreateBackend(workerContracts:
        [
            new LocalProcessWorkerContractOptions
            {
                Executable = CommandShellPath,
                ArgumentPrefix = [OperatingSystem.IsWindows() ? "/c" : "-c", "exit 0"],
                MaxSupportedContractVersion = RasterSourceContract.JobContractVersion
            }
        ]);
        var job = CreateJob(
            "job-attested-v2",
            new Dictionary<string, string>
            {
                [LocalProcessParameterKeys.Executable] = CommandShellPath,
                [LocalProcessParameterKeys.ArgumentPrefix + "0"] = OperatingSystem.IsWindows() ? "/c" : "-c",
                [LocalProcessParameterKeys.ArgumentPrefix + "1"] = "exit 0"
            },
            contractVersion: 2);

        var result = await backend.StartAsync(job);

        result.Status.Should().Be(ExecutionJobStatus.Running);
    }

    [Fact]
    public async Task StartAsync_SharedLauncherAttestationRejectsDifferentWorkerArguments()
    {
        using var backend = CreateBackend(workerContracts:
        [
            new LocalProcessWorkerContractOptions
            {
                Executable = CommandShellPath,
                ArgumentPrefix = [OperatingSystem.IsWindows() ? "/c" : "-c", "exit 0"],
                MaxSupportedContractVersion = RasterSourceContract.JobContractVersion
            }
        ]);
        var job = CreateJob(
            "job-different-worker-v2",
            new Dictionary<string, string>
            {
                [LocalProcessParameterKeys.Executable] = CommandShellPath,
                [LocalProcessParameterKeys.ArgumentPrefix + "0"] = OperatingSystem.IsWindows() ? "/c" : "-c",
                [LocalProcessParameterKeys.ArgumentPrefix + "1"] = "exit 9"
            },
            contractVersion: 2);

        var result = await backend.StartAsync(job);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.Message.Should().Contain("selected argument prefix").And.Contain("requires version 2");
    }

    [Fact]
    public async Task StartAsync_EmptyPrefixWithoutSelfContainedAssertionRejectsLauncher()
    {
        const string launcher = "env";
        using var backend = CreateBackend(workerContracts:
        [
            new LocalProcessWorkerContractOptions
            {
                Executable = launcher,
                MaxSupportedContractVersion = RasterSourceContract.JobContractVersion
            }
        ]);
        var job = CreateJob(
            "job-env-launcher-v2",
            new Dictionary<string, string>
            {
                [LocalProcessParameterKeys.Executable] = launcher,
                [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "old-v1-worker"
            },
            contractVersion: 2);

        var result = await backend.StartAsync(job);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.Message.Should().Contain("selected argument prefix").And.Contain("requires version 2");
    }

    [Fact]
    public void BackendIdentity_MatchesContract()
    {
        using var backend = CreateBackend();
        backend.BackendName.Should().Be(LocalProcessPoolBatchComputeBackend.AdapterBackendName);
        backend.BackendName.Should().Be("honua-local-process");
        backend.TargetKind.Should().Be(BatchComputeTargetKind.LocalProcess);
    }

    [Fact]
    public async Task GetCapabilities_ReturnsExpectedFlags()
    {
        using var backend = CreateBackend();

        var capabilities = await backend.GetCapabilitiesAsync();

        capabilities.SupportsCancellation.Should().BeTrue();
        capabilities.SupportsProgressPolling.Should().BeTrue();
        capabilities.SupportsRetry.Should().BeTrue();
        capabilities.SupportsLogStreaming.Should().BeFalse();
        capabilities.SupportsArtifactStaging.Should().BeFalse();
        capabilities.MaxSupportedContractVersion.Should().Be(RasterSourceContract.JobContractVersion);
    }

    [Fact]
    public async Task GetCapabilities_IgnoresUnusableEmptyPrefixAttestation()
    {
        using var backend = CreateBackend(workerContracts:
        [
            new LocalProcessWorkerContractOptions
            {
                Executable = "env",
                MaxSupportedContractVersion = RasterSourceContract.JobContractVersion
            }
        ]);

        var capabilities = await backend.GetCapabilitiesAsync();

        capabilities.MaxSupportedContractVersion.Should().Be(1);
    }

    [Fact]
    public async Task StartAsync_WithoutExecutable_ReturnsFailed()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-missing-exe", new Dictionary<string, string>());

        var result = await backend.StartAsync(job);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.Message.Should().Contain(LocalProcessParameterKeys.Executable);
    }

    [Fact]
    public async Task StartThenObserve_SuccessfulProcess_ReturnsSucceeded()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-success", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        });

        var start = await backend.StartAsync(job);
        start.Status.Should().Be(ExecutionJobStatus.Running);
        start.ProviderOperationId.Should().StartWith(LocalProcessPoolBatchComputeBackend.LaunchedMarkerPrefix);

        var running = job with { Status = ExecutionJobStatus.Running, ProviderOperationId = start.ProviderOperationId };
        var terminal = await WaitForTerminalAsync(backend, running);

        terminal.Status.Should().Be(ExecutionJobStatus.Succeeded);
        terminal.PercentComplete.Should().Be(100);
    }

    [Fact]
    public async Task StartThenObserve_NonZeroExit_ReturnsFailed()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-fail", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            // An invalid interval makes sleep exit 1 with a stderr message we tail into the failure detail.
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "not-a-number"
        });

        var start = await backend.StartAsync(job);
        var running = job with { Status = ExecutionJobStatus.Running, ProviderOperationId = start.ProviderOperationId };

        var terminal = await WaitForTerminalAsync(backend, running);

        terminal.Status.Should().Be(ExecutionJobStatus.Failed);
        terminal.Message.Should().Contain("exited with code");
    }

    [Fact]
    public async Task CancelAsync_RunningProcess_KillsAndReportsCancelled()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-cancel", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "30"
        });

        var start = await backend.StartAsync(job);
        start.Status.Should().Be(ExecutionJobStatus.Running);
        var running = job with { Status = ExecutionJobStatus.Running, ProviderOperationId = start.ProviderOperationId };

        var cancel = await backend.CancelAsync(running);
        cancel.Status.Should().Be(ExecutionJobStatus.Cancelled);

        var terminal = await WaitForTerminalAsync(backend, running);
        terminal.Status.Should().Be(ExecutionJobStatus.Cancelled);
    }

    [Fact]
    public async Task StartAsync_PoolCapReached_DefersSecondJob()
    {
        using var backend = CreateBackend(maxConcurrent: 1);
        var first = CreateJob("job-a", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "30"
        });
        var second = CreateJob("job-b", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        });

        var firstStart = await backend.StartAsync(first);
        firstStart.Status.Should().Be(ExecutionJobStatus.Running);

        var secondStart = await backend.StartAsync(second);
        secondStart.Status.Should().Be(ExecutionJobStatus.Provisioning);
        secondStart.ProviderOperationId.Should().StartWith(LocalProcessPoolBatchComputeBackend.PendingSubmissionMarkerPrefix);

        // Free the single slot and confirm the deferred job launches on the next observe.
        await backend.CancelAsync(first with { Status = ExecutionJobStatus.Running, ProviderOperationId = firstStart.ProviderOperationId });
        await WaitForTerminalAsync(backend, first with { Status = ExecutionJobStatus.Running, ProviderOperationId = firstStart.ProviderOperationId });

        var pending = second with { Status = ExecutionJobStatus.Provisioning, ProviderOperationId = secondStart.ProviderOperationId };
        var launched = await PollAsync(async () =>
        {
            var observation = await backend.ObserveAsync(pending);
            return observation.Status != ExecutionJobStatus.Provisioning ? observation : null;
        });

        launched.Status.Should().BeOneOf(ExecutionJobStatus.Running, ExecutionJobStatus.Succeeded);
    }

    [Fact]
    public async Task Resubmit_AfterTerminalObservation_RelaunchesSameOperation()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-retry", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            // Invalid interval => sleep exits non-zero, driving the job to Failed.
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "not-a-number"
        });

        var firstStart = await backend.StartAsync(job);
        firstStart.Status.Should().Be(ExecutionJobStatus.Running);

        var running = job with { Status = ExecutionJobStatus.Running, ProviderOperationId = firstStart.ProviderOperationId };
        var terminal = await WaitForTerminalAsync(backend, running);
        terminal.Status.Should().Be(ExecutionJobStatus.Failed);

        var requeued = job with { Status = ExecutionJobStatus.Queued, AttemptCount = 1 };
        LocalProcessPoolBatchComputeBackend.AcknowledgeCompletedAttempt(backend, requeued);
        var resubmit = await backend.StartAsync(requeued);

        resubmit.Status.Should().Be(ExecutionJobStatus.Running);
        resubmit.Message.Should().NotContain("already tracked");
        resubmit.ProviderOperationId.Should().StartWith(LocalProcessPoolBatchComputeBackend.LaunchedMarkerPrefix);

        // Drain the relaunched attempt so the backend disposes cleanly.
        await WaitForTerminalAsync(backend, job with
        {
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = resubmit.ProviderOperationId,
            AttemptCount = 2
        });
    }

    [Fact]
    public async Task ObserveAsync_PendingRetry_IgnoresEarlierFailure()
    {
        using var backend = CreateBackend();
        var job = CreateJob("pending-retry", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "not-a-number"
        });

        var start = await backend.StartAsync(job);
        (await WaitForTerminalAsync(backend, job with { ProviderOperationId = start.ProviderOperationId }))
            .Status.Should().Be(ExecutionJobStatus.Failed);

        var pending = job with
        {
            Status = ExecutionJobStatus.Provisioning,
            AttemptCount = 2,
            ProviderOperationId = LocalProcessPoolBatchComputeBackend.PendingSubmissionMarkerPrefix + job.OperationId
        };

        var next = await PollAsync(async () =>
        {
            var observation = await backend.ObserveAsync(pending);
            return observation.Status == ExecutionJobStatus.Provisioning ? null : observation;
        });
        next.Status.Should().Be(ExecutionJobStatus.Running);
    }

    [Fact]
    public async Task ReconcileAsync_OutcomeWriteFails_DoesNotReplaceRecoveredSuccess()
    {
        using var backend = CreateBackend();
        var job = CreateJob("recovered-success", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        });
        await backend.StartAsync(job);
        (await WaitForTerminalAsync(backend, job)).Status.Should().Be(ExecutionJobStatus.Succeeded);
        var pending = job with
        {
            Status = ExecutionJobStatus.Provisioning,
            AttemptCount = 1,
            ProviderOperationId = LocalProcessPoolBatchComputeBackend.PendingSubmissionMarkerPrefix + job.OperationId
        };

        var store = Substitute.For<IExecutionJobStore>();
        store.TryAcquireLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(true);
        store.GetAsync(job.OperationId, Arg.Any<CancellationToken>()).Returns(pending);
        store.TrySetAsync(Arg.Is<ExecutionJobRecord>(row => row.Status == ExecutionJobStatus.Succeeded),
                Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromException<bool>(new InvalidOperationException("Write failed")));
        var sut = new ExecutionJobReconciler(store, [backend], Substitute.For<IUniversalProgressStore>(),
            NullLogger<ExecutionJobReconciler>.Instance);

        await FluentActions.Awaiting(() => sut.ReconcileExecutionJobAsync(job.OperationId))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("Write failed");
        await store.DidNotReceive().TrySetAsync(Arg.Is<ExecutionJobRecord>(row => row.Status == ExecutionJobStatus.Failed),
            Arg.Any<TimeSpan?>(), Arg.Any<CancellationToken>());
        (await backend.ObserveAsync(pending)).Status.Should().Be(ExecutionJobStatus.Succeeded);
    }

    [Fact]
    public async Task ObserveAsync_AfterTerminalEviction_EchoesPersistedTerminalStatus()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-echo", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
        });

        var start = await backend.StartAsync(job);
        var running = job with
        {
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = start.ProviderOperationId,
            AttemptCount = 1
        };

        // A reconciliation conflict can leave the durable record Running after the first observation.
        var terminal = await WaitForTerminalAsync(backend, running);
        terminal.Status.Should().Be(ExecutionJobStatus.Succeeded);
        var replayedStart = await backend.StartAsync(job);
        replayedStart.Should().Be(start);
        var recovered = await backend.ObserveAsync(job);
        recovered.Status.Should().Be(ExecutionJobStatus.Succeeded);
        recovered.RecoveredAttemptCount.Should().Be(1);
        recovered.ProviderOperationId.Should().Be(start.ProviderOperationId);

        var persisted = running with { Status = ExecutionJobStatus.Succeeded };
        LocalProcessPoolBatchComputeBackend.AcknowledgeCompletedAttempt(backend, persisted);
        backend.TrackedExecutionCount.Should().Be(0);

        var afterEviction = await backend.ObserveAsync(persisted);

        afterEviction.Status.Should().Be(ExecutionJobStatus.Succeeded);
    }

    [Fact]
    public async Task ManualRetry_RelaunchesAfterCancellationBeforeSubmissionIsPersisted()
    {
        using var backend = CreateBackend();
        var job = CreateJob("cancelled-before-write", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "30"
        });
        await backend.StartAsync(job);
        var cancelled = await backend.CancelAsync(job);
        cancelled.RecoveredAttemptCount.Should().Be(1);
        (await WaitForTerminalAsync(backend, job)).Status.Should().Be(ExecutionJobStatus.Cancelled);

        var retry = job with
        {
            ManualRetryGeneration = 1,
            Spec = job.Spec with
            {
                Parameters = new Dictionary<string, string>
                {
                    [LocalProcessParameterKeys.Executable] = SleepPath,
                    [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0"
                }
            }
        };
        var submission = await backend.StartAsync(retry);
        var result = await WaitForTerminalAsync(backend, retry with
        {
            Status = submission.Status,
            AttemptCount = 1,
            ProviderOperationId = submission.ProviderOperationId
        });

        result.Status.Should().Be(ExecutionJobStatus.Succeeded);
    }

    [Fact]
    public async Task ObserveAsync_UnknownLaunchedOperation_ReturnsFailedProcessLost()
    {
        using var backend = CreateBackend();
        // A launched marker with no registry entry models a process lost to a host restart.
        var job = CreateJob("job-lost", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath
        }) with
        {
            Status = ExecutionJobStatus.Running,
            ProviderOperationId = LocalProcessPoolBatchComputeBackend.LaunchedMarkerPrefix + "job-lost"
        };

        var observation = await backend.ObserveAsync(job);

        observation.Status.Should().Be(ExecutionJobStatus.Failed);
        observation.Message.Should().Contain("no longer tracked");
    }

    [UnitTest]
    public async Task StartAsync_UnattestedExecutableWithVersionOne_FailsClosed()
    {
        using var backend = CreateBackend(workerContracts: []);
        var job = CreateJob("job-unattested-v1", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = ShPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "-c",
            [LocalProcessParameterKeys.ArgumentPrefix + "1"] = "exit 0"
        }, contractVersion: 1);

        var result = await backend.StartAsync(job);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.Message.Should().Contain("not registered");
    }

    [UnitTest]
    public async Task StartAsync_WorkingDirectoryOutsideWorkingRoot_RejectsLaunch()
    {
        var workingRoot = Directory.CreateTempSubdirectory("honua-lpp-root").FullName;
        var outsideDir = Path.Join(Path.GetTempPath(), $"honua-outside-{Guid.NewGuid():N}");
        try
        {
            using var backend = new LocalProcessPoolBatchComputeBackend(
                Options.Create(new LocalProcessPoolOptions
                {
                    MaxConcurrentProcesses = 1,
                    WorkingRoot = workingRoot,
                    WorkerContracts =
                    [
                        new LocalProcessWorkerContractOptions
                        {
                            Executable = SleepPath,
                            IsSelfContained = true,
                            MaxSupportedContractVersion = 1
                        }
                    ]
                }),
                NullLogger<LocalProcessPoolBatchComputeBackend>.Instance);

            var job = CreateJob("job-escape-wd", new Dictionary<string, string>
            {
                [LocalProcessParameterKeys.Executable] = SleepPath,
                [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0",
                [LocalProcessParameterKeys.WorkingDirectory] = outsideDir
            });

            var result = await backend.StartAsync(job);

            result.Status.Should().Be(ExecutionJobStatus.Failed);
            result.Message.Should().Contain(LocalProcessParameterKeys.WorkingDirectory);
            Directory.Exists(outsideDir).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    [UnitTest]
    public async Task StartAsync_BlockedEnvironmentInjectionVariable_RejectsLaunch()
    {
        using var backend = CreateBackend();
        var job = CreateJob("job-blocked-env", new Dictionary<string, string>
        {
            [LocalProcessParameterKeys.Executable] = SleepPath,
            [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "0",
            [LocalProcessParameterKeys.EnvironmentPrefix + "LD_PRELOAD"] = "/tmp/evil.so"
        });

        var result = await backend.StartAsync(job);

        result.Status.Should().Be(ExecutionJobStatus.Failed);
        result.Message.Should().Contain("LD_PRELOAD");
    }

    [UnitTest]
    public async Task CancelAsync_DeletesScratchDirectory()
    {
        var workingRoot = Directory.CreateTempSubdirectory("honua-lpp-evict").FullName;
        try
        {
            using var backend = new LocalProcessPoolBatchComputeBackend(
                Options.Create(new LocalProcessPoolOptions
                {
                    MaxConcurrentProcesses = 2,
                    WorkingRoot = workingRoot,
                    WorkerContracts =
                    [
                        new LocalProcessWorkerContractOptions
                        {
                            Executable = SleepPath,
                            IsSelfContained = true,
                            MaxSupportedContractVersion = 1
                        }
                    ]
                }),
                NullLogger<LocalProcessPoolBatchComputeBackend>.Instance);

            var job = CreateJob("job-cancel-evict", new Dictionary<string, string>
            {
                [LocalProcessParameterKeys.Executable] = SleepPath,
                [LocalProcessParameterKeys.ArgumentPrefix + "0"] = "30"
            });

            var start = await backend.StartAsync(job);
            start.Status.Should().Be(ExecutionJobStatus.Running);
            var scratchDir = Path.Join(workingRoot, "job-cancel-evict");
            Directory.Exists(scratchDir).Should().BeTrue();

            var cancel = await backend.CancelAsync(job with
            {
                Status = ExecutionJobStatus.Running,
                ProviderOperationId = start.ProviderOperationId
            });
            cancel.Status.Should().Be(ExecutionJobStatus.Cancelled);

            var persisted = ExecutionJobCancellationHelper.MergeBackendCancelObservation(job, cancel, DateTimeOffset.UtcNow);
            persisted.AttemptCount.Should().Be(1);
            LocalProcessPoolBatchComputeBackend.AcknowledgeCompletedAttempt(backend, persisted);
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(5)
                && (backend.TrackedExecutionCount > 0 || Directory.Exists(scratchDir)))
            {
                await Task.Delay(25);
            }

            backend.TrackedExecutionCount.Should().Be(0);
            Directory.Exists(scratchDir).Should().BeFalse();
        }
        finally
        {
            if (Directory.Exists(workingRoot))
            {
                Directory.Delete(workingRoot, recursive: true);
            }
        }
    }

    private static async Task<BatchComputeObservation> WaitForTerminalAsync(
        LocalProcessPoolBatchComputeBackend backend,
        ExecutionJobRecord job)
        => await PollAsync(async () =>
        {
            var observation = await backend.ObserveAsync(job);
            return observation.Status is ExecutionJobStatus.Succeeded
                or ExecutionJobStatus.Failed
                or ExecutionJobStatus.Cancelled
                ? observation
                : null;
        });

    private static async Task<BatchComputeObservation> PollAsync(Func<Task<BatchComputeObservation?>> probe)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            var result = await probe();
            if (result is not null)
            {
                return result;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("The local process did not reach the expected state within 15 seconds.");
    }

    private static LocalProcessPoolBatchComputeBackend CreateBackend(
        int maxConcurrent = 2,
        IReadOnlyList<LocalProcessWorkerContractOptions>? workerContracts = null,
        IReadOnlyDictionary<string, int>? executableContracts = null)
    {
        IReadOnlyList<LocalProcessWorkerContractOptions> contracts;
        if (workerContracts is not null)
        {
            contracts = workerContracts;
        }
        else if (executableContracts is not null)
        {
            contracts = executableContracts.Select(contract => new LocalProcessWorkerContractOptions
            {
                Executable = contract.Key,
                MaxSupportedContractVersion = contract.Value
            }).ToList();
        }
        else
        {
            contracts =
            [
                new LocalProcessWorkerContractOptions
                {
                    Executable = SleepPath,
                    IsSelfContained = true,
                    MaxSupportedContractVersion = RasterSourceContract.JobContractVersion
                }
            ];
        }

        return new LocalProcessPoolBatchComputeBackend(
            Options.Create(new LocalProcessPoolOptions
            {
                MaxConcurrentProcesses = maxConcurrent,
                WorkerContracts = [.. contracts]
            }),
            NullLogger<LocalProcessPoolBatchComputeBackend>.Instance);
    }

    private static ExecutionJobRecord CreateJob(
        string operationId,
        IReadOnlyDictionary<string, string> parameters,
        int contractVersion = 1)
    {
        var now = DateTimeOffset.UtcNow;
        return new ExecutionJobRecord
        {
            OperationId = operationId,
            Status = ExecutionJobStatus.Queued,
            CreatedAt = now,
            UpdatedAt = now,
            Spec = new ExecutionJobSpec
            {
                TargetKind = BatchComputeTargetKind.LocalProcess,
                Backend = LocalProcessPoolBatchComputeBackend.AdapterBackendName,
                Kind = ExecutionJobKind.Geoprocessing,
                WorkloadName = "test-workload",
                ContractVersion = contractVersion,
                Parameters = parameters
            }
        };
    }
}
