using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ProjectTools.CommandLines;
using ProjectTools.Compilation;
using ProjectTools.Exceptions;
using ProjectTools.Extensions;
using ProjectTools.IO;
using ProjectTools.Platforms;
using ProjectTools.Processes;
using ProjectTools.Projects;

namespace ProjectTools.Commands;

// distributes a project declared with a PackageDefinition:
//   <root>/dist/<ProductName>/                 staged executable, module libraries and resources
//   <root>/dist/<ProductName>-<version>.zip    the same tree zipped (unless Zip = false)
//   -Publish=<directory>                       copies both artifacts to <directory>
// the module graph is the source of truth: the executable is the declared main module, the
// libraries are the dynamic-library closure of that module, and the resources are the
// CopyResourcesDirectories of every module in that closure plus the runtime directories the
// project declares for build-generated content. No project name or path is hardcoded.
public class Package : IExecutableCommand
{
    public string Name => "Package";

    public string Example { get; } = string.Join(" ",
        "-Project=/path/to/project",
        $"-Platform=[{string.Join("|", Enum.GetNames<ETargetPlatform>())}]",
        $"-Configuration=[{string.Join('|', Enum.GetNames<ECompileConfiguration>())}]",
        "[-Arch=x64|Arm64]",
        "[-Publish=/path/to/destination]",
        "[-Recompile]"
    );

    public bool Execute(IReadOnlyDictionary<string, ICommandLineArgument> Arguments)
    {
        string ProjectName = Arguments.GetArgumentValue<string>("Project", true) ?? "";
        string PlatformString = Arguments.GetArgumentValue<string>("Platform", true) ?? "";
        string ConfigurationString = Arguments.GetArgumentValue<string>("Configuration", true) ?? "";
        string ArchString = Arguments.GetArgumentValue<string>("Arch") ?? "";
        string PublishDirectory = Arguments.GetArgumentValue<string>("Publish") ?? "";

        ETargetPlatform CompilePlatform = PlatformString.ToEnum<ETargetPlatform>();
        ECompileConfiguration CompileConfiguration = ConfigurationString.ToEnum<ECompileConfiguration>();
        if (!ArchString.TryToEnum(out ETargetArch CompileArch))
        {
            CompileArch = ETargetArch.x64; // TODO: replace this with host arch
        }

        AHostPlatform HostPlatform = AHostPlatform.GetHost();
        if (!HostPlatform.SupportedTargetPlatforms.TryGetValue(CompilePlatform, out ATargetPlatform? TargetPlatform)) throw new TargetPlatformNotSupportedException(HostPlatform, CompilePlatform);

        ATargetPlatform.TargetPlatform = TargetPlatform;

        // the product name accepted by -Project is declared by the project definition, so the
        // definitions have to be loaded (not configured) before the project can be resolved
        ProjectFinder.CreateAndCompileProject(Environment.CurrentDirectory, ProjectName);

        AProjectDefinition Project = ProjectFinder.FindProjectOrPackage(ProjectName);
        PackageDefinition? Definition = Project.Package;

        if (Definition is null)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Project {Project.Name} has no package definition");
            Console.ResetColor();

            return false;
        }

        Console.WriteLine($"Packaging project {Project.Name} as {Definition.ProductName} for {TargetPlatform.Name}/{CompileConfiguration}");

        // the build stays in a single place: reuse the Compile command with the resolved project name
        Dictionary<string, ICommandLineArgument> CompileArguments = new(Arguments)
        {
            ["Project"] = new SingleValueArgument($"-Project={Project.Name}"),
        };

        if (!new Compile().Execute(CompileArguments))
        {
            return false;
        }

        try
        {
            return CreatePackage(Project, Definition, TargetPlatform, CompileConfiguration, PublishDirectory);
        }
        catch (PackageException Ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"Packaging {Definition.ProductName} failed: {Ex.Message}");
            Console.ResetColor();

            return false;
        }
    }

    private static bool CreatePackage(AProjectDefinition InProject, PackageDefinition InDefinition, ATargetPlatform InTargetPlatform, ECompileConfiguration InConfiguration, string InPublishDirectory)
    {
        ProjectDirectories.Create(InProject, InTargetPlatform, InConfiguration);

        DirectoryReference RootDirectory = Environment.CurrentDirectory;
        DirectoryReference BinariesDirectory = ProjectDirectories.Shared.CreateBaseConfigurationDirectory(ECompileBaseDirectory.Binaries);
        DirectoryReference DistDirectory = RootDirectory.Combine("dist");
        DirectoryReference StageDirectory = DistDirectory.Combine(InDefinition.ProductName);

        Dictionary<string, AModuleDefinition> Modules = [];
        Modules.AddFrom(InProject.GetModules(ETargetPlatform.Any), InProject.GetModules(InTargetPlatform.Platform));

        if (!Modules.TryGetValue(InDefinition.MainModule, out AModuleDefinition? MainModule))
        {
            throw new PackageException($"main module {InDefinition.MainModule} not found in project {InProject.Name}");
        }

        if (MainModule.BinaryType is not EModuleBinaryType.Application)
        {
            throw new PackageException($"main module {MainModule.Name} is {MainModule.BinaryType}, expected {EModuleBinaryType.Application}");
        }

        AModuleDefinition[] Closure = CollectModuleClosure(MainModule, InTargetPlatform.Platform);

        // the version is captured before staging so a publish never sees a half-written dist/
        string Version = InDefinition.Version ?? GetGitValue(InProject, "describe", "--tags", "--always", "--dirty");
        string Commit = GetGitValue(InProject, "rev-parse", "HEAD");

        if (StageDirectory.bExists) StageDirectory.Delete(true);
        StageDirectory.Create();

        LinkAction MainLink = new(MainModule, InTargetPlatform.Toolchain);
        // the reference cache may hold a stale "does not exist" from the build (LinkAction creates
        // the reference before linking), so refresh the state before trusting it
        MainLink.LinkedFile.UpdateExistance();

        if (!MainLink.LinkedFile.bExists)
        {
            throw new PackageException($"linked executable not found: {MainLink.LinkedFile.PlatformPath} (did the compilation succeed?)");
        }

        string ExecutableName = InDefinition.ExecutableName ?? MainLink.LinkedFile.Name;
        MainLink.LinkedFile.CopyTo(StageDirectory.CombineFile(ExecutableName), true, true);

        List<FileReference> PackagedLibraries = [];
        foreach (AModuleDefinition Module in Closure.OrderBy(Module => Module.Name, StringComparer.Ordinal))
        {
            // the main module binary is the executable, it is not copied as a library as well
            if (Module == MainModule || Module.BinaryType is not EModuleBinaryType.DynamicLibrary) continue;

            LinkAction Link = new(Module, InTargetPlatform.Toolchain);
            Link.LinkedFile.UpdateExistance();

            if (!Link.LinkedFile.bExists)
            {
                throw new PackageException($"linked library of module {Module.Name} not found: {Link.LinkedFile.PlatformPath} (did the compilation succeed?)");
            }

            Link.LinkedFile.CopyTo(StageDirectory.CombineFile(Link.LinkedFile.Name), true, true);
            PackagedLibraries.Add(Link.LinkedFile);
        }

        // resources follow the build: every module in the closure already copies its declared
        // directories beside the binaries, so the package copies those directories as they are
        HashSet<string> CopiedResourceDirectoryNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (AModuleDefinition Module in Closure.OrderBy(Module => Module.Name, StringComparer.Ordinal))
        {
            foreach (DirectoryReference ResourceDirectory in Module.CopyResourcesDirectories)
            {
                if (!CopiedResourceDirectoryNames.Add(ResourceDirectory.Name)) continue;

                DirectoryReference CopyDirectorySource = BinariesDirectory.Combine(ResourceDirectory.Name);
                if (!CopyDirectorySource.bExists)
                {
                    throw new PackageException($"resource directory '{ResourceDirectory.Name}' of module {Module.Name} was not copied by the build ({CopyDirectorySource.PlatformPath})");
                }

                CopyDirectory(CopyDirectorySource.PlatformPath, StageDirectory.Combine(ResourceDirectory.Name).PlatformPath);
            }
        }

        // build-generated runtime directories: a shader compiler action, for example, writes its
        // output directory beside the binaries without declaring it as copy-resources, so the
        // project lists it as a runtime directory instead of the tool knowing about that stage
        int RuntimeDirectoryCount = 0;
        foreach (string RuntimeDirectory in InDefinition.RuntimeDirectories)
        {
            DirectoryReference RuntimeDirectorySource = BinariesDirectory.Combine(RuntimeDirectory);
            if (!RuntimeDirectorySource.bExists)
            {
                throw new PackageException($"runtime directory '{RuntimeDirectory}' was not produced by the build ({RuntimeDirectorySource.PlatformPath})");
            }

            CopyDirectory(RuntimeDirectorySource.PlatformPath, StageDirectory.Combine(RuntimeDirectory).PlatformPath);
            RuntimeDirectoryCount++;
        }

        foreach (string ExtraFile in InDefinition.ExtraFiles)        {
            FileReference ExtraFileReference = InProject.RootDirectory.CombineFile(ExtraFile);
            if (!ExtraFileReference.bExists)
            {
                throw new PackageException($"extra file not found: {ExtraFileReference.PlatformPath}");
            }

            ExtraFileReference.CopyTo(StageDirectory.CombineFile(ExtraFileReference.Name), true, true);
        }

        foreach (string ExtraDirectory in InDefinition.ExtraDirectories)
        {
            DirectoryReference ExtraDirectoryReference = InProject.RootDirectory.Combine(ExtraDirectory);
            if (!ExtraDirectoryReference.bExists)
            {
                throw new PackageException($"extra directory not found: {ExtraDirectoryReference.PlatformPath}");
            }

            CopyDirectory(ExtraDirectoryReference.PlatformPath, StageDirectory.Combine(ExtraDirectoryReference.Name).PlatformPath);
        }

        // dependency safeguard: the declared module closure must be physically present in the
        // package before a manifest vouches for it (an actual PE import graph is not resolved)
        List<string> MissingArtifacts = [];
        FileReference StagedExecutable = StageDirectory.CombineFile(ExecutableName);
        StagedExecutable.UpdateExistance();
        if (!StagedExecutable.bExists) MissingArtifacts.Add(ExecutableName);
        foreach (FileReference Library in PackagedLibraries)
        {
            FileReference StagedLibrary = StageDirectory.CombineFile(Library.Name);
            StagedLibrary.UpdateExistance();
            if (!StagedLibrary.bExists) MissingArtifacts.Add(Library.Name);
        }

        if (MissingArtifacts.Count > 0)
        {
            throw new PackageException($"package is missing module binaries: {string.Join(", ", MissingArtifacts)}");
        }

        Console.WriteLine($"Staged {ExecutableName}, {PackagedLibraries.Count} module librar(y/ies), {CopiedResourceDirectoryNames.Count} resource director(y/ies), {RuntimeDirectoryCount} build runtime director(y/ies), {InDefinition.ExtraFiles.Length + InDefinition.ExtraDirectories.Length} extra entr(y/ies)");

        List<PackageManifestFile> Files = [];
        List<string> RelativePaths = [];
        foreach (FileReference StagedFile in StageDirectory.EnumerateFiles("*", SearchOption.AllDirectories))
        {
            string RelativePath = Path.GetRelativePath(StageDirectory.PlatformPath, StagedFile.PlatformPath).Replace('\\', '/');
            if (string.Equals(RelativePath, "manifest.json", StringComparison.Ordinal)) continue;

            RelativePaths.Add(RelativePath);
        }

        // a stable order makes two identical packages produce the same manifest (except created_utc)
        RelativePaths.Sort(StringComparer.Ordinal);

        long TotalSize = 0;
        foreach (string RelativePath in RelativePaths)
        {
            string StagedPath = Path.Combine(StageDirectory.PlatformPath, RelativePath.Replace('/', Path.DirectorySeparatorChar));
            FileInfo Info = new(StagedPath);

            using FileStream Stream = File.OpenRead(StagedPath);
            string Hash = Convert.ToHexString(SHA256.HashData(Stream)).ToLowerInvariant();

            Files.Add(new()
            {
                Path = RelativePath,
                Size = Info.Length,
                Sha256 = Hash,
            });

            TotalSize += Info.Length;
        }

        PackageManifest Manifest = new()
        {
            Product = InDefinition.ProductName,
            Version = Version,
            Commit = Commit,
            Platform = InTargetPlatform.Name,
            Configuration = InConfiguration.ToString(),
            CreatedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"),
            TotalFiles = Files.Count,
            TotalSize = TotalSize,
            Files = Files,
        };

        FileReference ManifestFile = StageDirectory.CombineFile("manifest.json");
        ManifestFile.WriteAllText(JsonSerializer.Serialize(Manifest, ManifestJsonOptions));

        Console.WriteLine($"Created {ManifestFile.PlatformRelativePath} ({Files.Count} files, {TotalSize} bytes)");

        FileReference? ZipArchiveFile = null;
        if (InDefinition.Zip)
        {
            string SafeVersion = Regex.Replace(Version, "[^0-9A-Za-z._-]", "_");

            // a package owns its zip artifacts: a stale zip from a previous version must not linger
            foreach (FileReference ExistingZip in DistDirectory.EnumerateFiles($"{InDefinition.ProductName}-*.zip"))
            {
                ExistingZip.Delete();
            }

            ZipArchiveFile = DistDirectory.CombineFile($"{InDefinition.ProductName}-{SafeVersion}.zip");
            ZipFile.CreateFromDirectory(StageDirectory.PlatformPath, ZipArchiveFile.PlatformPath, CompressionLevel.Optimal, true);
            ZipArchiveFile.UpdateExistance();

            Console.WriteLine($"Created {ZipArchiveFile.PlatformRelativePath} ({ZipArchiveFile.GetInfo().Length} bytes)");
        }

        if (!string.IsNullOrWhiteSpace(InPublishDirectory))
        {
            DirectoryReference PublishDirectory = Path.GetFullPath(InPublishDirectory);
            DirectoryReference PublishedProductDirectory = PublishDirectory.Combine(InDefinition.ProductName);

            if (PublishedProductDirectory.bExists) PublishedProductDirectory.Delete(true);
            PublishDirectory.Create();

            CopyDirectory(StageDirectory.PlatformPath, PublishedProductDirectory.PlatformPath);
            if (ZipArchiveFile is not null) ZipArchiveFile.CopyTo(PublishDirectory.CombineFile(ZipArchiveFile.Name), true, true);

            Console.WriteLine($"Published {InDefinition.ProductName}/{(ZipArchiveFile is null ? "" : $" + {ZipArchiveFile.Name}")} to {PublishDirectory.PlatformPath}");
        }

        return true;
    }

    // full transitive closure of a module, both the platform-independent and the platform-specific
    // dependency sets, which is exactly the set of binaries the main module can load
    private static AModuleDefinition[] CollectModuleClosure(AModuleDefinition InMainModule, ETargetPlatform InPlatform)
    {
        HashSet<AModuleDefinition> Closure = [];
        Queue<AModuleDefinition> Pending = new();

        Pending.Enqueue(InMainModule);

        while (Pending.TryDequeue(out AModuleDefinition? Module))
        {
            if (!Closure.Add(Module)) continue;

            foreach (AModuleDefinition Dependency in Module.GetDependencies(ETargetPlatform.Any)) Pending.Enqueue(Dependency);
            foreach (AModuleDefinition Dependency in Module.GetDependencies(InPlatform)) Pending.Enqueue(Dependency);
        }

        return [.. Closure];
    }

    private static string GetGitValue(AProjectDefinition InProject, params string[] InArguments)
    {
        string[] CommandLine = ["git", "-C", InProject.RootDirectory.PlatformPath, .. InArguments];

        ProcessResult Result = ProcessExecutorExtension.Run(CommandLine);

        string Value = Result.StandardOutput.Trim();
        if (!Result.bSuccess || string.IsNullOrEmpty(Value))
        {
            throw new PackageException($"git {string.Join(' ', InArguments)} failed in {InProject.RootDirectory.PlatformPath}: {Result.StandardError.Trim()}");
        }

        return Value;
    }

    private static void CopyDirectory(string InSourceDirectory, string InDestinationDirectory)
    {
        Directory.CreateDirectory(InDestinationDirectory);

        foreach (string SourceDirectory in Directory.EnumerateDirectories(InSourceDirectory, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(InDestinationDirectory, Path.GetRelativePath(InSourceDirectory, SourceDirectory)));
        }

        foreach (string SourceFile in Directory.EnumerateFiles(InSourceDirectory, "*", SearchOption.AllDirectories))
        {
            string DestinationFile = Path.Combine(InDestinationDirectory, Path.GetRelativePath(InSourceDirectory, SourceFile));
            Directory.CreateDirectory(Path.GetDirectoryName(DestinationFile)!);

            File.Copy(SourceFile, DestinationFile, true);
        }
    }

    private static readonly JsonSerializerOptions ManifestJsonOptions = new()
    {
        WriteIndented = true,
    };

    private sealed class PackageManifest
    {
        [JsonPropertyName("product")] public required string Product { get; init; }
        [JsonPropertyName("version")] public required string Version { get; init; }
        [JsonPropertyName("commit")] public required string Commit { get; init; }
        [JsonPropertyName("platform")] public required string Platform { get; init; }
        [JsonPropertyName("configuration")] public required string Configuration { get; init; }
        [JsonPropertyName("created_utc")] public required string CreatedUtc { get; init; }
        [JsonPropertyName("total_files")] public required int TotalFiles { get; init; }
        [JsonPropertyName("total_size")] public required long TotalSize { get; init; }
        [JsonPropertyName("files")] public required IReadOnlyList<PackageManifestFile> Files { get; init; }
    }

    private sealed class PackageManifestFile
    {
        [JsonPropertyName("path")] public required string Path { get; init; }
        [JsonPropertyName("size")] public required long Size { get; init; }
        [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
    }

    private sealed class PackageException(string InMessage) : ABaseException(InMessage);
}
