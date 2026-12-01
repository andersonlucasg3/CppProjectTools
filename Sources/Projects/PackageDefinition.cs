namespace ProjectTools.Projects;

// declarative description of how a project is distributed. The Package command consumes it:
// the main module is packaged as the executable, the transitive dynamic-library closure of that
// module is packaged beside it, and the resources copied by those modules are packaged as-is.
// nothing here is project-specific: the project owns the data, the command owns the procedure.
public class PackageDefinition
{
    // distributable name; also accepted by -Project so a product name resolves the project
    public required string ProductName { get; init; }

    // module whose linked binary becomes the package executable
    public required string MainModule { get; init; }

    // optional rename of the executable inside the package (e.g. internal App.exe -> Product.exe)
    public string? ExecutableName { get; init; }

    // extra files relative to the project root; staged by file name (README, licenses, ...)
    public string[] ExtraFiles { get; init; } = [];

    // extra directories relative to the project root; staged by directory name
    public string[] ExtraDirectories { get; init; } = [];

    // directories produced in the build binaries directory by something other than a module's
    // AddCopyResourcesFolders (for example shader output written by an additional compile action),
    // relative to Binaries/<platform>/<configuration>; staged when the build produced them
    public string[] RuntimeDirectories { get; init; } = [];

    // optional alternative names for -Project, on top of the project name and the product name
    public string[] Aliases { get; init; } = [];

    // whether to produce <ProductName>-<version>.zip beside the staged directory
    public bool Zip { get; init; } = true;

    // optional fixed version; when null the package uses git describe --tags --always --dirty
    public string? Version { get; init; }

    public bool MatchesName(string InName)
    {
        return string.Equals(ProductName, InName, StringComparison.OrdinalIgnoreCase)
            || Aliases.Contains(InName, StringComparer.OrdinalIgnoreCase);
    }
}
