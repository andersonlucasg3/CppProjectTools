using ProjectTools.Projects;
using ProjectTools.Sources;

namespace ProjectTools.Compilation;

public enum ECompilationResult
{
    Waiting,
    NothingToCompile,
    CompilationSuccess,
    CompilationFailed,
}

public enum ELinkageResult
{
    Waiting,
    LinkUpToDate,
    LinkSuccess,
    LinkFailed,
}

public class CompileModuleInfo(AModuleDefinition InModule, ISourceCollection InSourceCollection, LinkAction InLinkAction)
{
    public readonly AModuleDefinition Module = InModule;
    public readonly ISourceCollection SourceCollection = InSourceCollection;
    public readonly LinkAction Link = InLinkAction;

    public string ModuleName => Module.Name;

    public ECompilationResult CompileResult = ECompilationResult.Waiting;
    public ELinkageResult LinkResult = ELinkageResult.Waiting;
    public CompileAction[] CompileActions = [];

    // diagnostics of every compile action, written under the compile thread-safe lock; the counts are
    // accumulated there as well so the project summary and the persisted build log agree
    public readonly List<CompileActionDiagnostics> Diagnostics = [];
    public int WarningCount;
    public int ErrorCount;
}