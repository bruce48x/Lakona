using System.Xml.Linq;

namespace Lakona.ProjectSystem;

// Preview never runs MSBuild. Only make decisions that can be proved from
// direct, unconditional inputs in a standard host project.
internal sealed class ServerAppProject(XDocument xml)
{
    internal void RequireStandardHost()
    {
        var targets = xml.Descendants("TargetFramework").Where(x => x.Parent?.Name == "PropertyGroup").ToArray();
        if (xml.Root?.Name != "Project" || targets.Length != 1 || targets[0].Value.Trim() != "net10.0" ||
            Conditional(targets[0]) || xml.Descendants("TargetFrameworks").Any() ||
            xml.Descendants("ManagePackageVersionsCentrally").Any() ||
            xml.Descendants("Import").Any(i => ((string?)i.Attribute("Project"))?.Replace('\\', '/') != "../BuildTag.props"))
            throw Manual("target framework, imported targets and package references");
    }

    internal string? VersionOf(string package)
    {
        var matches = xml.Descendants("PackageReference").Where(item =>
            item.Attributes().Any(a => a.Name.LocalName is "Include" or "Update" or "Remove" &&
                a.Value.Split(';').Any(name => name.Trim().Equals(package, StringComparison.OrdinalIgnoreCase)))).ToArray();
        if (matches.Length == 0) return null;
        if (matches.Length != 1) throw Manual(package);
        var reference = matches[0];
        var versions = reference.Attributes("Version").Select(a => a.Value)
            .Concat(reference.Elements("Version").Select(v => v.Value)).ToArray();
        if (reference.Parent?.Name != "ItemGroup" || reference.Parent.Parent != xml.Root ||
            !package.Equals((string?)reference.Attribute("Include"), StringComparison.OrdinalIgnoreCase) ||
            Conditional(reference) || reference.Descendants().Any(Conditional) || versions.Length != 1 ||
            !Version.TryParse(versions[0].Trim().Split('-', '+')[0], out _) || versions[0].Contains('$') ||
            reference.Attributes().Any(a => a.Name.LocalName is not ("Include" or "Version" or "PrivateAssets")) ||
            reference.Elements().Any(e => e.Name.LocalName is not ("Version" or "PrivateAssets")))
            throw Manual(package);
        return versions[0].Trim();
    }

    private static bool Conditional(XElement element) =>
        element.AncestorsAndSelf().Any(e => e.Attribute("Condition") != null || e.Name.LocalName == "Choose");

    private static InvalidOperationException Manual(string input) =>
        new($"Review {input} in Server.App.csproj. Configure the net10.0 dependency and required assets manually.");
}
