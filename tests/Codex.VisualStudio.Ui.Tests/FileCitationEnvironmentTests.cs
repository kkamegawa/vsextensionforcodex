using System.Reflection;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Extension;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Codex.VisualStudio.Ui.Tests;

public sealed partial class ViewModelTests
{
    private const string LocalRoot = @"C:\workspace";
    private const string ServerRoot = "/srv/work";

    [TestMethod]
    public void MetadataFreeLocalCitationRetainsLegacyThreadWorkingDirectoryResolution()
    {
        bool resolved = ChatViewModel.TryResolveCitationPathForEnvironment(
            "src/File.cs",
            fileEnvironment: null,
            isRemote: false,
            LocalRoot,
            serverRootValue: null,
            @"C:\workspace\repo",
            out LocalPath localRoot,
            out LocalPath localPath);

        Assert.IsTrue(resolved);
        Assert.AreEqual(LocalRoot, localRoot.Value);
        Assert.AreEqual(@"C:\workspace\repo\src\File.cs", localPath.Value);
    }

    [TestMethod]
    public void RemoteCitationMapsOriginalCwdAndAbsoluteServerPathWithoutExecutorIdentity()
    {
        var environment = new MessageFileEnvironment
        {
            Cwd = "/srv/work/project",
            WorkspaceRoots = ["/srv/work"],
        };

        Assert.IsTrue(TryResolveRemote("src/File.cs", environment, out LocalPath relativePath));
        Assert.AreEqual(@"C:\workspace\project\src\File.cs", relativePath.Value);

        Assert.IsTrue(TryResolveRemote("/srv/work/project/src/File.cs", environment, out LocalPath absolutePath));
        Assert.AreEqual(relativePath.Value, absolutePath.Value);
    }

    [TestMethod]
    public void MetadataFreeAbsoluteRemoteCitationDoesNotRequireLegacyThreadCwd()
    {
        bool resolved = ChatViewModel.TryResolveCitationPathForEnvironment(
            "/srv/work/project/File.cs",
            fileEnvironment: null,
            isRemote: true,
            LocalRoot,
            ServerRoot,
            legacyThreadCwd: "/srv/not-mapped",
            out LocalPath localRoot,
            out LocalPath localPath);

        Assert.IsTrue(resolved);
        Assert.AreEqual(LocalRoot, localRoot.Value);
        Assert.AreEqual(@"C:\workspace\project\File.cs", localPath.Value);
    }

    [TestMethod]
    public void MissingCwdUsesOnlyOneRecordedWorkspaceRoot()
    {
        var singleRoot = new MessageFileEnvironment
        {
            Cwd = null,
            WorkspaceRoots = ["/srv/work/project"],
        };
        Assert.IsTrue(TryResolveRemote("File.cs", singleRoot, out LocalPath localPath));
        Assert.AreEqual(@"C:\workspace\project\File.cs", localPath.Value);

        var multipleRoots = new MessageFileEnvironment
        {
            Cwd = null,
            WorkspaceRoots = ["/srv/work/project", "/srv/work/other"],
        };
        Assert.IsFalse(TryResolveRemote("File.cs", multipleRoots, out _));
    }

    [TestMethod]
    public void RecordedCwdOutsideConfiguredMappingAndTraversalFailClosed()
    {
        var outside = new MessageFileEnvironment
        {
            Cwd = "/srv/outside",
            WorkspaceRoots = ["/srv/outside"],
        };
        Assert.IsFalse(TryResolveRemote("File.cs", outside, out _));

        var inside = new MessageFileEnvironment
        {
            Cwd = "/srv/work/project",
            WorkspaceRoots = ["/srv/work"],
        };
        Assert.IsFalse(TryResolveRemote("../../outside/File.cs", inside, out _));
    }

    [TestMethod]
    public void MalformedMetadataAndRemoteExecutorOnLocalServerNeverUseLocalNamesake()
    {
        var malformed = new MessageFileEnvironment
        {
            IsValid = false,
            Cwd = @"C:\workspace\repo",
            WorkspaceRoots = [@"C:\workspace"],
        };
        Assert.IsFalse(ChatViewModel.TryResolveCitationPathForEnvironment(
            "File.cs",
            malformed,
            isRemote: false,
            LocalRoot,
            serverRootValue: null,
            legacyThreadCwd: LocalRoot,
            out _,
            out _));

        var remoteExecutor = new MessageFileEnvironment
        {
            EnvironmentId = "executor-a",
            Cwd = "/srv/work/project",
            WorkspaceRoots = ["/srv/work"],
        };
        Assert.IsFalse(ChatViewModel.TryResolveCitationPathForEnvironment(
            "File.cs",
            remoteExecutor,
            isRemote: false,
            LocalRoot,
            serverRootValue: null,
            legacyThreadCwd: LocalRoot,
            out _,
            out _));
    }

    [TestMethod]
    public void ConflictingLifecycleSnapshotsAreInvalidWhilePartialSnapshotsCanBeCompleted()
    {
        var started = new MessageFileEnvironment
        {
            EnvironmentId = "executor-a",
            Cwd = null,
            WorkspaceRoots = ["/srv/work/project"],
        };
        var completed = new MessageFileEnvironment
        {
            EnvironmentId = "executor-a",
            Cwd = "/srv/work/project",
            WorkspaceRoots = ["/srv/work/project"],
        };
        MessageFileEnvironment merged = ChatViewModel.MergeMessageFileEnvironments(started, completed)!;
        Assert.IsTrue(merged.IsValid);
        Assert.AreEqual("/srv/work/project", merged.Cwd);

        MessageFileEnvironment conflict = ChatViewModel.MergeMessageFileEnvironments(
            started,
            new MessageFileEnvironment
            {
                EnvironmentId = "executor-b",
                Cwd = "/srv/work/other",
                WorkspaceRoots = ["/srv/work/project"],
            })!;
        Assert.IsFalse(conflict.IsValid);
    }

    [TestMethod]
    public void IdenticalExecutorPathsRemainIndistinguishableWithoutTrustedCurrentIdentity()
    {
        var firstExecutor = new MessageFileEnvironment
        {
            EnvironmentId = "executor-a",
            Cwd = "/srv/work/project",
            WorkspaceRoots = ["/srv/work"],
        };
        var secondExecutor = new MessageFileEnvironment
        {
            EnvironmentId = "executor-b",
            Cwd = "/srv/work/project",
            WorkspaceRoots = ["/srv/work"],
        };

        Assert.IsTrue(TryResolveRemote("File.cs", firstExecutor, out LocalPath first));
        Assert.IsTrue(TryResolveRemote("File.cs", secondExecutor, out LocalPath second));
        Assert.AreEqual(first.Value, second.Value);
    }

    [TestMethod]
    public async Task RenderedMarkdownOmitsUnresolvableFileActionsAndKeepsConversationActions()
    {
        var profile = new RemoteConnectionProfile
        {
            Name = "mapped-server",
            LocalRoot = LocalRoot,
            ServerRoot = ServerRoot,
            Enabled = true,
        };
        var bridge = new FakeWorkerBridge();
        using var viewModel = new ChatViewModel(
            bridge,
            autoConnect: false,
            settingsStore: new MemorySettingsStore(new ExtensionSettings { RemoteProfiles = [profile] }));
        await bridge.PublishStateAsync(new WorkerStatus
        {
            State = WorkerConnectionState.Ready,
            Target = new ConnectionTargetSnapshot
            {
                Kind = ConnectionTargetKind.Remote,
                DisplayName = profile.Name,
                Generation = 1,
            },
        });
        typeof(ChatViewModel).GetField("connectedProfileName", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(viewModel, profile.Name);

        const string text = "[Open conversation](codex://threads/thread-target)\n\nSee File.cs:12 for details.";
        SafeMarkdownRenderResult mapped = Render(viewModel, text, new MessageFileEnvironment
        {
            Cwd = "/srv/work/project",
            WorkspaceRoots = ["/srv/work"],
        });
        Assert.AreEqual(2, mapped.Blocks.SelectMany(static block => block.Actions).Count());

        SafeMarkdownRenderResult ambiguous = Render(viewModel, text, new MessageFileEnvironment
        {
            Cwd = null,
            WorkspaceRoots = ["/srv/work/project", "/srv/work/other"],
        });
        MarkdownActionViewModel[] ambiguousActions = ambiguous.Blocks.SelectMany(static block => block.Actions).ToArray();
        Assert.AreEqual(1, ambiguousActions.Length);
        Assert.AreEqual("Open conversation", ambiguousActions[0].DisplayText);

        SafeMarkdownRenderResult malformed = Render(viewModel, text, new MessageFileEnvironment
        {
            IsValid = false,
            Cwd = "/srv/work/project",
            WorkspaceRoots = ["/srv/work"],
        });
        MarkdownActionViewModel[] malformedActions = malformed.Blocks.SelectMany(static block => block.Actions).ToArray();
        Assert.AreEqual(1, malformedActions.Length);
        Assert.AreEqual("Open conversation", malformedActions[0].DisplayText);
    }

    [TestMethod]
    public void MergeTreatsWindowsWorkspaceRootCaseChangesAsTheSameRoot()
    {
        MessageFileEnvironment earlier = new()
        {
            Cwd = @"C:\Work\Project",
            WorkspaceRoots = [@"C:\Work"],
        };
        MessageFileEnvironment later = new()
        {
            Cwd = @"c:\work\project",
            WorkspaceRoots = [@"c:\work"],
        };

        MessageFileEnvironment merged = ChatViewModel.MergeMessageFileEnvironments(earlier, later)!;
        Assert.IsTrue(merged.IsValid);
        Assert.AreEqual(ServerPath.Create(later.Cwd!).IdentityValue, ServerPath.Create(merged.Cwd!).IdentityValue);
    }

    [TestMethod]
    public void PendingEnvironmentOverflowMarksLaterCompletionInvalid()
    {
        using var viewModel = new ChatViewModel(new FakeWorkerBridge(), autoConnect: false);
        MethodInfo capture = typeof(ChatViewModel).GetMethod("CaptureMessageFileEnvironment", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find CaptureMessageFileEnvironment.");
        for (int index = 0; index < 257; index++)
        {
            var started = new ConversationEvent
            {
                Kind = ConversationEventKind.ItemStarted,
                ThreadId = "thread-overflow",
                TurnId = "turn-overflow",
                ItemId = $"item-{index}",
                IsAgentMessage = true,
                FileEnvironment = new MessageFileEnvironment
                {
                    Cwd = "/srv/work/project",
                    WorkspaceRoots = ["/srv/work"],
                },
            };
            capture.Invoke(viewModel, [started, FileEnvironmentNotification(started)]);
        }

        var completed = new ConversationEvent
        {
            Kind = ConversationEventKind.ItemCompleted,
            ThreadId = "thread-overflow",
            TurnId = "turn-overflow",
            ItemId = "item-256",
            IsAgentMessage = true,
        };
        capture.Invoke(viewModel, [completed, FileEnvironmentNotification(completed)]);

        Assert.IsNotNull(completed.FileEnvironment);
        Assert.IsFalse(completed.FileEnvironment.IsValid, "Overflow must not enable legacy local-identity fallback.");
    }

    private static bool TryResolveRemote(
        string citationPath,
        MessageFileEnvironment environment,
        out LocalPath localPath)
        => ChatViewModel.TryResolveCitationPathForEnvironment(
            citationPath,
            environment,
            isRemote: true,
            LocalRoot,
            ServerRoot,
            legacyThreadCwd: @"C:\workspace\legacy-thread",
            out _,
            out localPath);

    private static SafeMarkdownRenderResult Render(
        ChatViewModel viewModel,
        string text,
        MessageFileEnvironment fileEnvironment)
    {
        MethodInfo render = typeof(ChatViewModel).GetMethod("RenderConversationText", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("Could not find RenderConversationText.");
        return (SafeMarkdownRenderResult)render.Invoke(
            viewModel,
            [text, true, "thread-source", "/srv/work/project", fileEnvironment])!;
    }

    private static WorkerNotification<ConversationEvent> FileEnvironmentNotification(ConversationEvent value)
        => new()
        {
            Value = value,
            StatePartitionFingerprint = "file-environment-tests",
            OwnerGeneration = 1,
            ConnectionGeneration = 1,
        };
}
