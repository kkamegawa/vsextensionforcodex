using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;
using System.Diagnostics;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class SecurityServicesTests
{
    [TestMethod]
    public void SecretRedactor_RemovesCommonCredentials()
    {
        var redactor = new SecretRedactor();

        string result = redactor.Redact("Authorization: Bearer abc123 token=secret password:hunter2 sk-proj-test-secret-value ghp_123456789012345678901234567890 normal=value");

        Assert.IsFalse(result.Contains("abc123", StringComparison.Ordinal));
        Assert.IsFalse(result.Contains("secret", StringComparison.Ordinal));
        Assert.IsFalse(result.Contains("hunter2", StringComparison.Ordinal));
        Assert.IsFalse(result.Contains("sk-proj-test-secret-value", StringComparison.Ordinal));
        Assert.IsFalse(result.Contains("ghp_123456789012345678901234567890", StringComparison.Ordinal));
        Assert.IsTrue(result.Contains("normal=value", StringComparison.Ordinal));
    }

    [TestMethod]
    [DataRow("archive", ApprovalRiskCategory.Destructive)]
    [DataRow("unarchive", ApprovalRiskCategory.Destructive)]
    [DataRow("delete", ApprovalRiskCategory.Destructive)]
    [DataRow("revert", ApprovalRiskCategory.Destructive)]
    public void ApprovalPolicyEngine_ThreadMutationFailsClosedForInvalidIdentityAndClassifiesValidActions(
        string action,
        ApprovalRiskCategory expectedRisk)
    {
        var policy = new ApprovalPolicyEngine(new PathAccessPolicy());
        Assert.IsTrue(policy.EvaluateThreadMutation(null, "delete").IsBlocked);
        Assert.IsTrue(policy.EvaluateThreadMutation("thread-1", "delete;rm").IsBlocked);

        ApprovalPolicyResult valid = policy.EvaluateThreadMutation("thread-1", action);
        Assert.IsFalse(valid.IsBlocked);
        Assert.AreEqual(expectedRisk, valid.Risk);
        StringAssert.Contains(valid.RiskKey, $"thread:{action}:thread-1");
    }

    [TestMethod]
    public void SecretRedactor_DoesNotRedactCredentialLikeIdentifierSuffixes()
    {
        var redactor = new SecretRedactor();
        const string input = "cancellation_token: CancellationToken cancellation_token=value cancellation_token = value";

        Assert.AreEqual(input, redactor.Redact(input));
    }

    [TestMethod]
    public void SecretRedactor_RedactsPrefixedCredentialKeys()
    {
        var redactor = new SecretRedactor();
        const string input = "DB_PASSWORD=hunter2 GITHUB_TOKEN=gh-value AZURE_OPENAI_API_KEY=azure-value refresh_token: refresh-value --token=flag-value cancellationToken: CancellationToken.None";

        string result = redactor.Redact(input);

        Assert.AreEqual("DB_PASSWORD=[REDACTED] GITHUB_TOKEN=[REDACTED] AZURE_OPENAI_API_KEY=[REDACTED] refresh_token: [REDACTED] --token=[REDACTED] cancellationToken: CancellationToken.None", result);
    }

    [TestMethod]
    public void SecretRedactor_RedactsCredentialKeysAndRegisteredSecrets()
    {
        var redactor = new SecretRedactor();
        using IDisposable registeredSecret = redactor.RegisterSecret("custom-secret-value");
        const string input = "token=secret api_key:api-value api-key = dash-value access_token=access-value client_secret:client-value password = password-value oauth-token=oauth-secret x-api-key=extended-value custom-secret-value";

        string result = redactor.Redact(input);

        Assert.AreEqual("token=[REDACTED] api_key:[REDACTED] api-key = [REDACTED] access_token=[REDACTED] client_secret:[REDACTED] password = [REDACTED] oauth-token=[REDACTED] x-api-key=[REDACTED] [REDACTED]", result);
    }

    [TestMethod]
    public void SecretRedactor_RedactsShortRegisteredValuesOnlyAtTokenBoundaries()
    {
        var redactor = new SecretRedactor();
        using IDisposable oneLease = redactor.RegisterSecret("1");
        using IDisposable trueLease = redactor.RegisterSecret("true");
        const string input = "setting=1; flag=true; phrase=trueish; id=abc1; status=401; version=1.2.3";

        string result = redactor.Redact(input);

        Assert.AreEqual(
            "setting=[REDACTED]; flag=[REDACTED]; phrase=trueish; id=abc1; status=401; version=1.2.3",
            result);
    }

    [TestMethod]
    public void PathAccessPolicy_NormalizesCaseAndParentSegments()
    {
        string root = Path.Combine(Path.GetTempPath(), "CodexVsTests", "Workspace");
        var policy = new PathAccessPolicy();

        PathAccessResult result = policy.Evaluate(Path.Combine(root, "src", "..", "README.md"), root.ToUpperInvariant());

        Assert.IsTrue(result.IsValid);
        Assert.IsTrue(result.IsWithinWorkspace);
        Assert.IsTrue(result.NormalizedPath.EndsWith("README.md", StringComparison.OrdinalIgnoreCase));
    }

    [TestMethod]
    public void PathAccessPolicy_DetectsWorkspaceOutside()
    {
        string root = Path.Combine(Path.GetTempPath(), "CodexVsTests", "Workspace");
        var policy = new PathAccessPolicy();

        PathAccessResult result = policy.Evaluate(Path.Combine(root, "..", "secret.txt"), root);

        Assert.IsTrue(result.IsValid);
        Assert.IsFalse(result.IsWithinWorkspace);
    }

    [TestMethod]
    public void PathAccessPolicy_ResolvesRelativePathsAgainstWorkspace()
    {
        string root = Path.Combine(Path.GetTempPath(), "CodexVsTests", "Workspace");
        var policy = new PathAccessPolicy();

        PathAccessResult result = policy.Evaluate(Path.Combine("src", "file.cs"), root);

        Assert.IsTrue(result.IsValid);
        Assert.IsTrue(result.IsWithinWorkspace);
        Assert.AreEqual(Path.Combine(root, "src", "file.cs"), result.NormalizedPath, true);
    }

    [TestMethod]
    public void PathAccessPolicy_ResolvesSymbolicLinkOutsideWorkspace()
    {
        string testRoot = Path.Combine(Path.GetTempPath(), "CodexVsTests", Guid.NewGuid().ToString("N"));
        string workspace = Path.Combine(testRoot, "workspace");
        string outside = Path.Combine(testRoot, "outside");
        Directory.CreateDirectory(workspace);
        Directory.CreateDirectory(outside);
        string link = Path.Combine(workspace, "linked");
        try
        {
            CreateDirectoryLink(link, outside);
            var policy = new PathAccessPolicy();

            PathAccessResult result = policy.Evaluate(Path.Combine(link, "secret.txt"), workspace);

            Assert.IsTrue(result.IsValid);
            Assert.IsFalse(result.IsWithinWorkspace);
        }
        finally
        {
            if (Directory.Exists(link))
            {
                Directory.Delete(link);
            }

            Directory.Delete(testRoot, recursive: true);
        }
    }

    [TestMethod]
    public void ApprovalPolicy_ClassifiesDestructiveCommand()
    {
        string root = Path.Combine(Path.GetTempPath(), "CodexVsTests", "Workspace");
        var policy = new ApprovalPolicyEngine(new PathAccessPolicy());

        ApprovalPolicyResult result = policy.EvaluateCommand("git reset --hard", root, root, null, null);

        Assert.AreEqual(ApprovalRiskCategory.Destructive, result.Risk);
    }

    [TestMethod]
    public void ApprovalPolicy_ClassifiesNetworkByDestination()
    {
        string root = Path.Combine(Path.GetTempPath(), "CodexVsTests", "Workspace");
        var policy = new ApprovalPolicyEngine(new PathAccessPolicy());

        ApprovalPolicyResult result = policy.EvaluateCommand(null, root, root, "api.example.com", 443);

        Assert.AreEqual(ApprovalRiskCategory.Network, result.Risk);
        Assert.AreEqual("network:api.example.com:443", result.RiskKey);
    }

    [TestMethod]
    public void ApprovalPolicy_ClassifiesCredentialValues()
    {
        string root = Path.Combine(Path.GetTempPath(), "CodexVsTests", "Workspace");
        var policy = new ApprovalPolicyEngine(new PathAccessPolicy());

        ApprovalPolicyResult result = policy.EvaluateCommand(
            "curl -H \"Authorization: Bearer abcdefghijklmnopqrstuvwxyz\" https://example.com",
            root,
            root,
            null,
            null);

        Assert.AreEqual(ApprovalRiskCategory.CredentialOAuth, result.Risk);
    }

    [TestMethod]
    public void ApprovalPolicy_BlocksFileWriteUnderProtectedDirectory()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("This test uses Windows-specific protected paths.");
        }

        string root = Path.Combine(Path.GetTempPath(), "CodexVsTests", "Workspace");
        var protectedPolicy = new ProtectedDirectoryPolicy(new[] { @"C:\Program Files" });
        var policy = new ApprovalPolicyEngine(new PathAccessPolicy(), protectedPolicy);

        ApprovalPolicyResult result = policy.EvaluateFile(@"C:\Program Files\PowerShell\7\hello.cs", root);

        Assert.IsTrue(result.IsBlocked);
        Assert.AreEqual(ApprovalRiskCategory.WorkspaceOutside, result.Risk);
    }

    [TestMethod]
    public void ApprovalPolicy_BlocksCommandWithCwdUnderProtectedDirectory()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("This test uses a Windows-specific protected cwd.");
        }

        string root = Path.Combine(Path.GetTempPath(), "CodexVsTests", "Workspace");
        var protectedPolicy = new ProtectedDirectoryPolicy(new[] { @"C:\Program Files" });
        var policy = new ApprovalPolicyEngine(new PathAccessPolicy(), protectedPolicy);

        ApprovalPolicyResult result = policy.EvaluateCommand("echo hi", @"C:\Program Files\PowerShell\7", root, null, null);

        Assert.IsTrue(result.IsBlocked);
        Assert.AreEqual(ApprovalRiskCategory.WorkspaceOutside, result.Risk);
    }

    [TestMethod]
    public void ApprovalPolicy_DoesNotBlockNonProtectedWorkspaceFile()
    {
        string root = Path.Combine(Path.GetTempPath(), "CodexVsTests", "Workspace");
        var protectedPolicy = new ProtectedDirectoryPolicy(new[] { @"C:\Program Files" });
        var policy = new ApprovalPolicyEngine(new PathAccessPolicy(), protectedPolicy);

        ApprovalPolicyResult result = policy.EvaluateFile(Path.Combine(root, "hello.cs"), root);

        Assert.IsFalse(result.IsBlocked);
        Assert.AreEqual(ApprovalRiskCategory.WorkspaceWrite, result.Risk);
    }

    [TestMethod]
    public void ApprovalGrantStore_EnforcesTurnThreadAndSessionScopes()
    {
        DateTimeOffset now = new(2026, 11, 18, 2, 30, 0, TimeSpan.Zero);
        var store = new ApprovalGrantStore(new FixedUtcTimeProvider(now));
        var turnRequest = Request("risk", "thread-1", "turn-1");
        var sameThreadNextTurn = Request("risk", "thread-1", "turn-2");
        var otherThread = Request("risk", "thread-2", "turn-3");

        store.Add(turnRequest, ApprovalScope.Turn);
        Assert.IsTrue(store.IsApproved(turnRequest));
        Assert.AreEqual(now, store.FindApproval(turnRequest)!.CreatedAt);
        Assert.IsFalse(store.IsApproved(sameThreadNextTurn));
        store.EndTurn("thread-1", "turn-1");
        Assert.IsFalse(store.IsApproved(turnRequest));

        store.Add(turnRequest, ApprovalScope.Thread);
        Assert.IsTrue(store.IsApproved(sameThreadNextTurn));
        Assert.IsFalse(store.IsApproved(otherThread));
        store.EndThread("thread-1");
        Assert.IsFalse(store.IsApproved(sameThreadNextTurn));

        store.Add(turnRequest, ApprovalScope.Session);
        Assert.IsTrue(store.IsApproved(otherThread));
        Assert.AreEqual(1, store.Snapshot().Count);
        store.Clear();
        Assert.AreEqual(0, store.Snapshot().Count);
    }

    private static ApprovalRequest Request(string riskKey, string threadId, string turnId) => new()
    {
        RiskKey = riskKey,
        ThreadId = threadId,
        TurnId = turnId,
    };

    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            ArgumentList = { "/d", "/c", "mklink", "/J", link, target },
        }) ?? throw new InvalidOperationException("Failed to start mklink.");
        process.StandardOutput.ReadToEnd();
        string error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0 || !Directory.Exists(link))
        {
            Assert.Inconclusive($"Directory junctions are unavailable (exit code {process.ExitCode}): {error}");
        }
    }

    private sealed class FixedUtcTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
