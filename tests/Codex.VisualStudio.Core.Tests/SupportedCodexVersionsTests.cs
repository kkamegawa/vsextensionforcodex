using System.Text.Json;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class SupportedCodexVersionsTests
{
    [TestMethod]
    public void CompiledVersionsMatchTheContractManifest()
    {
        using JsonDocument manifest = JsonDocument.Parse(File.ReadAllText(FindManifest()));
        JsonElement root = manifest.RootElement;

        Assert.AreEqual(6, root.GetProperty("schemaVersion").GetInt32());
        Assert.AreEqual("0.171.0", SupportedCodexVersions.Minimum);
        Assert.AreEqual("0.180.0", SupportedCodexVersions.Target);
        Assert.AreEqual("0.177.3", SupportedCodexVersions.Recommended);
        Assert.AreEqual(SupportedCodexVersions.Recommended, root.GetProperty("recommendedVersion").GetString());
        Assert.AreEqual(SupportedCodexVersions.Minimum, root.GetProperty("minimumVersion").GetString());
        Assert.AreEqual(SupportedCodexVersions.Target, root.GetProperty("targetVersion").GetString());
        JsonElement stableClientRequests = root
            .GetProperty("methodsByVersion")
            .GetProperty(SupportedCodexVersions.Target)
            .GetProperty("stable")
            .GetProperty("clientRequests");
        foreach (string method in new[] { "account/workspaceMessages/read", "account/organizationMessages/dismiss" })
        {
            Assert.IsTrue(
                stableClientRequests.EnumerateArray().Any(candidate => candidate.GetString() == method),
                $"The 0.180.0 stable contract must include {method}.");
        }
        Assert.AreEqual("0.170.0", SupportedCodexVersions.Tier170);
        Assert.AreEqual("0.171.0", SupportedCodexVersions.Tier171);
        Assert.AreEqual("0.172.0", SupportedCodexVersions.Tier172);
        Assert.AreEqual("0.173.0", SupportedCodexVersions.Tier173);
        Assert.AreEqual("0.174.0", SupportedCodexVersions.Tier174);
        Assert.AreEqual("0.175.0", SupportedCodexVersions.Tier175);
        Assert.AreEqual("0.180.0", SupportedCodexVersions.Tier180);
        CollectionAssert.AreEqual(
            new[] { "0.170.0" },
            root.GetProperty("compatibilityVersions").EnumerateArray().Select(version => version.GetString()).ToArray());
        CollectionAssert.AreEqual(
            new[] { "0.171.0" },
            root.GetProperty("regressionVersions").EnumerateArray().Select(version => version.GetString()).ToArray());
    }

    [TestMethod]
    [DataRow("0.168.0-alpha.1", CodexFeatureTier.Unsupported)]
    [DataRow("0.168.0", CodexFeatureTier.Unsupported)]
    [DataRow("0.168.0+build.7", CodexFeatureTier.Unsupported)]
    [DataRow("0.168.9", CodexFeatureTier.Unsupported)]
    [DataRow("0.169.0-alpha.1", CodexFeatureTier.Unsupported)]
    [DataRow("0.169.0+build.7", CodexFeatureTier.Unsupported)]
    [DataRow("0.169.0", CodexFeatureTier.Unsupported)]
    [DataRow("0.169.1", CodexFeatureTier.Unsupported)]
    [DataRow("0.169.1-alpha.1", CodexFeatureTier.Unsupported)]
    [DataRow("0.170.0-alpha.1", CodexFeatureTier.Unsupported)]
    [DataRow("0.170.0+build.7", CodexFeatureTier.Tier170)]
    [DataRow("0.170.0", CodexFeatureTier.Tier170)]
    [DataRow("0.170.1", CodexFeatureTier.Tier170)]
    [DataRow("0.170.1-beta.1", CodexFeatureTier.Unsupported)]
    [DataRow("0.171.0-alpha.1", CodexFeatureTier.Unsupported)]
    [DataRow("0.171.0+build.7", CodexFeatureTier.Tier171)]
    [DataRow("0.171.0", CodexFeatureTier.Tier171)]
    [DataRow("0.171.1", CodexFeatureTier.Tier171)]
    [DataRow("0.172.0", CodexFeatureTier.Tier172)]
    [DataRow("0.173.0", CodexFeatureTier.Tier173)]
    [DataRow("0.174.0", CodexFeatureTier.Tier174)]
    [DataRow("0.175.0-alpha.1", CodexFeatureTier.Tier174)]
    [DataRow("0.175.0", CodexFeatureTier.Tier175)]
    [DataRow("0.180.0-alpha.1", CodexFeatureTier.Tier175)]
    [DataRow("0.180.0", CodexFeatureTier.Tier180)]
    [DataRow("0.180.1", CodexFeatureTier.Tier180)]
    [DataRow("0.181.0", CodexFeatureTier.Tier180)]
    public void GetFeatureTierUsesTheSupportedVersionBoundaries(string version, CodexFeatureTier expected)
        => Assert.AreEqual(expected, CodexCliVersion.GetFeatureTier(CodexCliVersion.Parse(version)));

    [TestMethod]
    public void CompareToUsesSemVerPrereleaseAndBuildMetadataPrecedence()
    {
        CodexCliVersion prerelease = CodexCliVersion.Parse("0.174.0-alpha.1");
        CodexCliVersion release = CodexCliVersion.Parse("0.174.0");

        Assert.IsTrue(prerelease.CompareTo(release) < 0);
        Assert.AreEqual(
            0,
            CodexCliVersion.Parse("0.174.0+build.1").CompareTo(CodexCliVersion.Parse("0.174.0+build.2")));
    }

    [TestMethod]
    [DataRow("0.174.0-alpha.1", false)]
    [DataRow("0.174.0+build.7", false)]
    [DataRow("0.174.0", false)]
    [DataRow("0.175.0-alpha.1", false)]
    [DataRow("0.175.0", false)]
    [DataRow("0.173.0", false)]
    [DataRow("0.173.1", false)]
    [DataRow("0.174.1-alpha.1", false)]
    [DataRow("0.174.1", false)]
    [DataRow("0.175.1-alpha.1", false)]
    [DataRow("0.175.1", false)]
    [DataRow("0.176.0", false)]
    [DataRow("0.179.0", false)]
    [DataRow("0.179.1-alpha.1", false)]
    [DataRow("0.180.0", false)]
    [DataRow("0.180.1", true)]
    public void IsNewerThanTargetUsesSemVerPrecedence(string version, bool expected)
        => Assert.AreEqual(expected, CodexCliVersion.Parse(version).IsNewerThanTarget);

    private static string FindManifest()
    {
        for (DirectoryInfo? directory = new(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            string candidate = Path.Combine(directory.FullName, "app-server-contract.json");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException("Could not find app-server-contract.json above the test output directory.");
    }
}
