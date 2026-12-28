// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Honua.CustomCode.Harness;

internal static class LaunchSandbox
{
    private const int PrSetDumpable = 4;
    private const int LinuxOpenReadOnly = 0;
    private const int LinuxOpenWriteOnly = 1;
    private const int LinuxOpenCreate = 0x40;
    private const int LinuxOpenAppend = 0x400;
    private const int LinuxOpenCloseOnExec = 0x80000;
    private const int DefaultFileMode = 0x1A4; // 0644

    private static readonly HashSet<string> AllowedAwsVars = new(StringComparer.Ordinal)
    {
        "AWS_REGION",
        "AWS_DEFAULT_REGION",
        "AWS_EC2_METADATA_DISABLED",
        "AWS_EXECUTION_ENV",
        "AWS_BATCH_JOB_ID",
        "AWS_BATCH_JOB_ATTEMPT",
        "AWS_BATCH_CE_NAME",
        "AWS_BATCH_JQ_NAME",
        "AWS_BATCH_JOB_MAIN_NODE_INDEX",
    };

    private static readonly HashSet<string> SafeChildEnvVars = new(StringComparer.Ordinal)
    {
        "PATH",
        "LANG",
        "LC_ALL",
        "TZ",
        "HOME",
        "DOTNET_ROOT",
        "DOTNET_CLI_HOME",
        "DOTNET_CLI_TELEMETRY_OPTOUT",
        "DOTNET_NOLOGO",
        "DOTNET_SKIP_FIRST_TIME_EXPERIENCE",
        "NUGET_PACKAGES",
        "NUGET_XMLDOC_MODE",
        "GDAL_DATA",
        "PROJ_LIB",
        "LD_LIBRARY_PATH",
        "GDAL_NUM_THREADS",
        "GDAL_DISABLE_READDIR_ON_OPEN",
        "GDAL_HTTP_MAX_REDIRECTS",
        "GDAL_PAM_ENABLED",
        "CPL_VSIL_CURL_ALLOWED_EXTENSIONS",
        "CURL_CA_BUNDLE",
        "SSL_CERT_FILE",
    };

    public static bool IsRunningAsRoot()
        => !OperatingSystem.IsWindows() && GetEffectiveUserId() == 0;

    public static IReadOnlyList<string> FindForbiddenEnvironmentVariables(IDictionary environment)
    {
        var forbidden = new List<string>();
        foreach (DictionaryEntry entry in environment)
        {
            var name = (string)entry.Key;
            if (IsForbiddenEnvVar(name))
            {
                forbidden.Add(name);
            }
        }

        forbidden.Sort(StringComparer.Ordinal);
        return forbidden;
    }

    public static Dictionary<string, string> BuildChildEnvironment(IDictionary source)
    {
        var childEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (DictionaryEntry entry in source)
        {
            var name = (string)entry.Key;
            if (entry.Value is string value && IsAllowedChildEnvVar(name))
            {
                childEnv[name] = value;
            }
        }

        childEnv["AWS_EC2_METADATA_DISABLED"] = "true";
        if (!childEnv.TryGetValue(EventJournal.PathEnvName, out var existingEvents) || string.IsNullOrWhiteSpace(existingEvents))
        {
            var workDir = childEnv.TryGetValue("HONUA_CUSTOMCODE_WORKDIR", out var configuredWorkDir) && !string.IsNullOrWhiteSpace(configuredWorkDir)
                ? configuredWorkDir
                : "/work/out";
            childEnv[EventJournal.PathEnvName] = DefaultIsolatedEventsPath(workDir);
        }

        return childEnv;
    }

    public static string DefaultIsolatedEventsPath(string workDirectory)
    {
        var fullWork = Path.GetFullPath(workDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parent = Path.GetDirectoryName(fullWork);
        var root = string.IsNullOrEmpty(parent) ? Path.GetTempPath() : parent;
        return Path.Join(root, ".honua-harness", EventJournal.FileName);
    }

    public static void ScrubCurrentProcessEnvironment(IReadOnlyDictionary<string, string> keep)
    {
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            var name = (string)entry.Key;
            if (!keep.ContainsKey(name))
            {
                Environment.SetEnvironmentVariable(name, null);
            }
        }
    }

    public static void DisableProcessDumping()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        _ = Prctl(PrSetDumpable, 0, 0, 0, 0);
    }

    public static bool TryExecCredentialFreeChildOnLinux(
        string assemblyLocation,
        IReadOnlyDictionary<string, string> childEnv)
    {
        if (!OperatingSystem.IsLinux())
        {
            return false;
        }

        var executable = ResolveLinuxExecutablePath();
        if (string.IsNullOrWhiteSpace(executable))
        {
            return false;
        }

        var args = BuildLinuxExecArguments(executable, assemblyLocation);
        return InvokeLinuxExecve(executable, args, childEnv);
    }

    public static FileStream OpenReadNoFollow(string path)
    {
        if (IsReparsePoint(path))
        {
            throw new IOException("Output artifacts cannot be symbolic links.");
        }

        if (OperatingSystem.IsLinux() && GetLinuxNoFollowFlag() is > 0 and var noFollow)
        {
            var fd = OpenFile(path, LinuxOpenReadOnly | noFollow | LinuxOpenCloseOnExec, 0);
            if (fd < 0)
            {
                throw new IOException($"Unable to safely open file without following symbolic links (errno {Marshal.GetLastPInvokeError()}).");
            }

            var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            try
            {
                return new FileStream(handle, FileAccess.Read);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        return File.OpenRead(path);
    }

    public static FileStream OpenAppendNoFollow(string path)
    {
        if (File.Exists(path) && IsReparsePoint(path))
        {
            throw new IOException("Event journal path cannot be a symbolic link.");
        }

        if (OperatingSystem.IsLinux() && GetLinuxNoFollowFlag() is > 0 and var noFollow)
        {
            var flags = LinuxOpenWriteOnly | LinuxOpenCreate | LinuxOpenAppend | noFollow | LinuxOpenCloseOnExec;
            var fd = OpenFile(path, flags, DefaultFileMode);
            if (fd < 0)
            {
                throw new IOException($"Unable to safely open event journal without following symbolic links (errno {Marshal.GetLastPInvokeError()}).");
            }

            var handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            try
            {
                return new FileStream(handle, FileAccess.Write);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        return File.Open(path, FileMode.Append, FileAccess.Write, FileShare.Read);
    }

    internal static bool IsReparsePoint(string path)
        => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

    private static bool IsForbiddenEnvVar(string name)
        => (name.StartsWith("AWS_", StringComparison.Ordinal) && !AllowedAwsVars.Contains(name))
           || name.StartsWith("AZURE_", StringComparison.Ordinal)
           || name.StartsWith("GOOGLE_", StringComparison.Ordinal)
           || name.StartsWith("VAULT_", StringComparison.Ordinal)
           || name == "CLOUDSDK_CONFIG";

    private static bool IsAllowedChildEnvVar(string name)
        => SafeChildEnvVars.Contains(name)
           || name.StartsWith("CUSTOMCODE_", StringComparison.Ordinal)
           || name.StartsWith("HONUA_", StringComparison.Ordinal);

    private static string? ResolveLinuxExecutablePath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath))
        {
            return processPath;
        }

        return File.Exists("/usr/bin/dotnet") ? "/usr/bin/dotnet" : null;
    }

    private static string[] BuildLinuxExecArguments(string executable, string assemblyLocation)
    {
        var fileName = Path.GetFileName(executable);
        return string.Equals(fileName, "dotnet", StringComparison.Ordinal)
            ? [executable, assemblyLocation, "--credential-free-child"]
            : [executable, "--credential-free-child"];
    }

    private static bool InvokeLinuxExecve(
        string executable,
        string[] args,
        IReadOnlyDictionary<string, string> childEnv)
    {
        var allocated = new List<IntPtr>(args.Length + childEnv.Count + 1);
        try
        {
            var pathPtr = AllocateUtf8(executable, allocated);
            var argv = AllocateStringArray(args, allocated);
            var envEntries = childEnv.Select(pair => $"{pair.Key}={pair.Value}").ToArray();
            var envp = AllocateStringArray(envEntries, allocated);
            _ = Execve(pathPtr, argv, envp);
            return false;
        }
        finally
        {
            foreach (var ptr in allocated)
            {
                Marshal.FreeCoTaskMem(ptr);
            }
        }
    }

    private static IntPtr AllocateUtf8(string value, List<IntPtr> allocated)
    {
        var ptr = Marshal.StringToCoTaskMemUTF8(value);
        allocated.Add(ptr);
        return ptr;
    }

    private static IntPtr[] AllocateStringArray(string[] values, List<IntPtr> allocated)
    {
        var array = new IntPtr[values.Length + 1];
        for (var i = 0; i < values.Length; i++)
        {
            array[i] = AllocateUtf8(values[i], allocated);
        }

        array[values.Length] = IntPtr.Zero;
        return array;
    }

    private static int GetLinuxNoFollowFlag()
        => RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X64 or Architecture.X86 => 0x20000,
            Architecture.Arm64 or Architecture.Arm => 0x10000,
            _ => 0,
        };

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint GetEffectiveUserId();

    [DllImport("libc", EntryPoint = "prctl", SetLastError = true)]
    private static extern int Prctl(int option, nuint arg2, nuint arg3, nuint arg4, nuint arg5);

    [DllImport("libc", EntryPoint = "execve", SetLastError = true)]
    private static extern int Execve(IntPtr pathname, IntPtr[] argv, IntPtr[] envp);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int OpenFile(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string pathname,
        int flags,
        int mode);
}
