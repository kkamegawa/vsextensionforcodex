using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using Codex.VisualStudio.Contracts;
using Codex.VisualStudio.Worker;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Codex.VisualStudio.Core.Tests;

[TestClass]
public sealed class DailyUseArtifactStoreTests
{
    [TestMethod]
    public void TryResolveRequiresExactOwnerAndConnectionGeneration()
    {
        var store = new DailyUseArtifactStore();
        ServerPath expected = ServerPath.Create("/workspace/output.png");
        Assert.IsTrue(store.TryRegister("partition-a", 4, 9, expected, out string actionId));

        Assert.IsTrue(store.TryResolve("partition-a", 4, 9, actionId, out ServerPath resolved));
        Assert.AreEqual(expected, resolved);
        Assert.IsFalse(store.TryResolve("partition-b", 4, 9, actionId, out _));
        Assert.IsFalse(store.TryResolve("partition-a", 5, 9, actionId, out _));
        Assert.IsFalse(store.TryResolve("partition-a", 4, 10, actionId, out _));
    }

    [TestMethod]
    public void RetiringGenerationInvalidatesItsActions()
    {
        var store = new DailyUseArtifactStore();
        Assert.IsTrue(store.TryRegister("partition-a", 4, 9, ServerPath.Create("/workspace/a.txt"), out string actionId));

        store.RetireGeneration(9);

        Assert.IsFalse(store.TryResolve("partition-a", 4, 9, actionId, out _));
    }

    [TestMethod]
    public void RegisteringSamePathReusesActionInsteadOfExhaustingStore()
    {
        var store = new DailyUseArtifactStore();
        ServerPath path = ServerPath.Create("/workspace/output.png");
        Assert.IsTrue(store.TryRegister("partition-a", 4, 9, path, out string first));

        for (int index = 0; index < 1000; index++)
        {
            Assert.IsTrue(store.TryRegister("partition-a", 4, 9, path, out string repeated));
            Assert.AreEqual(first, repeated);
        }

        Assert.IsTrue(store.TryRegister("partition-a", 4, 9, ServerPath.Create("/workspace/other.png"), out string other));
        Assert.AreNotEqual(first, other);
        Assert.IsTrue(store.TryRegister("partition-a", 4, 9, path, out string previewable,
            new[] { ArtifactActionKind.Preview, ArtifactActionKind.Open }));
        Assert.AreNotEqual(first, previewable);
        Assert.IsTrue(store.TryRegister("partition-a", 4, 10, path, out string nextGeneration));
        Assert.AreNotEqual(first, nextGeneration);
    }

    [TestMethod]
    public void TurnErrorReasonIgnoresNonObjectErrorPayloads()
    {
        foreach (string json in new[] { "{\"error\":null}", "{\"error\":\"boom\"}", "{\"error\":[1]}", "[]" })
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            Assert.IsNull(CodexSessionService.ReadTurnErrorReason(document.RootElement), json);
        }

        using var known = System.Text.Json.JsonDocument.Parse("{\"error\":{\"codexErrorInfo\":\"flexUnavailable\"}}");
        Assert.AreEqual("flexUnavailable", CodexSessionService.ReadTurnErrorReason(known.RootElement));

        using var policyCapacity = System.Text.Json.JsonDocument.Parse(
            "{\"error\":{\"codexErrorInfo\":{\"PolicyCapacityUnavailable\":{}}}}");
        Assert.AreEqual("policyCapacityUnavailable", CodexSessionService.ReadTurnErrorReason(policyCapacity.RootElement));

        using var completedTurn = System.Text.Json.JsonDocument.Parse(
            "{\"turn\":{\"error\":{\"codexErrorInfo\":\"policyCapacityUnavailable\"}}}");
        Assert.AreEqual("policyCapacityUnavailable", CodexSessionService.ReadTurnErrorReason(completedTurn.RootElement));

        using var historyTurn = System.Text.Json.JsonDocument.Parse(
            "{\"id\":\"turn-1\",\"error\":{\"codexErrorInfo\":\"policyCapacityUnavailable\"}}");
        Assert.AreEqual("policyCapacityUnavailable", CodexSessionService.ReadTurnErrorReason(historyTurn.RootElement));

        using var tooManyDenials = System.Text.Json.JsonDocument.Parse("{\"error\":{\"codexErrorInfo\":\"tooManyDenials\"}}");
        Assert.AreEqual("tooManyDenials", CodexSessionService.ReadTurnErrorReason(tooManyDenials.RootElement));
        AssertLocalizedTurnError("Diagnostics.TurnError.TooManyDenials", "tooManyDenials");

        using var sessionBudget = System.Text.Json.JsonDocument.Parse(
            "{\"error\":{\"codexErrorInfo\":\"sessionBudgetExceeded\"}}");
        Assert.AreEqual("sessionBudgetExceeded", CodexSessionService.ReadTurnErrorReason(sessionBudget.RootElement));
        AssertLocalizedTurnError("Diagnostics.TurnError.SessionBudgetExceeded", "sessionBudgetExceeded");

        using var inferenceHook = System.Text.Json.JsonDocument.Parse(
            "{\"turn\":{\"error\":{\"codexErrorInfo\":{\"inferenceHookDenied\":{}}}}}");
        Assert.AreEqual("inferenceHookDenied", CodexSessionService.ReadTurnErrorReason(inferenceHook.RootElement));
        AssertLocalizedTurnError("Diagnostics.TurnError.InferenceHookDenied", "inferenceHookDenied");
    }

    [TestMethod]
    public void UnknownTurnErrorsUseBoundedRedactedFallbackAndShowRetryOnlyWhenActive()
    {
        const string secret = "turn-error-secret-value";
        var redactor = new SecretRedactor();
        using IDisposable secretLease = redactor.RegisterSecret(secret);
        var service = new CodexSessionService(
            new ApprovalPolicyEngine(new PathAccessPolicy()),
            redactor);
        using JsonDocument parameters = JsonDocument.Parse(JsonSerializer.Serialize(new
        {
            error = new { message = $"{secret}{new string('x', 2_050)}" },
        }));

        CultureInfo originalUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            foreach (string cultureName in new[] { "en-US", "ja-JP" })
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(cultureName);
                string? retrying = service.BuildTurnErrorText(parameters.RootElement, "serverOverloaded", willRetry: true);
                string? terminal = service.BuildTurnErrorText(parameters.RootElement, "responseStreamDisconnected", willRetry: false);

                Assert.IsNotNull(retrying);
                Assert.IsTrue(retrying.Contains(LocalizedStrings.Get("Diagnostics.TurnError.Unknown"), StringComparison.Ordinal));
                Assert.IsTrue(retrying.Contains(LocalizedStrings.Get("Diagnostics.TurnError.Retrying"), StringComparison.Ordinal));
                Assert.IsFalse(retrying.Contains(secret, StringComparison.Ordinal));
                Assert.IsTrue(retrying.Length <= 2_048, $"The {cultureName} complete retry message must fit the display limit.");

                Assert.IsNotNull(terminal);
                Assert.IsTrue(terminal.Contains(LocalizedStrings.Get("Diagnostics.TurnError.Unknown"), StringComparison.Ordinal));
                Assert.IsFalse(terminal.Contains(LocalizedStrings.Get("Diagnostics.TurnError.Retrying"), StringComparison.Ordinal));
                Assert.IsFalse(terminal.Contains(secret, StringComparison.Ordinal));
                Assert.IsTrue(terminal.Length <= 2_048, $"The {cultureName} complete terminal message must fit the display limit.");
            }
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    [TestMethod]
    [DataRow("apiKeySpendLimitExceeded", "Diagnostics.TurnError.ApiKeySpendLimitExceeded")]
    [DataRow("projectSpendLimitExceeded", "Diagnostics.TurnError.ProjectSpendLimitExceeded")]
    [DataRow("organizationSpendLimitExceeded", "Diagnostics.TurnError.OrganizationSpendLimitExceeded")]
    public void SpendLimitReasonsRemainDistinctFromSessionBudget(string reason, string resourceKey)
    {
        using JsonDocument payload = JsonDocument.Parse($"{{\"error\":{{\"codexErrorInfo\":\"{reason}\"}}}}");

        Assert.AreEqual(reason, CodexSessionService.ReadTurnErrorReason(payload.RootElement));
        AssertLocalizedTurnError(resourceKey, reason);
        string spendLimitMessage = LocalizedStrings.Get(resourceKey);
        string sessionBudgetMessage = LocalizedStrings.Get("Diagnostics.TurnError.SessionBudgetExceeded");
        Assert.AreNotEqual(sessionBudgetMessage, spendLimitMessage);
    }

    private static void AssertLocalizedTurnError(string resourceKey, string reason)
    {
        string message = LocalizedStrings.Get(resourceKey);
        Assert.IsFalse(string.Equals(resourceKey, message, StringComparison.Ordinal), $"Missing localized resource: {resourceKey}");
        Assert.AreEqual(message, CodexSessionService.DescribeTurnErrorReason(reason));
        Assert.IsTrue(
            message.Contains("No retry was started.", StringComparison.Ordinal)
                || message.Contains("再試行は開始されていません。", StringComparison.Ordinal),
            $"Terminal error guidance must not invite a retry: {resourceKey}");
    }

    [TestMethod]
    public void TurnErrorReasonToleratesUnknownCodexErrorInfoVariants()
    {
        // CodexErrorInfo may carry unknown strings and objects (for example reviewTarget).
        // They are read without failing and never become a retry or approval reason.
        foreach (string json in new[]
        {
            "{\"error\":{\"codexErrorInfo\":\"somethingNew\"}}",
            "{\"error\":{\"codexErrorInfo\":{\"somethingNew\":{\"detail\":1}}}}",
            "{\"error\":{\"codexErrorInfo\":{\"reviewTarget\":{\"type\":\"baseBranch\"}}}}",
        })
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            Assert.IsNull(CodexSessionService.ReadTurnErrorReason(document.RootElement), json);
        }
    }

    [TestMethod]
    public void BioPolicyErrorIsRecognizedOnlyOnTier171AndHasNoRetryGuidance()
    {
        using var document = System.Text.Json.JsonDocument.Parse(
            "{\"error\":{\"codexErrorInfo\":\"bioPolicy\"}}");

        Assert.IsNull(CodexSessionService.ReadTurnErrorReason(document.RootElement, CodexFeatureTier.Baseline));
        Assert.AreEqual("bioPolicy", CodexSessionService.ReadTurnErrorReason(document.RootElement, CodexFeatureTier.Tier171));
        AssertLocalizedTurnError("Diagnostics.TurnError.BioPolicy", "bioPolicy");
    }

    [TestMethod]
    public void InlinePreviewActionIsOwnerBoundAndPreviewOnly()
    {
        byte[] png = CreatePng(1, 1);
        var store = new DailyUseArtifactStore();
        Assert.IsTrue(store.TryRegisterPreview("partition-a", 4, 9, png, "image/png", out string actionId));

        Assert.IsTrue(store.TryResolvePreview("partition-a", 4, 9, actionId, out ArtifactPreviewInfo preview));
        Assert.AreEqual("image/png", preview.MimeType);
        Assert.IsFalse(store.TryResolvePreview("partition-b", 4, 9, actionId, out _));
        Assert.IsFalse(store.TryResolve("partition-a", 4, 9, actionId, ArtifactActionKind.Open, out _));

        store.RetireOwner("partition-a", 4);
        Assert.IsFalse(store.TryResolvePreview("partition-a", 4, 9, actionId, out _));
    }

    [TestMethod]
    public void PreviewValidatorRequiresMatchingMimeSignatureAndSafeDimensions()
    {
        byte[] png = CreatePng(1, 1);
        Assert.IsTrue(ArtifactPreviewValidator.TryValidate(png, "image/png", out ArtifactPreviewInfo preview));
        Assert.AreEqual(1, preview.Width);
        Assert.AreEqual(1, preview.Height);
        Assert.AreEqual("image/png", preview.MimeType);
        Assert.IsFalse(ArtifactPreviewValidator.TryValidate(png, "image/jpeg", out _));
        Assert.IsTrue(ArtifactPreviewValidator.TryValidate(CreatePng(ArtifactPreviewValidator.MaximumDimension, 1), "image/png", out _));
        Assert.IsFalse(ArtifactPreviewValidator.TryValidate(CreatePng(4097, 1), "image/png", out _));
        Assert.IsTrue(ArtifactPreviewValidator.TryValidate(CreatePng(4000, 4000), "image/png", out _));
        Assert.IsFalse(ArtifactPreviewValidator.TryValidate(CreatePng(4000, 4001), "image/png", out _));
        Assert.IsFalse(ArtifactPreviewValidator.TryValidate(CreatePng(4096, 4096), "image/png", out _));
        Assert.IsFalse(ArtifactPreviewValidator.TryValidate(new byte[33], "image/png", out _));
        png[29] ^= 0x01;
        Assert.IsFalse(ArtifactPreviewValidator.TryValidate(png, "image/png", out _));
        Assert.IsTrue(ArtifactPreviewValidator.TryValidate(
            CreatePng(1, 1, ArtifactPreviewValidator.MaximumBytes), "image/png", out _));
        Assert.IsFalse(ArtifactPreviewValidator.TryValidate(new byte[ArtifactPreviewValidator.MaximumBytes + 1], "image/png", out _));
    }

    [TestMethod]
    public async Task SavedImageSignatureMustMatchPathMime()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Opened-handle path validation is implemented for the Windows host.");
        }

        string root = Path.Combine(Path.GetTempPath(), "artifact-signature-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string jpegPath = Path.Combine(root, "image.jpg");
        byte[] jpeg = CreateJpeg();
        Assert.IsTrue(ArtifactPreviewValidator.TryValidate(jpeg, "image/jpeg", out _));
        await File.WriteAllBytesAsync(jpegPath, jpeg);
        try
        {
            var boundary = new LocalPathBoundary();
            LocalPath localRoot = LocalPath.Create(root);
            LocalPath localPath = LocalPath.Create(jpegPath);

            Assert.IsTrue(await DailyUseArtifactFiles.HasMatchingImageSignatureAsync(
                localRoot, localPath, boundary, "image/jpeg", CancellationToken.None));
            Assert.IsFalse(await DailyUseArtifactFiles.HasMatchingImageSignatureAsync(
                localRoot, localPath, boundary, "image/png", CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [TestMethod]
    public async Task FilePreviewReadRejectsMalformedAndOversizedFiles()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Opened-handle path validation is implemented for the Windows host.");
        }

        string root = Path.Combine(Path.GetTempPath(), "artifact-preview-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string validPath = Path.Combine(root, "valid.png");
        string malformedPath = Path.Combine(root, "malformed.png");
        string oversizedPath = Path.Combine(root, "oversized.png");
        string signatureOnlyPath = Path.Combine(root, "signature-only.png");
        string markerOnlyJpegPath = Path.Combine(root, "marker-only.jpg");
        byte[] png = CreatePng(1, 1);
        await File.WriteAllBytesAsync(validPath, png);
        await File.WriteAllBytesAsync(malformedPath, new byte[33]);
        await File.WriteAllBytesAsync(oversizedPath,
            CreatePng(1, 1, ArtifactPreviewValidator.MaximumBytes + 1));
        await File.WriteAllBytesAsync(signatureOnlyPath, [137, 80, 78, 71, 13, 10, 26, 10]);
        await File.WriteAllBytesAsync(markerOnlyJpegPath, [0xFF, 0xD8, 0xFF, 0xD9]);
        try
        {
            var boundary = new LocalPathBoundary();
            LocalPath localRoot = LocalPath.Create(root);
            ArtifactPreviewInfo? valid = await DailyUseArtifactFiles.TryReadPreviewAsync(localRoot,
                LocalPath.Create(validPath), boundary, "image/png", CancellationToken.None);
            ArtifactPreviewInfo? malformed = await DailyUseArtifactFiles.TryReadPreviewAsync(localRoot,
                LocalPath.Create(malformedPath), boundary, "image/png", CancellationToken.None);
            ArtifactPreviewInfo? oversized = await DailyUseArtifactFiles.TryReadPreviewAsync(localRoot,
                LocalPath.Create(oversizedPath), boundary, "image/png", CancellationToken.None);
            bool signatureOnlyAccepted = await DailyUseArtifactFiles.HasMatchingImageSignatureAsync(localRoot,
                LocalPath.Create(signatureOnlyPath), boundary, "image/png", CancellationToken.None);
            bool markerOnlyJpegAccepted = await DailyUseArtifactFiles.HasMatchingImageSignatureAsync(localRoot,
                LocalPath.Create(markerOnlyJpegPath), boundary, "image/jpeg", CancellationToken.None);
            bool validOversizedAccepted = await DailyUseArtifactFiles.HasMatchingImageSignatureAsync(localRoot,
                LocalPath.Create(oversizedPath), boundary, "image/png", CancellationToken.None);

            Assert.IsNotNull(valid);
            Assert.IsNull(malformed);
            Assert.IsNull(oversized);
            Assert.IsFalse(signatureOnlyAccepted, "A PNG signature alone must not permit file actions.");
            Assert.IsFalse(markerOnlyJpegAccepted, "JPEG start/end markers alone must not permit file actions.");
            Assert.IsTrue(validOversizedAccepted, "A structurally valid image over the preview byte limit retains file actions.");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    internal static byte[] CreatePng(int width, int height, int? totalBytes = null)
    {
        using var output = new MemoryStream();
        output.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 });
        var header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), (uint)height);
        header[8] = 8;
        header[9] = 6;
        WritePngChunk(output, "IHDR"u8, header);

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            zlib.Write(new byte[] { 0, 255, 0, 0, 255 });
        }

        WritePngChunk(output, "IDAT"u8, compressed.ToArray());
        if (totalBytes is int requestedBytes)
        {
            int textLength = requestedBytes - checked((int)output.Length) - 24;
            if (textLength < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(totalBytes), "The requested PNG length is too small.");
            }

            byte[] text = new byte[textLength];
            if (text.Length >= 2)
            {
                text[0] = (byte)'k';
                text.AsSpan(2).Fill((byte)'x');
            }

            WritePngChunk(output, "tEXt"u8, text);
        }

        WritePngChunk(output, "IEND"u8, Array.Empty<byte>());
        return output.ToArray();
    }

    private static byte[] CreateJpeg()
        =>
        [
            0xFF, 0xD8,
            0xFF, 0xC0, 0x00, 0x08, 0x08, 0x00, 0x01, 0x00, 0x01, 0x01,
            0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00,
            0x00,
            0xFF, 0xD9,
        ];

    private static void WritePngChunk(MemoryStream output, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(length, (uint)data.Length);
        output.Write(length);
        int crcStart = checked((int)output.Length);
        output.Write(chunkType);
        output.Write(data);
        uint crc = PngCrc(output.GetBuffer().AsSpan(crcStart, chunkType.Length + data.Length));
        Span<byte> checksum = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(checksum, crc);
        output.Write(checksum);
    }

    private static uint PngCrc(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1;
            }
        }

        return ~crc;
    }
}
