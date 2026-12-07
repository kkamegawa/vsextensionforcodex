using System.Text.RegularExpressions;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Worker;

public interface ISecretRedactor
{
    string Redact(string? value);

    // Registers an exact secret value (for example a bearer token read from a token file) for
    // literal redaction until the returned lease is disposed. Leases are reference counted, so a
    // duplicate registration never removes another active lease for the same value.
    IDisposable RegisterSecret(string secret) => NoopLease.Instance;

    private sealed class NoopLease : IDisposable
    {
        public static readonly NoopLease Instance = new();

        public void Dispose()
        {
        }
    }
}

public sealed partial class SecretRedactor : ISecretRedactor
{
    private const int MinimumSecretSubstringLength = 8;

    private readonly Lock secretsGate = new();
    private readonly Dictionary<string, int> registeredSecrets = new(StringComparer.Ordinal);
    private string[] secretSnapshot = [];

    public IDisposable RegisterSecret(string secret)
    {
        ArgumentException.ThrowIfNullOrEmpty(secret);
        lock (secretsGate)
        {
            registeredSecrets[secret] = registeredSecrets.TryGetValue(secret, out int count) ? count + 1 : 1;
            RefreshSnapshot();
        }

        return new SecretLease(this, secret);
    }

    internal int ActiveSecretCount
    {
        get
        {
            lock (secretsGate)
            {
                return registeredSecrets.Count;
            }
        }
    }

    public string Redact(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value ?? string.Empty;
        }

        string result = value;

        // Literal secrets first, longest first, so a registered token is removed even when it
        // appears without any "token=" or "Authorization:" marker.
        foreach (string secret in Volatile.Read(ref secretSnapshot))
        {
            result = secret.Length < MinimumSecretSubstringLength
                ? RedactShortSecretToken(result, secret)
                : result.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
        }

        result = AuthorizationRegex().Replace(result, "$1[REDACTED]");
        result = KeyValueSecretRegex().Replace(result, RedactKeyValue);
        result = TokenValueRegex().Replace(result, "[REDACTED]");
        result = PrivateKeyRegex().Replace(result, "-----BEGIN PRIVATE KEY-----[REDACTED]-----END PRIVATE KEY-----"); // gitleaks:allow
        return result;
    }

    private static string RedactShortSecretToken(string value, string secret)
    {
        var result = new System.Text.StringBuilder(value.Length);
        int emittedThrough = 0;
        int searchFrom = 0;
        int index;
        while ((index = value.IndexOf(secret, searchFrom, StringComparison.Ordinal)) >= 0)
        {
            int end = index + secret.Length;
            bool leftBoundary = IsShortSecretBoundary(value, index, secret, isLeft: true);
            bool rightBoundary = IsShortSecretBoundary(value, end, secret, isLeft: false);
            if (!leftBoundary || !rightBoundary)
            {
                searchFrom = index + 1;
                continue;
            }

            result.Append(value, emittedThrough, index - emittedThrough);
            result.Append("[REDACTED]");
            emittedThrough = end;
            searchFrom = end;
        }

        if (emittedThrough == 0)
        {
            return value;
        }

        result.Append(value, emittedThrough, value.Length - emittedThrough);
        return result.ToString();
    }

    private static bool IsShortSecretBoundary(string value, int boundaryIndex, string secret, bool isLeft)
    {
        if (boundaryIndex == (isLeft ? 0 : value.Length))
        {
            return true;
        }

        char secretEdge = isLeft ? secret[0] : secret[^1];
        char adjacent = value[isLeft ? boundaryIndex - 1 : boundaryIndex];
        if (!char.IsLetterOrDigit(secretEdge) || !char.IsLetterOrDigit(adjacent))
        {
            // Punctuation separates a short secret from adjacent text, so mask the known value
            // even when a CLI formats it with punctuation such as a trailing period or hyphen.
            // A period inside a numeric token (for example, version 1.2.3) is the exception.
            if (adjacent == '.' && secret.All(static character => char.IsDigit(character)))
            {
                int otherIndex = isLeft ? boundaryIndex - 2 : boundaryIndex + 1;
                if (otherIndex >= 0
                    && otherIndex < value.Length
                    && char.IsDigit(value[otherIndex]))
                {
                    return false;
                }
            }

            return true;
        }

        return false;
    }

    private void Release(string secret)
    {
        lock (secretsGate)
        {
            if (!registeredSecrets.TryGetValue(secret, out int count))
            {
                return;
            }

            if (count <= 1)
            {
                registeredSecrets.Remove(secret);
            }
            else
            {
                registeredSecrets[secret] = count - 1;
            }

            RefreshSnapshot();
        }
    }

    private void RefreshSnapshot()
        => Volatile.Write(
            ref secretSnapshot,
            registeredSecrets.Keys.OrderByDescending(static key => key.Length).ToArray());

    private sealed class SecretLease : IDisposable
    {
        private SecretRedactor? owner;
        private readonly string secret;

        public SecretLease(SecretRedactor owner, string secret)
        {
            this.owner = owner;
            this.secret = secret;
        }

        public void Dispose() => Interlocked.Exchange(ref owner, null)?.Release(secret);
    }

    [GeneratedRegex(@"(?i)(authorization\s*:\s*(?:bearer|basic)\s+)[^\s]+")]
    private static partial Regex AuthorizationRegex();

    // Over-redaction is the safe failure: any identifier that ends with a credential key name is
    // redacted, including prefixed names such as DB_PASSWORD, GITHUB_TOKEN, or refresh_token.
    // Only identifiers known never to hold a secret are kept.
    private static string RedactKeyValue(Match match)
    {
        string key = match.Groups["key"].Value;
        return IsNonSecretIdentifier(key)
            ? match.Value
            : string.Concat(key, match.Groups["separator"].Value, "[REDACTED]");
    }

    private static bool IsNonSecretIdentifier(string key)
    {
        string normalized = key.Replace("_", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal);
        return NonSecretIdentifiers.Contains(normalized);
    }

    private static readonly HashSet<string> NonSecretIdentifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "cancellationtoken",
    };

    [GeneratedRegex(@"(?i)(?<![\p{L}\p{N}_-])(?<key>[\p{L}\p{N}_-]*(?:api[_-]?key|token|password|client[_-]?secret|access[_-]?token))(?<separator>\s*[=:]\s*)[^\s;,""]+")]
    private static partial Regex KeyValueSecretRegex();

    [GeneratedRegex(@"(?i)\b(?:sk-[a-z0-9_-]{16,}|gh[pousr]_[a-z0-9]{20,})\b")]
    private static partial Regex TokenValueRegex();

    [GeneratedRegex(@"-----BEGIN (?:RSA |EC |OPENSSH )?PRIVATE KEY-----[\s\S]*?-----END (?:RSA |EC |OPENSSH )?PRIVATE KEY-----")]
    private static partial Regex PrivateKeyRegex();
}

public interface IPathAccessPolicy
{
    PathAccessResult Evaluate(string path, string workspaceRoot);
}

public sealed record PathAccessResult(string NormalizedPath, bool IsWithinWorkspace, bool IsValid, string? Reason);

public sealed class PathAccessPolicy : IPathAccessPolicy
{
    public PathAccessResult Evaluate(string path, string workspaceRoot)
    {
        try
        {
            string normalizedRoot = Normalize(workspaceRoot, Environment.CurrentDirectory);
            string normalizedPath = Normalize(path, normalizedRoot);
            bool isWithin = normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
                || normalizedPath.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
            return new PathAccessResult(normalizedPath, isWithin, true, isWithin ? null : "The path is outside the workspace.");
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
        {
            return new PathAccessResult(path, false, false, ex.Message);
        }
    }

    private static string Normalize(string path, string basePath)
    {
        string fullPath = Path.GetFullPath(path, basePath);
        string root = Path.GetPathRoot(fullPath) ?? throw new ArgumentException("The path has no root.", nameof(path));
        string current = root;
        string remainder = fullPath[root.Length..];
        foreach (string segment in remainder.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (string.IsNullOrEmpty(segment))
            {
                continue;
            }

            string candidate = Path.Combine(current, segment);
            FileSystemInfo? info = Directory.Exists(candidate)
                ? new DirectoryInfo(candidate)
                : File.Exists(candidate)
                    ? new FileInfo(candidate)
                    : null;
            if (info is not null && info.LinkTarget is not null)
            {
                FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
                current = target?.FullName ?? candidate;
            }
            else
            {
                current = candidate;
            }
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(current));
    }
}

/// <summary>Resolves existing symlinks and junctions before a mapped path crosses a local trust boundary.</summary>
public sealed class LocalPathBoundary : ILocalPathBoundary
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    public LocalPathBoundary(IPathAccessPolicy? pathAccessPolicy = null)
    {
        _ = pathAccessPolicy;
    }

    public bool IsWithinRoot(LocalPath root, LocalPath candidate)
    {
        if (root is null || candidate is null
            || !IsHostCompatible(root)
            || !IsHostCompatible(candidate)
            || root.Family != candidate.Family
            || !TryResolvePhysicalPath(root.Value, out string physicalRoot)
            || !TryResolvePhysicalPath(candidate.Value, out string physicalCandidate))
        {
            return false;
        }

        physicalRoot = Path.TrimEndingDirectorySeparator(physicalRoot);
        physicalCandidate = Path.TrimEndingDirectorySeparator(physicalCandidate);
        string rootPrefix = physicalRoot.EndsWith(Path.DirectorySeparatorChar)
            || physicalRoot.EndsWith(Path.AltDirectorySeparatorChar)
            ? physicalRoot
            : physicalRoot + Path.DirectorySeparatorChar;
        return physicalCandidate.Equals(physicalRoot, PathComparison)
            || physicalCandidate.StartsWith(rootPrefix, PathComparison);
    }

    private static bool IsHostCompatible(LocalPath path)
        => OperatingSystem.IsWindows()
            ? path.Family is PathFamily.WindowsDrive or PathFamily.WindowsUnc
            : path.Family == PathFamily.Posix;

    private static bool TryResolvePhysicalPath(string path, out string resolved)
    {
        resolved = string.Empty;
        try
        {
            resolved = ResolvePhysicalPath(path, new HashSet<string>(PathComparison == StringComparison.OrdinalIgnoreCase
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal), 0);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException
            or IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or PathTooLongException
            or System.Security.SecurityException)
        {
            return false;
        }
    }

    private static string ResolvePhysicalPath(string path, HashSet<string> activeLinks, int depth)
    {
        if (depth > 64)
        {
            throw new IOException("The local path contains too many nested symbolic links.");
        }

        string fullPath = Path.GetFullPath(path);
        string root = Path.GetPathRoot(fullPath) ?? string.Empty;
        if (root.Length == 0)
        {
            throw new IOException("The local path has no filesystem root.");
        }

        string current = root;
        string remainder = fullPath[root.Length..];
        foreach (string segment in remainder.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment.Length == 0)
            {
                continue;
            }

            string next = Path.Combine(current, segment);
            FileInfo fileInfo = new(next);
            DirectoryInfo directoryInfo = new(next);
            string? linkTarget = fileInfo.LinkTarget ?? directoryInfo.LinkTarget;
            FileAttributes? attributes = TryGetAttributes(fileInfo);
            if (attributes is null)
            {
                attributes = TryGetAttributes(directoryInfo);
            }

            if (attributes is null)
            {
                if (linkTarget is not null)
                {
                    throw new IOException("The local path contains a broken reparse point.");
                }

                // A not-yet-created leaf is permitted; all existing ancestors have
                // already been checked as the path was walked from its filesystem root.
                current = next;
                continue;
            }

            bool isReparsePoint = (attributes.Value & FileAttributes.ReparsePoint) != 0;
            if (!isReparsePoint)
            {
                if (linkTarget is not null)
                {
                    throw new IOException("The filesystem reported a link without a reparse point.");
                }

                current = next;
                continue;
            }

            if (string.IsNullOrWhiteSpace(linkTarget) || !activeLinks.Add(next))
            {
                throw new IOException("The local path contains an unresolved or cyclic reparse point.");
            }

            try
            {
                FileSystemInfo info = fileInfo.LinkTarget is not null ? fileInfo : directoryInfo;
                FileSystemInfo? target = info.ResolveLinkTarget(returnFinalTarget: true);
                if (target is null)
                {
                    throw new IOException("The local path contains an unresolved reparse point.");
                }

                // Resolve the whole target path, including every ancestor. ResolveLinkTarget
                // only guarantees the final target object, not that its parent chain is physical.
                current = ResolvePhysicalPath(target.FullName, activeLinks, depth + 1);
            }
            finally
            {
                activeLinks.Remove(next);
            }
        }

        return Path.GetFullPath(current);
    }

    private static FileAttributes? TryGetAttributes(FileSystemInfo info)
    {
        try
        {
            return File.GetAttributes(info.FullName);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }
}

public sealed record ApprovalPolicyResult(
    ApprovalRiskCategory Risk,
    string RiskKey,
    bool IsBlocked,
    string? BlockReason);

public interface IApprovalPolicyEngine
{
    ApprovalPolicyResult EvaluateCommand(string? command, string? cwd, string workspaceRoot, string? networkHost, int? networkPort);

    ApprovalPolicyResult EvaluateFile(string? path, string workspaceRoot);

    ApprovalPolicyResult EvaluateThreadMutation(string? threadId, string? action)
        => new(ApprovalRiskCategory.Destructive, "thread-mutation", true, "Thread mutation policy is unavailable.");
}

public sealed partial class ApprovalPolicyEngine : IApprovalPolicyEngine
{
    private readonly IPathAccessPolicy pathPolicy;
    private readonly IProtectedDirectoryPolicy protectedDirectoryPolicy;

    public ApprovalPolicyEngine(IPathAccessPolicy pathPolicy)
        : this(pathPolicy, new ProtectedDirectoryPolicy())
    {
    }

    public ApprovalPolicyEngine(IPathAccessPolicy pathPolicy, IProtectedDirectoryPolicy protectedDirectoryPolicy)
    {
        this.pathPolicy = pathPolicy;
        this.protectedDirectoryPolicy = protectedDirectoryPolicy;
    }

    public ApprovalPolicyResult EvaluateCommand(
        string? command,
        string? cwd,
        string workspaceRoot,
        string? networkHost,
        int? networkPort)
    {
        if (!string.IsNullOrWhiteSpace(networkHost))
        {
            return new ApprovalPolicyResult(
                ApprovalRiskCategory.Network,
                $"network:{networkHost.ToLowerInvariant()}:{networkPort?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "*"}",
                false,
                null);
        }

        if (CredentialRegex().IsMatch(command ?? string.Empty) || SecretValueRegex().IsMatch(command ?? string.Empty))
        {
            return new ApprovalPolicyResult(ApprovalRiskCategory.CredentialOAuth, "credential", false, null);
        }

        if (DestructiveRegex().IsMatch(command ?? string.Empty))
        {
            return new ApprovalPolicyResult(ApprovalRiskCategory.Destructive, $"destructive:{command}", false, null);
        }

        string effectiveCwd = cwd ?? workspaceRoot;
        PathAccessResult cwdResult = pathPolicy.Evaluate(effectiveCwd, workspaceRoot);
        if (!cwdResult.IsValid)
        {
            return new ApprovalPolicyResult(ApprovalRiskCategory.WorkspaceOutside, $"cwd:{cwdResult.NormalizedPath}", true, cwdResult.Reason);
        }

        if (protectedDirectoryPolicy.IsProtected(cwdResult.NormalizedPath))
        {
            return new ApprovalPolicyResult(ApprovalRiskCategory.WorkspaceOutside, $"cwd:{cwdResult.NormalizedPath}", true, "The path is an OS-protected directory.");
        }

        if (!cwdResult.IsWithinWorkspace)
        {
            return new ApprovalPolicyResult(ApprovalRiskCategory.WorkspaceOutside, $"cwd:{cwdResult.NormalizedPath}", true, cwdResult.Reason);
        }

        return new ApprovalPolicyResult(ApprovalRiskCategory.WorkspaceWrite, $"command:{command}", false, null);
    }

    public ApprovalPolicyResult EvaluateFile(string? path, string workspaceRoot)
    {
        string effectivePath = path ?? string.Empty;
        PathAccessResult result = pathPolicy.Evaluate(effectivePath, workspaceRoot);
        if (!result.IsValid)
        {
            return new ApprovalPolicyResult(ApprovalRiskCategory.WorkspaceOutside, $"file:{path}", true, result.Reason);
        }

        if (protectedDirectoryPolicy.IsProtected(result.NormalizedPath))
        {
            return new ApprovalPolicyResult(ApprovalRiskCategory.WorkspaceOutside, $"file:{result.NormalizedPath}", true, "The path is an OS-protected directory.");
        }

        return result.IsWithinWorkspace
            ? new ApprovalPolicyResult(ApprovalRiskCategory.WorkspaceWrite, $"file:{result.NormalizedPath}", false, null)
            : new ApprovalPolicyResult(ApprovalRiskCategory.WorkspaceOutside, $"file:{result.NormalizedPath}", false, result.Reason);
    }

    public ApprovalPolicyResult EvaluateThreadMutation(string? threadId, string? action)
    {
        if (string.IsNullOrWhiteSpace(threadId) || threadId.Length > 256
            || action is not ("archive" or "unarchive" or "delete" or "revert"))
        {
            return new ApprovalPolicyResult(ApprovalRiskCategory.Destructive, "thread-mutation", true, "Thread mutation identity is invalid.");
        }

        return new ApprovalPolicyResult(ApprovalRiskCategory.Destructive, $"thread:{action.ToLowerInvariant()}:{threadId}", false, null);
    }

    [GeneratedRegex(@"(?i)\b(rm\s+-rf|del\s+/[fsq]|remove-item\b.*-recurse|format\b|git\s+reset\s+--hard|git\s+clean\s+-[a-z]*f|drop\s+(database|table))\b")]
    private static partial Regex DestructiveRegex();

    [GeneratedRegex(@"(?i)\b(oauth|login|credential|token|client[_-]?secret|password|api[_-]?key|authorization)\b")]
    private static partial Regex CredentialRegex();

    [GeneratedRegex(@"(?i)(?:sk-[a-z0-9_-]{16,}|gh[pousr]_[a-z0-9]{20,}|authorization\s*:\s*(?:bearer|basic)\s+\S+)")]
    private static partial Regex SecretValueRegex();
}

public sealed record ApprovalGrant(
    string RiskKey,
    ApprovalScope Scope,
    string? ThreadId,
    string? TurnId,
    DateTimeOffset CreatedAt);

public sealed class ApprovalGrantStore
{
    private readonly List<ApprovalGrant> grants = [];
    private readonly Lock gate = new();
    private readonly TimeProvider timeProvider;

    public ApprovalGrantStore(TimeProvider? timeProvider = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
    }

    public void Add(ApprovalRequest request, ApprovalScope scope)
    {
        if (scope == ApprovalScope.Once)
        {
            return;
        }

        lock (gate)
        {
            grants.RemoveAll(item => item.RiskKey.Equals(request.RiskKey, StringComparison.OrdinalIgnoreCase)
                && item.Scope == scope
                && item.ThreadId == ScopeThreadId(request, scope)
                && item.TurnId == ScopeTurnId(request, scope));
            grants.Add(new ApprovalGrant(
                request.RiskKey,
                scope,
                ScopeThreadId(request, scope),
                ScopeTurnId(request, scope),
                timeProvider.GetUtcNow()));
        }
    }

    public bool IsApproved(ApprovalRequest request)
        => FindApproval(request) is not null;

    public ApprovalGrant? FindApproval(ApprovalRequest request)
    {
        lock (gate)
        {
            return grants.LastOrDefault(item =>
                item.RiskKey.Equals(request.RiskKey, StringComparison.OrdinalIgnoreCase)
                && item.Scope switch
                {
                    ApprovalScope.Session => true,
                    ApprovalScope.Thread => item.ThreadId == request.ThreadId,
                    ApprovalScope.Turn => item.ThreadId == request.ThreadId && item.TurnId == request.TurnId,
                    _ => false,
                });
        }
    }

    public void EndTurn(string? threadId, string? turnId)
    {
        lock (gate)
        {
            grants.RemoveAll(item => item.Scope == ApprovalScope.Turn
                && item.ThreadId == threadId
                && item.TurnId == turnId);
        }
    }

    public void EndThread(string? threadId)
    {
        lock (gate)
        {
            grants.RemoveAll(item => item.ThreadId == threadId
                && item.Scope is ApprovalScope.Thread or ApprovalScope.Turn);
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            grants.Clear();
        }
    }

    public IReadOnlyList<ApprovalGrant> Snapshot()
    {
        lock (gate)
        {
            return grants.ToArray();
        }
    }

    private static string? ScopeThreadId(ApprovalRequest request, ApprovalScope scope)
        => scope is ApprovalScope.Thread or ApprovalScope.Turn ? request.ThreadId : null;

    private static string? ScopeTurnId(ApprovalRequest request, ApprovalScope scope)
        => scope == ApprovalScope.Turn ? request.TurnId : null;
}
