using ProjectTools.IO;
using ProjectTools.Projects;

namespace ProjectTools.Tasks;

public class CopyResourcesTask(AModuleDefinition InModule)
{
    private const int BufferSize = 64 * 1024;

    public void Copy()
    {
        if (InModule.CopyResourcesDirectories.Count == 0) return; // if nothing to do, just do nothing

        Console.WriteLine($"Copying resources for module: {InModule.Name}");

        DirectoryReference BinariesDirectory = ProjectDirectories.Shared.CreateBaseConfigurationDirectory(ECompileBaseDirectory.Binaries);

        foreach (DirectoryReference Directory in InModule.CopyResourcesDirectories)
        {
            FileReference[] SourceAllFiles = Directory.EnumerateFiles("*", SearchOption.AllDirectories);

            DirectoryReference DestinationDirectory = BinariesDirectory.Combine(Directory.Name);
            FileReference[] DestinationAllFiles = DestinationDirectory.EnumerateFiles("*", SearchOption.AllDirectories);

            List<CopyAction> CopyActions = [];
            List<FileReference> FilesToRemove = [.. DestinationAllFiles];

            foreach (FileReference SourceFile in SourceAllFiles)
            {
                FileReference DestinationFile = SourceFile.FullPath.Replace(Directory.FullPath, DestinationDirectory.FullPath);

                if (ShouldCopy(SourceFile, DestinationFile))
                {
                    CopyActions.Add(new(SourceFile, DestinationFile));
                }

                FilesToRemove.RemoveAll(File => File.PlatformPath.Equals(DestinationFile.PlatformPath, StringComparison.OrdinalIgnoreCase));
            }

            foreach (FileReference FileToRemove in FilesToRemove)
            {
                FileToRemove.Delete();
            }

            foreach (CopyAction CopyAction in CopyActions)
            {
                CopyAction.Execute();
            }
        }
    }

    private static bool ShouldCopy(FileReference InSourceFile, FileReference InDestinationFile)
    {
        if (!InDestinationFile.bExists) return true;

        if (InSourceFile.GetInfo().Length != InDestinationFile.GetInfo().Length) return true;

        // same byte length says nothing about the content: compare the bytes, so an edit that
        // keeps the size (a YAML digit, a regenerated fixture) does not stay stale in Binaries
        return !HaveSameContent(InSourceFile, InDestinationFile);
    }

    private static bool HaveSameContent(FileReference InSourceFile, FileReference InDestinationFile)
    {
        byte[] SourceBuffer = new byte[BufferSize];
        byte[] DestinationBuffer = new byte[BufferSize];

        using FileStream SourceStream = File.OpenRead(InSourceFile.PlatformPath);
        using FileStream DestinationStream = File.OpenRead(InDestinationFile.PlatformPath);

        while (true)
        {
            int SourceRead = SourceStream.ReadAtLeast(SourceBuffer, 1, false);
            int DestinationRead = DestinationStream.ReadAtLeast(DestinationBuffer, 1, false);

            if (SourceRead != DestinationRead) return false;
            if (SourceRead == 0) return true;

            if (!SourceBuffer.AsSpan(0, SourceRead).SequenceEqual(DestinationBuffer.AsSpan(0, DestinationRead))) return false;
        }
    }

    private readonly struct CopyAction(FileReference InSourceFile, FileReference InDestinationFile)
    {
        public readonly FileReference SourceFile = InSourceFile;
        public readonly FileReference DestinationFile = InDestinationFile;

        public readonly void Execute()
        {
            SourceFile.CopyTo(DestinationFile, true, true);
        }
    }
}