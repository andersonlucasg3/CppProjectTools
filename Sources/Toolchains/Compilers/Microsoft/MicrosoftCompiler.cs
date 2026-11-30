using System.Runtime.InteropServices;
using ProjectTools.Compilation;
using ProjectTools.Extensions;
using ProjectTools.IO;
using ProjectTools.Platforms;
using ProjectTools.Processes;
using ProjectTools.Projects;

namespace ProjectTools.Toolchains.Compilers.Windows;

public class WindowsCompiler(string InClangPath, string InLinkPath) : ACppCompiler
{
    private readonly string _clangPath = InClangPath;
    private readonly string _linkPath = InLinkPath;

    // queried once per process; null means the query failed and was already reported to the console
    private readonly Lazy<string?> _compilerResourceDirectory = new(() => ResolveCompilerResourceDirectory(InClangPath));

    private int _bReportedMissingCompilerRuntimeLibrary;

    public override string[] GetCompileCommandLine(CompileCommandInfo InCompileCommandInfo)
    {
        return [
            _clangPath,
            "/showIncludes",
            "/c",
            InCompileCommandInfo.TargetFile.PlatformPath,
            $"/I{InCompileCommandInfo.SourcesDirectory.PlatformPath}",
            .. InCompileCommandInfo.HeaderSearchPaths.Select(IncludeDirectory => $"/I{IncludeDirectory.PlatformPath}"),
            $"/Fo{InCompileCommandInfo.ObjectFile.PlatformPath}",
            "/std:c++20",
            "/W4",
            "/EHsc",
            "/GR",
            .. InCompileCommandInfo.CompilerDefinitions.Select(Define => $"/D{Define}"),
            .. GetCompilerOptimizationArguments(InCompileCommandInfo.Configuration),
        ];
    }

    public override string[] GetLinkCommandLine(LinkCommandInfo InLinkCommandInfo)
    {
        // a static library is not linked: the object files are archived in llvm-lib (/lib) mode
        if (InLinkCommandInfo.Module.BinaryType is EModuleBinaryType.StaticLibrary)
        {
            return GetStaticLibraryLinkCommandLine(InLinkCommandInfo);
        }

        List<string> CommandLine = [
            _linkPath,
            .. InLinkCommandInfo.ObjectFiles.Select(ObjectFile => ObjectFile.PlatformPath),
            GetLinkArgumentForBinaryType(InLinkCommandInfo.Module.BinaryType),
            $"/OUT:{InLinkCommandInfo.LinkedFile.PlatformPath}",
            .. InLinkCommandInfo.LinkWithLibraries.Select(LinkLibrary => $"/defaultlib:{LinkLibrary}"),
            .. GetLinkerOptimizationArguments(InLinkCommandInfo.Configuration, InLinkCommandInfo.LinkedFile),
            .. GetCompilerRuntimeLibraryArguments(InLinkCommandInfo.Arch),
        ];

        if (InLinkCommandInfo.LibrarySearchPaths.Length > 0)
        {
            CommandLine.AddRange(InLinkCommandInfo.LibrarySearchPaths.Select(LibrarySearchPath => $"/LIBPATH:{LibrarySearchPath.PlatformPath}"));
        }

        AModuleDefinition[] ModuleDependencies = [
            .. InLinkCommandInfo.Module.GetDependencies(Platforms.ETargetPlatform.Any),
            .. InLinkCommandInfo.Module.GetDependencies(InLinkCommandInfo.TargetPlatform)
        ];
        if (ModuleDependencies.Length > 0)
        {
            CommandLine.AddRange(ModuleDependencies.Select(Dependency => $"{Dependency.Name}.lib"));
        }

        return [.. CommandLine];
    }

    // In /lib mode lld-link archives the module's own object files. /lib must be the first argument:
    // anywhere else lld-link warns, ignores it and tries to link an executable. /DLL, /DEBUG, /PDB and
    // /defaultlib do not exist in this mode (/DEBUG is even read as an input file). Dependencies are
    // deliberately not inputs: they are resolved when the final .dll/.exe links this .lib.
    private string[] GetStaticLibraryLinkCommandLine(LinkCommandInfo InLinkCommandInfo)
    {
        return [
            _linkPath,
            "/lib",
            $"/OUT:{InLinkCommandInfo.LinkedFile.PlatformPath}",
            .. InLinkCommandInfo.ObjectFiles.Select(ObjectFile => ObjectFile.PlatformPath),
        ];
    }

    // clang-cl lowers some operations (for example __int128 division/modulo) to compiler-rt calls such
    // as __udivti3/__umodti3. lld-link is invoked directly, so unlike the clang-cl driver it does not
    // know the matching clang_rt.builtins archive, and the final image link has to add it explicitly.
    private string[] GetCompilerRuntimeLibraryArguments(ETargetArch InArch)
    {
        string? ResourceDirectory = _compilerResourceDirectory.Value;
        string? ArchitectureName = GetCompilerRuntimeArchitectureName(InArch);

        if (string.IsNullOrEmpty(ResourceDirectory) || string.IsNullOrEmpty(ArchitectureName))
        {
            return [];
        }

        string RuntimeLibraryPath = Path.Combine(
            ResourceDirectory,
            "lib",
            "windows",
            $"clang_rt.builtins-{ArchitectureName}.lib");

        if (!File.Exists(RuntimeLibraryPath))
        {
            // report it once: every linked module would print the same thing otherwise
            if (Interlocked.Exchange(ref _bReportedMissingCompilerRuntimeLibrary, 1) == 0)
            {
                Console.WriteLine($"WARNING: compiler runtime library not found: {RuntimeLibraryPath}. Links that use compiler-generated builtins (for example 128-bit integer division) will fail with undefined symbols.");
            }

            return [];
        }

        return [RuntimeLibraryPath];
    }

    private static string? GetCompilerRuntimeArchitectureName(ETargetArch InArch)
    {
        return InArch switch
        {
            ETargetArch.x64 => "x86_64",
            ETargetArch.Arm64 => "arm64",
            // -Arch is optional and defaults to x64, so Any means "the architecture hosting the build"
            ETargetArch.Any => RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x86_64",
                Architecture.Arm64 => "arm64",
                Architecture.X86 => "i386",
                _ => null,
            },
            _ => null,
        };
    }

    private static string? ResolveCompilerResourceDirectory(string InClangPath)
    {
        ProcessResult Result = ProcessExecutorExtension.Run([InClangPath, "-print-resource-dir"]);

        string ResourceDirectory = Result.StandardOutput.Trim();

        if (!Result.bSuccess || string.IsNullOrEmpty(ResourceDirectory))
        {
            Console.WriteLine($"WARNING: could not query the compiler resource directory from {InClangPath} (exit code {Result.ExitCode}): {Result.StandardError.Trim()}. Compiler runtime builtins will not be linked.");

            return null;
        }

        return ResourceDirectory;
    }

    private static string[] GetCompilerOptimizationArguments(ECompileConfiguration InConfiguration)
    {
        return InConfiguration switch
        {
            ECompileConfiguration.Debug => ["/DDEBUG", "/Zi"],
            // The Windows toolchain always compiles with clang-cl and links with lld-link, never stock
            // MSVC. clang-cl rejects "/flto" (it reads it as an input file: -flto is the clang spelling)
            // and ignores both "/O3" and "-O3" as unused arguments, which would leave Release at the
            // default -O0, so optimization uses /O2 (the clang-cl MSVC-form equivalent of its -O3).
            //
            // Release uses ThinLTO instead of full LTO. Full LTO (-flto) makes lld-link 22.1.3 trap
            // inside the merged-module pipeline of clean Release builds, on a different pass each
            // time (ScalarEvolution on Engine.dll, SLP-vectorizer on Application.dll,
            // ConstraintElimination on SocietySim.exe, loop-vectorize on stb): exception 0x80000003,
            // no diagnostic. It hit 2/7 wave5 gate package builds and 1/15 clean Game builds of the
            // release-stability matrix. Re-linking the exact same objects only traps under machine
            // load (3/100 links) and not when idle (0/80), and the linked image differs on every run,
            // so it is a latent LLVM bug: retries, build order and lld options cannot make full LTO
            // deterministic. ThinLTO keeps link-time optimization (per-module import + optimize
            // pipeline, the parallel LTO mode lld-link supports): 0 crashes in 15/15 clean Game
            // builds and 100/100 re-links under the same load that crashes full LTO 3/100, with the
            // same GlobeSpike fps (1868 vs 1864, noise) and faster builds (31.4 s vs 38.6 s per clean
            // Game build). The measured fallback, if ThinLTO ever shows the same trap, is /O2 only:
            // 1871 fps and 29.7 s per clean Game build.
            ECompileConfiguration.Release => ["-flto=thin", "/O2", "/DNDEBUG"],
            _ => throw new ArgumentOutOfRangeException(nameof(InConfiguration), InConfiguration, null)
        };
    }

    private static string[] GetLinkerOptimizationArguments(ECompileConfiguration InConfiguration, FileReference InLinkedFile)
    {
        return InConfiguration switch
        {
            ECompileConfiguration.Debug => ["/DEBUG", $"/PDB:{InLinkedFile.ChangeExtension("pdb").PlatformPath}"],
            // Release keeps the linker defaults, which include ICF: lld-link folds identical functions.
            // Reflection no longer needs that off, because FUNCTION_IMPL puts every reflected
            // definition in its own section (Engine/Sources/Core/Sources/Object/Class.h).
            ECompileConfiguration.Release => [],
            _ => throw new ArgumentOutOfRangeException(nameof(InConfiguration), InConfiguration, null),
        };
    }

    private static string GetLinkArgumentForBinaryType(EModuleBinaryType InBinaryType)
    {
        return InBinaryType switch
        {
            EModuleBinaryType.Application => "",
            EModuleBinaryType.DynamicLibrary => "/DLL",
            EModuleBinaryType.StaticLibrary => throw new InvalidOperationException($"{InBinaryType} is archived by GetStaticLibraryLinkCommandLine"),
            EModuleBinaryType.ShaderLibrary => throw new ShaderLibraryNotSupportedOnPlatformException(InBinaryType),
            _ => throw new ArgumentOutOfRangeException(nameof(InBinaryType), InBinaryType, null),
        };
    }
}
