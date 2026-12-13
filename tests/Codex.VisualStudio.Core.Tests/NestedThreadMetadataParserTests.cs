using System.Text.Json;
using Codex.VisualStudio.Worker;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class NestedThreadMetadataParserTests
{
    [TestMethod]
    [DataRow("{\"parentThreadId\":\"parent-1\"}", "parent-1")]
    [DataRow("{\"source\":{\"parentThreadId\":\"parent-2\"}}", "parent-2")]
    [DataRow("{\"parentThreadId\":\"parent-1\",\"source\":{\"parentThreadId\":\"parent-2\"}}", "parent-1")]
    public void ReadParentThreadIdAcceptsBoundedThreadMetadata(string json, string expected)
    {
        using JsonDocument document = JsonDocument.Parse(json);

        Assert.AreEqual(expected, NestedThreadMetadataParser.ReadParentThreadId(document.RootElement));
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"parentThreadId\":null}")]
    [DataRow("{\"parentThreadId\":\" \"}")]
    [DataRow("{\"parentThreadId\":1}")]
    [DataRow("{\"source\":[]}")]
    public void ReadParentThreadIdIgnoresMissingOrMalformedMetadata(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);

        Assert.IsNull(NestedThreadMetadataParser.ReadParentThreadId(document.RootElement));
    }

    [TestMethod]
    public void ReadParentThreadIdEnforcesTheLengthBoundary()
    {
        string maximumLengthId = new('p', 256);
        using JsonDocument accepted = JsonDocument.Parse(JsonSerializer.Serialize(new { parentThreadId = maximumLengthId }));
        Assert.AreEqual(maximumLengthId, NestedThreadMetadataParser.ReadParentThreadId(accepted.RootElement));

        string oversizedId = new('p', 257);
        using JsonDocument rejected = JsonDocument.Parse(JsonSerializer.Serialize(new { parentThreadId = oversizedId }));
        Assert.IsNull(NestedThreadMetadataParser.ReadParentThreadId(rejected.RootElement));
    }
}
