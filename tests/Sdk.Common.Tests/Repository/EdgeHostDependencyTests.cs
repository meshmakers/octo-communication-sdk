using System.Text.Json;
using System.Text.RegularExpressions;

namespace Sdk.Common.Tests.Repository;

/// <summary>
///     An edge adapter runs without any central database. These tests read the restored package graph of the
///     packages an edge host is built from and the project files of the repository.
/// </summary>
public class EdgeHostDependencyTests
{
    private static readonly string[] EdgeHostProjects = ["Sdk.Adapters", "Sdk.Pipeline", "Sdk.Common.Web"];

    private static readonly string[] ForbiddenPackageFragments = ["mongodb", "cratedb", "runtime.engine", "repository"];

    public static TheoryData<string> EdgeHostProjectNames()
    {
        var data = new TheoryData<string>();
        foreach (var project in EdgeHostProjects)
        {
            data.Add(project);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(EdgeHostProjectNames))]
    public void EdgeHostPackage_PullsInNoCentralDatabaseOrRepositoryPackage(string project)
    {
        var packages = RestoredPackages(project);

        Assert.NotEmpty(packages);
        var forbidden = packages
            .Where(name => ForbiddenPackageFragments.Any(f => name.Contains(f, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        Assert.True(forbidden.Count == 0,
            $"{project} pulls in {string.Join(", ", forbidden)}; an edge host must not depend on a central database.");
    }

    [Fact]
    public void ForbiddenFragments_WouldCatchTheCentralPackages()
    {
        string[] central =
        [
            "MongoDB.Driver", "Meshmakers.Octo.Runtime.Engine", "Meshmakers.Octo.Runtime.Repository",
            "Meshmakers.Octo.Services.CrateDb"
        ];

        Assert.All(central, name =>
            Assert.Contains(ForbiddenPackageFragments, f => name.Contains(f, StringComparison.OrdinalIgnoreCase)));
    }

    [Fact]
    public void EveryLiteDbReference_UsesTheOneRepositoryVersion()
    {
        var root = RepositoryRoot();
        var projects = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories))
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "samples"), "*.csproj", SearchOption.AllDirectories))
            .ToList();

        var references = projects
            .SelectMany(path => Regex.Matches(File.ReadAllText(path),
                    """<PackageReference\s+Include="LiteDB"\s+Version="([^"]*)"\s*/?>""")
                .Select(m => (Project: Path.GetFileName(path), Version: m.Groups[1].Value)))
            .ToList();

        Assert.NotEmpty(references);
        Assert.All(references, r => Assert.Equal("$(OctoLiteDbVersion)", r.Version));

        var props = File.ReadAllText(Path.Combine(root, "Directory.Build.props"));
        Assert.Contains("<OctoLiteDbVersion>", props);
        Assert.Contains("Code=\"OCTO0002\"", props);
    }

    private static List<string> RestoredPackages(string project)
    {
        var assetsFile = Path.Combine(RepositoryRoot(), "src", project, "obj", "project.assets.json");
        Assert.True(File.Exists(assetsFile), $"{assetsFile} is missing; restore the solution first.");

        using var document = JsonDocument.Parse(File.ReadAllText(assetsFile));
        var packages = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in document.RootElement.GetProperty("targets").EnumerateObject())
        {
            foreach (var library in target.Value.EnumerateObject())
            {
                if (library.Value.TryGetProperty("type", out var type) && type.GetString() == "package")
                {
                    packages.Add(library.Name.Split('/')[0]);
                }
            }
        }

        return packages.ToList();
    }

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "Octo.CommunicationSdk.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("The repository root (Octo.CommunicationSdk.slnx) was not found.");
    }
}
