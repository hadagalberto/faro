using System.Diagnostics;
using Xunit;

namespace Faro.Tests.Persistence;

/// <summary>
/// Launches the prebuilt <c>tests/Faro.CrashWorker</c> (built alongside this project through a
/// non-referencing ProjectReference) with the same configuration and target framework as the
/// running tests. Launching the dll instead of <c>dotnet run</c> avoids concurrent restores and
/// builds racing on the worker's <c>obj/</c> folder when several crash tests run in parallel.
/// </summary>
internal static class CrashWorkerProcess
{
    internal static string DllPath()
    {
        var baseDirectory = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        string targetFramework = baseDirectory.Name;        // e.g. net10.0
        string configuration = baseDirectory.Parent!.Name;  // e.g. Release
        string dll = Path.Combine(
            RepositoryRoot(), "tests", "Faro.CrashWorker", "bin", configuration, targetFramework, "Faro.CrashWorker.dll");
        Assert.True(File.Exists(dll), $"crash worker not built at {dll}");
        return dll;
    }

    internal static ProcessStartInfo StartInfo(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(DllPath());
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        // FailFast writes a crash dump request on some hosts; keep the child quiet and fast.
        start.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        return start;
    }

    /// <summary>Same as <see cref="StartInfo"/>, with stdin redirected so the test can signal the worker.</summary>
    internal static ProcessStartInfo StartInfoWithInput(params string[] arguments)
    {
        ProcessStartInfo start = StartInfo(arguments);
        start.RedirectStandardInput = true;
        return start;
    }

    /// <summary>Runs the worker to completion and returns its exit code and output.</summary>
    internal static (int ExitCode, string Output) Run(params string[] arguments)
    {
        using Process? child = Process.Start(StartInfo(arguments));
        Assert.NotNull(child);
        Task<string> stdout = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        Task<string> stderr = child.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        Assert.True(child.WaitForExit(TimeSpan.FromMinutes(3)), "crash worker timed out");
        child.WaitForExit();
        return (child.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
    }

    internal static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Faro.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        return dir.FullName;
    }
}
