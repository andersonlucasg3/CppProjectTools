using System.Text;
using System.Text.RegularExpressions;
using ProjectTools.IO;
using ProjectTools.Processes;
using ProjectTools.Projects;

namespace ProjectTools.Compilation;

// a single published line of compiler output: warnings and errors are their own lines in the
// MSVC/clang diagnostic format, the lines that follow one (source excerpt and caret) are kept
// verbatim so the console and the log read like the compiler's own output
public class DiagnosticLine
{
    public required string Text;
    public bool bIsWarning;
    public bool bIsError;
}

// the diagnostics of one compile action, grouped so the persisted build log can be sorted by source
// file instead of by the (non-deterministic) order in which the parallel compile actions finished
public class CompileActionDiagnostics
{
    public required string SourceRelativePath;
    public List<DiagnosticLine> Lines = [];
}

public static partial class BuildDiagnostics
{
    public const string LogFileName = "build.log";

    // clang-cl writes the /showIncludes header trace to stdout; publishing it would bury the
    // diagnostics under a wall of header paths on every successful compile
    [GeneratedRegex(@"^\s*Note: including file:")]
    private static partial Regex GetIncludeNoteRegex();

    // clang-cl mirrors the MSVC spelling: file(line,col): warning: message
    [GeneratedRegex(@"\(\d+,\d+\): (?<severity>fatal error|error|warning|note): ")]
    private static partial Regex GetLocatedDiagnosticRegex();

    // clang spells its own diagnostics with two separators: file:line:col: warning: message
    [GeneratedRegex(@":\d+:\d+: (?<severity>fatal error|error|warning|note): ")]
    private static partial Regex GetClangDiagnosticRegex();

    // driver-level diagnostics carry no location: clang-cl: error: message / error: message
    [GeneratedRegex(@"^(?:\S+: )?(?<severity>fatal error|error|warning): ")]
    private static partial Regex GetUnlocatedDiagnosticRegex();

    // clang closes a compile with "N warnings generated." / "N errors generated."; the build prints
    // its own deterministic warnings=N errors=M summary, so these lines are not diagnostics
    [GeneratedRegex(@"^\d+ warnings? generated\.$")]
    private static partial Regex GetWarningFooterRegex();

    [GeneratedRegex(@"^\d+ errors? generated\.$")]
    private static partial Regex GetErrorFooterRegex();

    private static readonly Regex[] _diagnosticRegexes = [
        GetLocatedDiagnosticRegex(),
        GetClangDiagnosticRegex(),
        GetUnlocatedDiagnosticRegex(),
    ];

    public static List<DiagnosticLine> Parse(ProcessResult InResult)
    {
        List<DiagnosticLine> Lines = [];

        ParseStream(InResult.StandardOutput, Lines);
        ParseStream(InResult.StandardError, Lines);

        return Lines;
    }

    public static int CountWarnings(IReadOnlyList<DiagnosticLine> InLines)
    {
        return InLines.Count(Line => Line.bIsWarning);
    }

    public static int CountErrors(IReadOnlyList<DiagnosticLine> InLines)
    {
        return InLines.Count(Line => Line.bIsError);
    }

    // must be called under the compile thread-safe lock so concurrent modules cannot interleave their
    // diagnostics on the console
    public static void PrintToConsole(string InModuleName, IReadOnlyList<DiagnosticLine> InLines)
    {
        foreach (DiagnosticLine Line in InLines)
        {
            if (Line.bIsError)
            {
                Console.ForegroundColor = ConsoleColor.Red;
            }
            else if (Line.bIsWarning)
            {
                Console.ForegroundColor = ConsoleColor.Yellow;
            }

            Console.WriteLine($"[{InModuleName}] {Line.Text}");

            if (Line.bIsError || Line.bIsWarning)
            {
                Console.ResetColor();
            }
        }
    }

    public static void WriteLog(string InProjectName, string InPlatformName, string InConfigurationName, IReadOnlyList<CompileModuleInfo> InModuleInfos, bool bWarningsAsErrors)
    {
        int TotalWarnings = 0;
        int TotalErrors = 0;
        foreach (CompileModuleInfo Info in InModuleInfos)
        {
            TotalWarnings += Info.WarningCount;
            TotalErrors += Info.ErrorCount;
        }

        StringBuilder Builder = new();
        Builder.AppendLine($"Project: {InProjectName}");
        Builder.AppendLine($"Platform: {InPlatformName}");
        Builder.AppendLine($"Configuration: {InConfigurationName}");
        Builder.AppendLine($"warnings={TotalWarnings} errors={TotalErrors}");

        if (bWarningsAsErrors && TotalWarnings > 0)
        {
            Builder.AppendLine($"error: {TotalWarnings} warning(s) treated as errors (-WarningsAsErrors)");
        }

        // deterministic order: modules by name, then sources by relative path
        foreach (CompileModuleInfo Info in InModuleInfos.OrderBy(Info => Info.ModuleName, StringComparer.Ordinal))
        {
            foreach (CompileActionDiagnostics ActionDiagnostics in Info.Diagnostics.OrderBy(Diagnostics => Diagnostics.SourceRelativePath, StringComparer.Ordinal))
            {
                foreach (DiagnosticLine Line in ActionDiagnostics.Lines)
                {
                    Builder.AppendLine($"[{Info.ModuleName}] {Line.Text}");
                }
            }
        }

        DirectoryReference ConfigurationDirectory = ProjectDirectories.Shared.CreateBaseConfigurationDirectory(ECompileBaseDirectory.Intermediate);
        FileReference LogFile = ConfigurationDirectory.CombineFile(LogFileName);

        LogFile.WriteAllText(Builder.ToString());
    }

    private static void ParseStream(string InOutput, List<DiagnosticLine> OutLines)
    {
        if (string.IsNullOrEmpty(InOutput)) return;

        foreach (string RawLine in InOutput.Split('\n'))
        {
            string Line = RawLine.TrimEnd('\r');

            if (string.IsNullOrWhiteSpace(Line)) continue;
            if (GetIncludeNoteRegex().IsMatch(Line)) continue;
            if (GetWarningFooterRegex().IsMatch(Line) || GetErrorFooterRegex().IsMatch(Line)) continue;

            DiagnosticLine ParsedLine = new()
            {
                Text = Line,
            };

            if (TryGetSeverity(Line, out string Severity))
            {
                ParsedLine.bIsWarning = Severity is "warning";
                ParsedLine.bIsError = Severity is "error" or "fatal error";
            }

            OutLines.Add(ParsedLine);
        }
    }

    private static bool TryGetSeverity(string InLine, out string OutSeverity)
    {
        foreach (Regex Regex in _diagnosticRegexes)
        {
            Match Match = Regex.Match(InLine);
            if (Match.Success)
            {
                OutSeverity = Match.Groups["severity"].Value;

                return true;
            }
        }

        OutSeverity = "";

        return false;
    }
}
