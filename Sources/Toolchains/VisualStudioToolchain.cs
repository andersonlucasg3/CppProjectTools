using System.Text.RegularExpressions;

namespace ProjectTools.Toolchains;

using Compilation;
using Exceptions;
using IO;
using Processes;
using Projects;
using Compilers.Windows;
using Platforms;
using ProjectTools.Extensions;

public partial class VisualStudioToolchain : AClangToolchain
{
    private readonly string _vsToolchainRoot;
    private readonly string _clangPath;
    private readonly string _linkPath;

    private readonly WindowsCompiler _windowsCompiler;

    public VisualStudioToolchain()
    {
        _vsToolchainRoot = string.Empty;
        _clangPath = string.Empty;
        _linkPath = string.Empty;

        // First, try to find clang-cl via VS installation
        if (TryGetVSWhereExecutablePath(out string VSWherePath))
        {
            try
            {
                _vsToolchainRoot = GetVisualStudioToolchainPath(VSWherePath);
                _clangPath = Path.Combine(_vsToolchainRoot, "VC", "Tools", "Llvm", "x64", "bin", "clang-cl.exe");
            }
            catch { /* Fall through to fallback paths */ }
        }

        // Fallback: check common LLVM install locations
        if (string.IsNullOrEmpty(_clangPath) || !File.Exists(_clangPath))
        {
            string[] FallbackPaths = [
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "LLVM", "bin", "clang-cl.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "LLVM", "bin", "clang-cl.exe"),
            ];

            foreach (string FallbackPath in FallbackPaths)
            {
                if (File.Exists(FallbackPath))
                {
                    _clangPath = FallbackPath;
                    _linkPath = Path.Combine(Path.GetDirectoryName(FallbackPath)!, "lld-link.exe");
                    break;
                }
            }
        }

        if (string.IsNullOrEmpty(_clangPath) || !File.Exists(_clangPath))
        {
            throw new VisualStudioToolchainNotFoundException("Could not find clang-cl.exe. Install LLVM or the VS C++ Clang tools component.");
        }

        if (!File.Exists(_linkPath))
        {
            // lld.exe is the generic driver; lld-link.exe is the Windows linker
            string LldLinkPath = Path.Combine(Path.GetDirectoryName(_clangPath)!, "lld-link.exe");
            if (File.Exists(LldLinkPath))
            {
                _linkPath = LldLinkPath;
            }
            else
            {
                string LldPath = Path.Combine(Path.GetDirectoryName(_clangPath)!, "lld.exe");
                if (File.Exists(LldPath))
                {
                    _linkPath = LldPath;
                }
            }
        }

        _windowsCompiler = new(_clangPath, _linkPath);
    }

    public override string[] GetCompileCommandline(CompileCommandInfo InCompileCommandInfo)
    {
        return _windowsCompiler.GetCompileCommandLine(InCompileCommandInfo);
    }

    public override ProcessResult Compile(CompileCommandInfo InCompileCommandInfo)
    {
        ProcessResult Result = base.Compile(InCompileCommandInfo);

        if (Result.bSuccess)
        {
            Regex Regex = GetHeaderRegex();

            FileReference[] HeaderFiles = [.. Result.StandardOutput.Split(Environment.NewLine).SelectMany(Line => Regex.Matches(Line).Select(Match => Match.Groups[1].Value))];

            CompileDependency Dependency = new(InCompileCommandInfo.TargetFile, InCompileCommandInfo.ObjectFile, HeaderFiles);

            Dependency.WriteToFile(InCompileCommandInfo.DependencyFile);
        }

        return Result;
    }

    public override string[] GetLinkCommandLine(LinkCommandInfo InLinkCommandInfo)
    {
        return _windowsCompiler.GetLinkCommandLine(InLinkCommandInfo);
    }

    public override string GetBinaryTypeExtension(EModuleBinaryType BinaryType)
    {
        return BinaryType switch
        {
            EModuleBinaryType.Application => ".exe",
            EModuleBinaryType.StaticLibrary => ".lib",
            EModuleBinaryType.DynamicLibrary => ".dll",
            _ => throw new ArgumentOutOfRangeException(nameof(BinaryType), BinaryType, null)
        };
    }

    public override string GetBinaryTypePrefix(EModuleBinaryType BinaryType)
    {
        return BinaryType switch
        {
            EModuleBinaryType.Application => "",
            EModuleBinaryType.StaticLibrary => "",
            EModuleBinaryType.DynamicLibrary => "",
            _ => throw new ArgumentOutOfRangeException(nameof(BinaryType), BinaryType, null)
        };
    }

    public override string GetObjectFileExtension(FileReference InSourceFile)
    {
        return ".obj";
    }

    public override string[] GetAutomaticModuleCompilerDefinitions(AModuleDefinition InModule, ETargetPlatform InTargetPlatform)
    {
        List<string> CompilerDefinitions = [];

        // a static library is not a DLL boundary: its own symbols are not exported and its consumers do
        // not import them, so the class/function macros stay empty on both sides
        CompilerDefinitions.Add(InModule.BinaryType is EModuleBinaryType.StaticLibrary
            ? $"{InModule.Name.ToUpper()}_API="
            : $"{InModule.Name.ToUpper()}_API=__declspec(dllexport)");

        AModuleDefinition[] Dependencies = [
            .. InModule.GetDependencies(ETargetPlatform.Any),
            .. InModule.GetDependencies(InTargetPlatform)
        ];

        foreach (AModuleDefinition Dependency in Dependencies)
        {
            CompilerDefinitions.Add(Dependency.BinaryType is EModuleBinaryType.StaticLibrary
                ? $"{Dependency.Name.ToUpper()}_API="
                : $"{Dependency.Name.ToUpper()}_API=__declspec(dllimport)");
        }

        return [.. CompilerDefinitions];
    }

    private string GetVisualStudioToolchainPath(string InVSWherePath)
    {
        ProcessResult Result = this.Run([
            InVSWherePath,
            "-latest",
            "-products",
            "*",
            "-requires",
            "Microsoft.VisualStudio.Component.VC.Tools.x86.x64",
            "-property",
            "installationPath"
        ]);

        if (!Result.bSuccess) throw new VisualStudioToolchainNotFoundException();

        return Result.StandardOutput.Trim();
    }

    private static bool TryGetVSWhereExecutablePath(out string OutVSWherePath)
    {
        string? ProgramFilesX86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)");

        if (ProgramFilesX86 is null)
        {
            OutVSWherePath = "";
            return false;
        }

        OutVSWherePath = Path.Combine(ProgramFilesX86, "Microsoft Visual Studio", "Installer", "vswhere.exe");
        return File.Exists(OutVSWherePath);
    }

    // /showIncludes prints one "Note: including file: <absolute path>" line per header. The path runs to
    // the end of the line and may contain spaces, hyphens and Unicode, so instead of an allow-list of
    // characters we only exclude what a Windows file name cannot contain (< > " | ? * and line breaks).
    [GeneratedRegex(@"file:\s+([^<>""|?*\r\n]+)")]
    private static partial Regex GetHeaderRegex();
}

public class VisualStudioToolchainNotFoundException : ABaseException
{
    public VisualStudioToolchainNotFoundException() : base() { }
    public VisualStudioToolchainNotFoundException(string InMessage) : base(InMessage) { }
}