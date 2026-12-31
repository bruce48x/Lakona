using System.Xml.Linq;
using Lakona.VersionGuard.PackageVersions;

namespace Lakona.VersionGuard.HubVersions;

internal static class HubVersionProjectReader
{
    internal const string ProjectPath = "src/Lakona.Hub/Lakona.Hub.csproj";

    public static string Read(RepositorySnapshot snapshot)
    {
        var document = snapshot.RequireProject(ProjectPath);
        return document.Root?
                   .Elements("PropertyGroup")
                   .Elements("Version")
                   .Select(element => element.Value.Trim())
                   .FirstOrDefault(value => value.Length > 0)
               ?? throw new InvalidOperationException($"{ProjectPath} does not declare a Version at {snapshot.Name}.");
    }
}
