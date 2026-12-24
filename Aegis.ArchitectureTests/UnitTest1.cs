namespace Aegis.ArchitectureTests;

using System.Xml.Linq;

public sealed class ProjectStructureTests
{
    [Fact]
    public void ProjectsTargetNet11()
    {
        var projects = GetProductionProjects();

        Assert.NotEmpty(projects);
        Assert.All(projects, project =>
        {
            var target = Path.GetFileNameWithoutExtension(project) is "Aegis.Api" or "Aegis.Providers.WindowsMl" or
                "Aegis.LiveValidation" ? "net11.0-windows10.0.18362.0" : "net11.0";
            Assert.Equal(target, XDocument.Load(project).Root?
                .Element("PropertyGroup")?
                .Element("TargetFramework")?
                .Value);
        });
    }

    [Fact]
    public void ProjectReferencesAreAcyclic()
    {
        var projects = GetProductionProjects();
        var projectPaths = projects.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var references = projects.ToDictionary(
            project => project,
            project => XDocument.Load(project)
                .Descendants("ProjectReference")
                .Select(reference => Path.GetFullPath(Path.Combine(
                    Path.GetDirectoryName(project)!,
                    reference.Attribute("Include")!.Value)))
                .Where(projectPaths.Contains)
                .ToArray(),
            StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool HasCycle(string project)
        {
            if (visiting.Contains(project))
            {
                return true;
            }

            if (!visited.Add(project))
            {
                return false;
            }

            visiting.Add(project);
            var containsCycle = references[project].Any(HasCycle);
            visiting.Remove(project);
            return containsCycle;
        }

        Assert.DoesNotContain(projects, HasCycle);
    }

    [Fact]
    public void ProductionLibrariesDoNotDependOnApplicationHosts()
    {
        var projects = GetProductionProjects();

        foreach (var project in projects.Where(project =>
                     !Path.GetFileName(project).Equals("Aegis.Api.csproj", StringComparison.OrdinalIgnoreCase) &&
                     !Path.GetFileName(project).Equals("Aegis.Web.csproj", StringComparison.OrdinalIgnoreCase)))
        {
            var references = XDocument.Load(project).Descendants("ProjectReference");

            Assert.DoesNotContain(references, reference =>
                Path.GetFileNameWithoutExtension(reference.Attribute("Include")!.Value)
                    is "Aegis.Api" or "Aegis.Web");
        }
    }

    private static string[] GetProductionProjects()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Aegis.sln")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);

        return Directory.GetFiles(directory!.FullName, "Aegis.*.csproj", SearchOption.AllDirectories)
            .Where(project => !Path.GetRelativePath(directory.FullName, project)
                .StartsWith($"samples{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(project => !Path.GetFileName(project).EndsWith("Tests.csproj", StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }
}
