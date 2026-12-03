using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Faro.Tests.Packaging;

/// <summary>
/// Improvement item 9: package metadata that is easy to break silently. The expected values come
/// from the repository files themselves (CHANGELOG.md, README.md, assets/), not from the build.
/// The package contents are checked in CI after <c>dotnet pack</c> (see the "pack" job).
/// </summary>
public class PackagingTests
{
    [Fact]
    public void VersionPrefix_MatchesTopChangelogVersion()
    {
        string root = RepositoryRoot();
        XDocument props = XDocument.Load(Path.Combine(root, "Directory.Build.props"));
        string prefix = props.Descendants("VersionPrefix").Single().Value.Trim();

        string changelog = File.ReadAllText(Path.Combine(root, "CHANGELOG.md"));
        Match top = Regex.Match(changelog, @"^## \[(?<version>\d+\.\d+\.\d+)\]", RegexOptions.Multiline);
        Assert.True(top.Success, "CHANGELOG.md has no version heading");
        Assert.Equal(top.Groups["version"].Value, prefix);
    }

    [Theory]
    [InlineData("src/Faro/Faro.csproj")]
    [InlineData("src/Faro.VectorData/Faro.VectorData.csproj")]
    public void PackableProjects_ShipReadmeIconDocsAndSymbols(string project)
    {
        string root = RepositoryRoot();
        string projectPath = Path.Combine(root, project);
        XDocument csproj = XDocument.Load(projectPath);
        XDocument props = XDocument.Load(Path.Combine(root, "Directory.Build.props"));

        Assert.Equal("true", csproj.Descendants("GenerateDocumentationFile").Single().Value);
        Assert.Equal("README.md", csproj.Descendants("PackageReadmeFile").Single().Value);
        Assert.Equal("true", csproj.Descendants("EnablePackageValidation").Single().Value);
        Assert.Equal("icon.png", props.Descendants("PackageIcon").Single().Value);
        Assert.Equal("true", props.Descendants("IncludeSymbols").Single().Value);
        Assert.Equal("snupkg", props.Descendants("SymbolPackageFormat").Single().Value);

        // Every packed file must exist on disk, or pack fails late (or ships an empty readme).
        string projectDir = Path.GetDirectoryName(projectPath)!;
        string[] packed = csproj.Descendants("None")
            .Where(item => (string?)item.Attribute("Pack") == "true")
            .Select(item => item.Attribute("Include")!.Value)
            .ToArray();
        Assert.Contains(packed, item => item.EndsWith("README.md", StringComparison.Ordinal));
        Assert.Contains(packed, item => item.EndsWith("icon.png", StringComparison.Ordinal));
        foreach (string item in packed)
        {
            string full = Path.GetFullPath(Path.Combine(projectDir, item.Replace('\\', Path.DirectorySeparatorChar)));
            Assert.True(File.Exists(full), $"{project} packs missing file {item}");
        }
    }

    [Fact]
    public void Readme_HasAnInstallSection()
    {
        string readme = File.ReadAllText(Path.Combine(RepositoryRoot(), "README.md"));
        Assert.Contains("## Install", readme);
        Assert.Contains("git clone https://github.com/hadagalberto/faro", readme);
    }

    // 2026-12 review follow-up: README.md said "Status — Milestone 7" while the
    // package version is 0.8.0. The status line must name the version that
    // Directory.Build.props builds, not an old milestone number.
    [Theory]
    [InlineData("README.md")]
    [InlineData("README.pt-BR.md")]
    public void Readme_StatusLineNamesTheCurrentVersion(string readmeName)
    {
        string root = RepositoryRoot();
        XDocument props = XDocument.Load(Path.Combine(root, "Directory.Build.props"));
        string prefix = props.Descendants("VersionPrefix").Single().Value.Trim();

        string readme = File.ReadAllText(Path.Combine(root, readmeName));
        string status = Assert.Single(
            readme.Split('\n'),
            line => line.StartsWith("> **Status", StringComparison.Ordinal));
        Assert.Contains(prefix, status, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(Milestone|Marco) \d", status);
    }

    private static string RepositoryRoot()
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
