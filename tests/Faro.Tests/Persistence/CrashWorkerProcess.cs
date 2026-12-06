using System.Diagnostics;
using System.Text;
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
            CreateNoWindow = true,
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
    internal static (int ExitCode, string Output) Run(params string[] arguments) => Run(StartInfo(arguments));

    internal static (int ExitCode, string Output) Run(ProcessStartInfo start)
    {
        using Process? child = Process.Start(start);
        Assert.NotNull(child);
        using CancellationTokenSource deadline = Deadline();
        try
        {
            Task<string> stdout = Capture(child.StandardOutput, deadline.Token);
            Task<string> stderr = Capture(child.StandardError, deadline.Token);
            child.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            return (child.ExitCode, stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult());
        }
        finally
        {
            KillIfRunning(child);
        }
    }

    internal static CancellationTokenSource Deadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(1));
        return deadline;
    }

    internal static void KillIfRunning(Process child)
    {
        if (!child.HasExited)
        {
            try
            {
                child.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) when (child.HasExited)
            {
            }
        }

        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(10)), "crash worker did not exit");
    }

    internal static async Task<string> Capture(StreamReader reader, CancellationToken token)
    {
        const int Limit = 8 * 1024;
        var buffer = new char[1024];
        var output = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) != 0)
        {
            output.Append(buffer, 0, Math.Min(read, Limit - output.Length));
        }

        return output.ToString();
    }

    internal static async Task<string?> ReadStatus(StreamReader reader, CancellationToken token)
    {
        var line = new char[64];
        int written = 0;
        while (written < line.Length)
        {
            if (await reader.ReadAsync(line.AsMemory(written, 1), token).ConfigureAwait(false) == 0)
            {
                return written == 0 ? null : new string(line, 0, written);
            }

            if (line[written] == '\n')
            {
                return new string(line, 0, written).TrimEnd('\r');
            }

            written++;
        }

        throw new InvalidDataException("crash worker status exceeded its line limit");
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
