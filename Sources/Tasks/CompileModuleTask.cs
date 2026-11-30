using ProjectTools.Compilation;
using ProjectTools.IO;
using ProjectTools.Platforms;
using ProjectTools.Processes;
using ProjectTools.Projects;
using ProjectTools.Sources;
using ProjectTools.Toolchains;

namespace ProjectTools.Tasks;

public class CompileModuleTask(object InThreadSafeLock, CompileModuleInfo InInfo, ATargetPlatform InTargetPlatform, ECompileConfiguration InConfiguration, ETargetArch InArch)
{
    public void Compile(bool bPrintCompileCommands)
    {
        ISourceCollection SourceCollection = InInfo.SourceCollection;

        SourceCollection.GatherSourceFiles(InInfo.Module.SourcesDirectory);

        CompileAction[] SourceCompileActions = GenerateCompileActions(InTargetPlatform.Toolchain, SourceCollection, out InInfo.CompileActions);
        
        if (SourceCompileActions.Length == 0)
        {
            Console.WriteLine($"Nothing to compile, module {InInfo.ModuleName} is up to date.");

            InInfo.CompileResult = ECompilationResult.NothingToCompile;
            
            return;
        }
            
        int CompileActionCount = SourceCompileActions.Length;
        
        Console.WriteLine($"Compiling module {InInfo.ModuleName} with {CompileActionCount} actions");
        
        bool bCompilationSuccessful = true;

        int Index = 0;
        Parallelization.ForEach(SourceCompileActions, InAction =>
        {
            lock (InThreadSafeLock)
            {
                Console.WriteLine($"Compile [{InInfo.ModuleName}]: {InAction.SourceFile.Name}");
                if (bPrintCompileCommands)
                {
                    string[] CommandLine = InTargetPlatform.Toolchain.GetCompileCommandline(InAction.CompileCommandInfo);
                    Console.WriteLine($"    INFO: {string.Join(' ', CommandLine)}");
                }
            }
            
            ProcessResult CompileResult = InTargetPlatform.Toolchain.Compile(InAction.CompileCommandInfo);

            // a successful clang-cl compile still reports warnings on stderr, and a failed one reports
            // its errors there; both streams are published instead of being discarded with the result
            List<DiagnosticLine> ActionDiagnostics = BuildDiagnostics.Parse(CompileResult);

            if (CompileResult.bSuccess)
            {
                ChecksumStorage.Shared.CompilationSuccess(InAction, InTargetPlatform.Toolchain);
            }
            else
            {
                ChecksumStorage.Shared.CompilationFailed(InAction);
                
                bCompilationSuccessful = false;

                // keep a failure visible even when the compiler produced no line in the diagnostic
                // format (failed to start, crashed, unparsable driver error)
                if (!ActionDiagnostics.Any(Line => Line.bIsError))
                {
                    ActionDiagnostics.Add(new DiagnosticLine()
                    {
                        Text = $"compiler exited with code {CompileResult.ExitCode} without an error diagnostic",
                        bIsError = true,
                    });
                }
            }

            lock (InThreadSafeLock)
            {
                InInfo.Diagnostics.Add(new CompileActionDiagnostics()
                {
                    SourceRelativePath = InAction.SourceFile.RelativePath,
                    Lines = ActionDiagnostics,
                });
                InInfo.WarningCount += BuildDiagnostics.CountWarnings(ActionDiagnostics);
                InInfo.ErrorCount += BuildDiagnostics.CountErrors(ActionDiagnostics);

                Console.ForegroundColor = CompileResult.bSuccess ? ConsoleColor.Green : ConsoleColor.Red;
                Console.WriteLine($"Compile [{++Index}/{CompileActionCount}] [{InInfo.ModuleName}]: {InAction.SourceFile.Name}");
                Console.ResetColor();

                BuildDiagnostics.PrintToConsole(InInfo.ModuleName, ActionDiagnostics);
            }
        });

        lock (InThreadSafeLock)
        {
            InInfo.CompileResult = bCompilationSuccessful ? ECompilationResult.CompilationSuccess : ECompilationResult.CompilationFailed;
        }
    }

    private CompileAction[] GenerateCompileActions(IToolchain InToolchain, ISourceCollection InSourceCollection, out CompileAction[] OutCompileActions)
    {
        ProjectDirectories Directories = ProjectDirectories.Shared;
        
        DirectoryReference ObjectsDirectory = Directories.CreateIntermediateObjectsDirectory(InInfo.ModuleName);

        List<CompileAction> FullCompileActionsList = [];
        List<CompileAction> FilteredCompileActionList = [];

        // Sequential: this is lock-contended work with no benefit from parallelization,
        // and using ForEach here causes work-stealing deadlocks with nested module actions.
        foreach (FileReference SourceFile in InSourceCollection.SourceFiles)
        {
            CompileAction SourceCompileAction = new(InInfo.Module, InTargetPlatform, InConfiguration, InArch, SourceFile, ObjectsDirectory, InSourceCollection);

            FullCompileActionsList.Add(SourceCompileAction);

            if (ChecksumStorage.Shared.ShouldRecompile(SourceCompileAction, InToolchain))
            {
                FilteredCompileActionList.Add(SourceCompileAction);
            }
        }
        OutCompileActions = [.. FullCompileActionsList];
        
        return [.. FilteredCompileActionList];
    }
}
