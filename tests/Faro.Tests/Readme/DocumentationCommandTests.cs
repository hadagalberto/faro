#if NET10_0_OR_GREATER
using System.Diagnostics;
using Faro.Tests.Persistence;
using Xunit;

namespace Faro.Tests.Readme;

public sealed class DocumentationCommandTests : PersistenceTestBase
{
    [Theory]
    [InlineData("README.md", "*")]
    [InlineData("README.pt-BR.md", "*")]
    [InlineData("docs/tuning.md", "*DistanceKernels*")]
    [InlineData("docs/tuning.md", "*FlatSearch*")]
    public void DocumentedBenchmarkFiltersSelectRealBenchmarks(string document, string filter)
    {
        // BenchmarkDotNet's --list flat resolves the same filter without timing or worker builds.
        // https://benchmarkdotnet.org/articles/guides/console-args.html
        string line = Assert.Single(File.ReadLines(Path.Combine(CrashWorkerProcess.RepositoryRoot(), document)),
            line => line.StartsWith("dotnet run ", StringComparison.Ordinal) && line.EndsWith($"--filter '{filter}'", StringComparison.Ordinal));
        (int exit, string output) = Run("Faro.Benchmarks", line.Split(" -- ")[1].Replace("'", "").Split(' ').Concat(["--list", "flat"]));
        Assert.Equal(0, exit);
        Assert.Contains("Faro.Benchmarks." + filter.Replace("*", ""), output, StringComparison.Ordinal);
        Assert.DoesNotContain("No benchmarks", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("random", "synthetic random Gaussian")]
    [InlineData("clustered", "synthetic clustered Gaussian (50 centroids)")]
    [InlineData("text:", "text vectors.txt")]
    public void DocumentedAnnModesRunOnSmallSyntheticData(string mode, string description)
    {
        string path = Path.Combine(Root, "vectors.txt");
        if (mode == "text:")
        {
            // Eight distinct one-hot directions, plus a query equal to the first row.
            File.WriteAllLines(path, Enumerable.Range(0, 9).Select(i =>
                $"token{i} " + string.Join(' ', Enumerable.Range(0, 8).Select(d => i % 8 == d ? "1" : "0"))));
        }

        string docs = Path.Combine(CrashWorkerProcess.RepositoryRoot(), "docs", "tuning.md");
        string line = Assert.Single(File.ReadLines(docs), line =>
            line.StartsWith("dotnet run ", StringComparison.Ordinal) && line.Contains($"--data {mode}", StringComparison.Ordinal));
        string[] args = line.Split(" -- ")[1].Split(' ');
        if (mode == "text:")
        {
            args[1] = "text:" + path;
        }

        // With ef at least the number of nodes, the exact one-hot self-match has recall 1.
        (int exit, string output) = Run("Faro.AnnCompare",
            args.Concat(["--n", "8", "--queries", "1", "--dim", "8", "--k", "1", "--ef", "8"]));
        Assert.Equal(0, exit);
        Assert.Contains($"# {description}: 8 vectors x 8 dims, 1 queries, k = 1", output, StringComparison.Ordinal);
        Assert.Contains("| 8 | 1.000 | 1.000 |", output, StringComparison.Ordinal);
    }

    [Fact]
    public void DocumentedDownloadCommandStagesTheExpectedDataFileOffline()
    {
        string repository = CrashWorkerProcess.RepositoryRoot();
        string command = Assert.Single(File.ReadLines(Path.Combine(repository, "docs", "tuning.md")),
            line => line.StartsWith("sh benchmarks/", StringComparison.Ordinal));
        string script = command[3..];
        string localScript = Path.Combine(Root, script);
        Directory.CreateDirectory(Path.GetDirectoryName(localScript)!);
        File.Copy(Path.Combine(repository, script), localScript);
        // Test the script's vendor URL, archive name, extracted filename, and repeat-run behavior.
        // These shell fixtures control both external steps and never run the system curl or unzip.
        var start = new ProcessStartInfo("sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Root,
        };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("""
            curl() {
                [ "${FARO_TEST_DOWNLOAD_FORBIDDEN:-}" != 1 ] || exit 15
                [ "$4" = -o ] && [ "$6" = https://nlp.stanford.edu/data/glove.6B.zip ] || exit 12
                printf 'synthetic archive\n' > "$5"
            }
            unzip() {
                [ "$1" = -o ] && [ "$3" = glove.6B.100d.txt ] && [ "$4" = -d ] || exit 13
                [ "$(cat "$2")" = 'synthetic archive' ] || exit 14
                printf 'synthetic 1 0\n' > "$5/$3"
            }
            . "$0"
            """.ReplaceLineEndings("\n"));
        // Preserve the script's $0 so its output directory is resolved just as in the README.
        start.ArgumentList.Add(script);
        (int exit, string output) = CrashWorkerProcess.Run(start);
        Assert.True(exit == 0, $"sh exited with {exit}: {output}");
        string staged = Path.Combine(Path.GetDirectoryName(localScript)!, "data");
        Assert.Equal("synthetic 1 0\n", File.ReadAllText(Path.Combine(staged, "glove.6B.100d.txt")));
        Assert.False(File.Exists(Path.Combine(staged, "glove.6B.zip")));
        // The documented command can be run again without re-downloading the file.
        start.Environment["FARO_TEST_DOWNLOAD_FORBIDDEN"] = "1";
        Assert.Equal(0, CrashWorkerProcess.Run(start).ExitCode);
    }

    private static (int ExitCode, string Output) Run(string project, IEnumerable<string> arguments)
    {
        var framework = new DirectoryInfo(AppContext.BaseDirectory);
        string dll = Path.Combine(CrashWorkerProcess.RepositoryRoot(), "benchmarks", project, "bin",
            framework.Parent!.Name, framework.Name, project + ".dll");
        Assert.True(File.Exists(dll), $"benchmark host was not built at {dll}");
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = CrashWorkerProcess.RepositoryRoot(),
        };
        start.ArgumentList.Add(dll);
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        return CrashWorkerProcess.Run(start);
    }
}
#endif
