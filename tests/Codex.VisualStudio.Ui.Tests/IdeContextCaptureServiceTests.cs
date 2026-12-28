using System.Text;
using System.Text.Json;
using Microsoft.VisualStudio.Extensibility;
using System.IO;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;

namespace Codex.VisualStudio.Ui.Tests;

[TestClass]
public sealed class IdeContextCaptureServiceTests
{
    [TestMethod]
    public void SelectProjectPath_KeepsOpenedProjectWhenAReferenceLoadsFirst()
    {
        string opened = Path.GetFullPath("B.csproj");
        string dependency = Path.GetFullPath("A.csproj");
        Assert.AreEqual(opened, WorkspaceDirectoryResolver.SelectProjectPath([dependency, opened], opened, []));
        Assert.AreEqual(opened, WorkspaceDirectoryResolver.SelectProjectPath([dependency, opened], null, [dependency]));
        Assert.IsNull(WorkspaceDirectoryResolver.SelectProjectPath([dependency, opened], null, []));
        Assert.AreEqual(dependency, WorkspaceDirectoryResolver.SelectProjectPath([dependency], opened, []));
    }

    [TestMethod]
    public void Build_IncludesOnlyWorkspacePaths()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "workspace"));
        string active = Path.Combine(root, "src", "Program.cs");
        string outside = Path.GetFullPath(Path.Combine(root, "..", "outside.cs"));

        IdeContextInfo? context = IdeContextCaptureService.Build(root, active, outside, "selected");

        Assert.IsNotNull(context);
        Assert.AreEqual(active, context!.ActiveDocumentPath);
        Assert.AreEqual(0, context.ReferencedFilePaths.Count);
        Assert.AreEqual(active, context.SelectionFilePath);
        Assert.AreEqual("selected", context.SelectionText);
    }

    [TestMethod]
    public void Build_AddsSelectedWorkspaceFileAsReference()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "workspace"));
        string active = Path.Combine(root, "src", "Program.cs");
        string selected = Path.Combine(root, "README.md");

        IdeContextInfo? context = IdeContextCaptureService.Build(root, active, selected, null);

        Assert.IsNotNull(context);
        CollectionAssert.AreEqual(new[] { selected }, context!.ReferencedFilePaths.ToArray());
    }

    [TestMethod]
    public void Build_PrependsExistingWorkspaceFileAndDeduplicatesReferences()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            string workspaceFile = Path.Combine(root, "Solution.sln");
            string selected = Path.Combine(root, "README.md");
            File.WriteAllText(workspaceFile, string.Empty);
            File.WriteAllText(selected, string.Empty);

            IdeContextInfo? context = IdeContextCaptureService.Build(root, null, selected, null, workspaceFile);

            Assert.IsNotNull(context);
            CollectionAssert.AreEqual(new[] { workspaceFile, selected }, context!.ReferencedFilePaths.ToArray());

            IdeContextInfo? duplicate = IdeContextCaptureService.Build(root, null, workspaceFile, null, workspaceFile);

            Assert.IsNotNull(duplicate);
            CollectionAssert.AreEqual(new[] { workspaceFile }, duplicate!.ReferencedFilePaths.ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void Build_IgnoresWorkspaceFilesOutsideTheRootOrThatAreDirectories()
    {
        string root = CreateTemporaryDirectory();
        string outsideRoot = CreateTemporaryDirectory();
        try
        {
            string outsideFile = Path.Combine(outsideRoot, "outside.sln");
            File.WriteAllText(outsideFile, string.Empty);
            string folder = Directory.CreateDirectory(Path.Combine(root, "Solution.sln")).FullName;

            Assert.IsNull(IdeContextCaptureService.Build(root, null, null, null, outsideFile));
            Assert.IsNull(IdeContextCaptureService.Build(root, null, null, null, folder));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
            Directory.Delete(outsideRoot, recursive: true);
        }
    }

    [TestMethod]
    public void Build_IncludesWorkspaceFileWhenNoEditorIsOpen()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            string workspaceFile = Path.Combine(root, "Project.csproj");
            File.WriteAllText(workspaceFile, string.Empty);

            IdeContextInfo? context = IdeContextCaptureService.Build(root, null, null, null, workspaceFile);

            Assert.IsNotNull(context);
            Assert.IsNull(context!.ActiveDocumentPath);
            CollectionAssert.AreEqual(new[] { workspaceFile }, context.ReferencedFilePaths.ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task CaptureAsync_IncludesWorkspaceFileWithoutClientContext()
    {
        string root = CreateTemporaryDirectory();
        try
        {
            string workspaceFile = Path.Combine(root, "Solution.sln");
            await File.WriteAllTextAsync(workspaceFile, string.Empty);

            IdeContextInfo? context = await IdeContextCaptureService.CaptureAsync(
                root, null, CancellationToken.None, workspaceFile);

            Assert.IsNotNull(context);
            CollectionAssert.AreEqual(new[] { workspaceFile }, context!.ReferencedFilePaths.ToArray());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public void GetSelectedWorkspacePathFromShellContext_UsesSolutionExplorerSelection()
    {
        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "workspace"));
        string activeDocument = Path.Combine(root, "src", "Program.cs");
        string selectedFile = Path.Combine(root, "README.md");
        string shellContext = JsonSerializer.Serialize(new Dictionary<string, string>
        {
            [ClientContextKey.Shell.ActiveSelectionPath.ToString()] = selectedFile,
        });

        string? capturedPath = IdeContextCaptureService.GetSelectedWorkspacePathFromShellContext(shellContext);
        IdeContextInfo? context = IdeContextCaptureService.Build(root, activeDocument, capturedPath, null);

        Assert.AreEqual(selectedFile, capturedPath);
        Assert.IsNotNull(context);
        CollectionAssert.AreEqual(new[] { selectedFile }, context!.ReferencedFilePaths.ToArray());
        Assert.AreEqual(activeDocument, context.ActiveDocumentPath);
    }

    [TestMethod]
    public void TruncateUtf8_DoesNotSplitMultibyteCharacters()
    {
        string input = string.Concat(Enumerable.Repeat("あ", IdeContextCaptureService.MaximumSelectionBytes));

        string result = IdeContextCaptureService.TruncateUtf8(input, IdeContextCaptureService.MaximumSelectionBytes);

        Assert.IsTrue(Encoding.UTF8.GetByteCount(result) <= IdeContextCaptureService.MaximumSelectionBytes);
        Assert.IsTrue(result.All(static character => character == 'あ'));
    }

    private static string CreateTemporaryDirectory()
    {
        string path = Path.Combine(Path.GetTempPath(), "codex-ide-context-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
