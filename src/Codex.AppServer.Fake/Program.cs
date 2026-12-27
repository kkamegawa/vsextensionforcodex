using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

long nextThread = 1;
long nextTurn = 1;
var threads = new List<object>();
var threadReadStates = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
long nextReadStateRevision = 1;
// Turn completion updates read state from a background task, so every read-state access,
// revision allocation, comparison and mutation runs under this gate and returns detached snapshots.
var readStateGate = new Lock();
string scenario = Environment.GetEnvironmentVariable("CODEX_FAKE_SCENARIO") ?? string.Empty;
var attachedThreadParents = new Dictionary<string, string>(StringComparer.Ordinal);
var ephemeralThreads = new HashSet<string>(StringComparer.Ordinal);
string selectedWorkspaceAccountId = "fake-personal-workspace";
string defaultModelProviderId = IsScenario("Issue362Bedrock") ? "bedrock" : "fake";
bool workspaceLoginPending = false;
int workspaceSwitchCount = 0;
var savedAttachments = new List<Dictionary<string, object?>>();
var interactionResponses = new ConcurrentQueue<object>();
var interactionMethods = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
var clientMethods = new ConcurrentQueue<string>();
var providerRequests = new List<object>();
var goals = new Dictionary<string, Dictionary<string, object?>>(StringComparer.Ordinal);
var goalTurns = new Dictionary<string, string>(StringComparer.Ordinal);
var goalRequests = new List<object>();
int lazyMcpStartupAttempts = 0;
string lazyMcpRuntimeStatus = "notStarted";
long? lazyMcpStartupDurationMs = null;
var outputGate = new SemaphoreSlim(1, 1);
JsonElement? initializeParams = null;
bool signedIn = false;
bool experimentalApiEnabled = false;
string issue305WorkspaceName = "Fake diagnostics workspace";

while (await Console.In.ReadLineAsync().ConfigureAwait(false) is { } line)
{
    using JsonDocument document = JsonDocument.Parse(line);
    JsonElement root = document.RootElement;
    if (!root.TryGetProperty("method", out JsonElement methodElement))
    {
        if (root.TryGetProperty("id", out JsonElement responseId))
        {
            string responseKey = GetRequestKey(responseId);
            string? responseMethod = interactionMethods.TryRemove(responseKey, out string? recordedMethod) ? recordedMethod : null;
            interactionResponses.Enqueue(new
            {
                id = JsonSerializer.Deserialize<object>(responseId.GetRawText()),
                method = responseMethod,
                result = root.TryGetProperty("result", out JsonElement responseResult) ? JsonSerializer.Deserialize<object>(responseResult.GetRawText()) : null,
                error = root.TryGetProperty("error", out JsonElement responseError) ? JsonSerializer.Deserialize<object>(responseError.GetRawText()) : null,
            });
        }
        continue;
    }

    string method = methodElement.GetString() ?? string.Empty;
    clientMethods.Enqueue(method);
    if ((method is "model/list" or "modelProvider/list" or "modelProvider/default/set" or "config/value/write" or "thread/start" or "account/gatewayOAuth/read" or "account/gatewayOAuth/login")
        && root.TryGetProperty("params", out JsonElement providerParameters))
    {
        providerRequests.Add(new { method, parameters = providerParameters.Clone() });
    }
    if (method == "initialize" && root.TryGetProperty("params", out JsonElement initParams))
    {
        initializeParams = initParams.Clone();
        experimentalApiEnabled = initParams.TryGetProperty("capabilities", out JsonElement capabilities)
            && capabilities.ValueKind == JsonValueKind.Object
            && capabilities.TryGetProperty("experimentalApi", out JsonElement experimentalApi)
            && experimentalApi.ValueKind == JsonValueKind.True;
    }
    if (!root.TryGetProperty("id", out JsonElement id))
    {
        continue;
    }

    if (method is "modelProvider/default/set" or "config/value/write")
    {
        bool typedProviderMutation = method == "modelProvider/default/set";
        if (!root.TryGetProperty("params", out JsonElement providerMutationParameters)
            || providerMutationParameters.ValueKind != JsonValueKind.Object)
        {
            await WriteAsync(new
            {
                id = JsonSerializer.Deserialize<object>(id.GetRawText()),
                error = new { code = -32602, message = "Model provider mutation parameters are required." },
            }).ConfigureAwait(false);
            continue;
        }

        bool isModelProviderConfigWrite = !typedProviderMutation
            && GetOptionalString(providerMutationParameters, "keyPath") == "model_provider";
        if (!typedProviderMutation && !isModelProviderConfigWrite)
        {
            await WriteAsync(new
            {
                id = JsonSerializer.Deserialize<object>(id.GetRawText()),
                error = new { code = -32602, message = "The fake server only accepts the model_provider configuration key." },
            }).ConfigureAwait(false);
            continue;
        }

        if (typedProviderMutation || isModelProviderConfigWrite)
        {
            bool supportsTypedProviderMutation = IsScenario("Current01710");
            if (typedProviderMutation != supportsTypedProviderMutation)
            {
                await WriteAsync(new
                {
                    id = JsonSerializer.Deserialize<object>(id.GetRawText()),
                    error = new { code = -32601, message = "The model provider default method is unavailable for this CLI version." },
                }).ConfigureAwait(false);
                continue;
            }

            string? providerId = GetOptionalString(
                providerMutationParameters,
                typedProviderMutation ? "providerId" : "value");
            bool validMutation = (providerId is "fake" or "alternate")
                && (typedProviderMutation || GetOptionalString(providerMutationParameters, "mergeStrategy") == "replace");
            if (!validMutation)
            {
                await WriteAsync(new
                {
                    id = JsonSerializer.Deserialize<object>(id.GetRawText()),
                    error = new { code = -32602, message = "The model provider default mutation is invalid." },
                }).ConfigureAwait(false);
                continue;
            }
        }
    }

    bool isAttachedFork = method == "thread/fork"
        && root.GetProperty("params").TryGetProperty("attachToSource", out JsonElement attachToSource)
        && attachToSource.ValueKind == JsonValueKind.True;
    bool isAttachedThreadList = method == "thread/list"
        && root.GetProperty("params").TryGetProperty("attachedToThreadId", out JsonElement attachedToThreadId)
        && attachedToThreadId.ValueKind == JsonValueKind.String;
    if (((method is "thread/memory/read" or "thread/readState/update")
            || isAttachedFork
            || isAttachedThreadList
            || (method is "accountSession/list" or "accountSession/switch"))
        && !SupportsExperimentalApi())
    {
        await WriteAsync(new
        {
            id = JsonSerializer.Deserialize<object>(id.GetRawText()),
            error = new { code = -32601, message = "The requested experimental method or parameter is unavailable." },
        }).ConfigureAwait(false);
        continue;
    }

    if (method == "thread/readState/update")
    {
        JsonElement parameters = root.GetProperty("params");
        string threadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
        string expectedRevision = parameters.GetProperty("expectedRevision").GetString() ?? string.Empty;
        string operation = parameters.GetProperty("operation").GetProperty("type").GetString() ?? string.Empty;
        bool conflict;
        object updatedReadState;
        lock (readStateGate)
        {
            Dictionary<string, object?> readState = EnsureThreadReadState(threadId);
            conflict = IsScenario("ReadStateConflict")
                || !string.Equals(expectedRevision, (string?)readState["revision"], StringComparison.Ordinal);
            if (!conflict)
            {
                readState["firstUnread"] = operation == "read" ? null : new { type = "threadStart" };
            }

            readState["revision"] = NextReadStateRevision();
            updatedReadState = ReadThreadReadStateData(readState);
        }

        if (conflict)
        {
            await WriteAsync(new
            {
                id = JsonSerializer.Deserialize<object>(id.GetRawText()),
                error = new
                {
                    code = -32600,
                    message = "Read state changed; refresh and retry.",
                    data = new { reason = "readStateConflict", readState = updatedReadState },
                },
            }).ConfigureAwait(false);
            continue;
        }

        await WriteAsync(new { id = JsonSerializer.Deserialize<object>(id.GetRawText()), result = new { readState = updatedReadState } }).ConfigureAwait(false);
        await WriteAsync(new { method = "thread/readState/changed", @params = new { threadId, readState = updatedReadState } }).ConfigureAwait(false);
        continue;
    }

    if (method == "thread/fork"
        && root.GetProperty("params").TryGetProperty("attachToSource", out JsonElement requestedAttach)
        && requestedAttach.ValueKind == JsonValueKind.True
        && !CanAttachThread(root.GetProperty("params")))
    {
        await WriteAsync(new
        {
            id = JsonSerializer.Deserialize<object>(id.GetRawText()),
            error = new { code = -32602, message = "Linked forks require a loaded persistent source and cannot defer goal continuation." },
        }).ConfigureAwait(false);
        continue;
    }

    object result = method switch
    {
        "initialize" => new
        {
            userAgent = IsScenario("Unsupported01680")
                ? "codex-cli/0.168.0"
                : IsScenario("Unsupported01690")
                    ? "codex-cli/0.169.0"
                    : IsScenario("Unsupported01700Alpha")
                        ? "codex-cli/0.170.0-alpha.1"
                : IsScenario("Current01690")
                    ? "codex-cli/0.169.0"
                    : IsScenario("Current01700")
                        ? "codex-cli/0.170.0"
                        : IsScenario("Current01710")
                            ? "codex-cli/0.171.0"
                            : IsScenario("Current01740")
                                ? "codex-cli/0.174.0"
                                : "codex-cli/0.171.0",
            codexHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex"),
            platformFamily = OperatingSystem.IsWindows() ? "windows" : "unix",
            platformOs = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux",
        },
        "thread/start" => CreateThread(root.GetProperty("params")),
        "thread/resume" => ResumeThread(root.GetProperty("params")),
        "thread/fork" => ForkThread(root.GetProperty("params")),
        "thread/list" => ListThreads(root.GetProperty("params")),
        "thread/memory/read" => ReadThreadMemory(root.GetProperty("params")),
        "accountSession/list" => ListAccountSessions(),
        "accountSession/switch" => SwitchAccountSession(root.GetProperty("params")),
        "account/login/cancel" => CancelAccountSessionLogin(root.GetProperty("params")),
        "review/start" => new
        {
            reviewThreadId = root.GetProperty("params").GetProperty("threadId").GetString(),
            turn = new { id = $"fake-review-turn-{nextThread}" },
        },
        "account/usage/read" => CreateThreadUsage(root.GetProperty("params")),
        "thread/read" => ReadThread(root.GetProperty("params")),
        "thread/turns/list" => ListThreadTurns(root.GetProperty("params")),
        "thread/attachment/list" => ListAttachments(root.GetProperty("params")),
        "thread/attachment/add" => AddAttachment(root.GetProperty("params")),
        "thread/attachment/remove" => RemoveAttachment(root.GetProperty("params")),
        "thread/shellCommand" => new { },
        "windowsSandbox/readiness" => new { status = IsScenario("Issue155SandboxUnsupported") ? "updateRequired" : "notConfigured" },
        "windowsSandbox/setupStart" => new { started = !IsScenario("Issue155SandboxStartedFalse") },
        "model/list" when IsScenario("Issue362Bedrock") => CreateBedrockModelList(),
        "model/list" when !IsScenario("Issue244ProviderOnly")
            && root.TryGetProperty("params", out JsonElement modelListParameters)
            && GetOptionalString(modelListParameters, "modelProvider") == "alternate"
            => CreateAlternateProviderModelList(),
        "model/list" => IsScenario("Issue244ProviderOnly")
            ? CreateProviderOnlyModelList()
            : new
        {
            data = new object[]
            {
                new
                {
                    model = "gpt-5-codex",
                    displayName = "GPT-5 Codex",
                    isDefault = false,
                    hidden = false,
                    defaultReasoningEffort = "medium",
                    supportedReasoningEfforts = new[]
                    {
                        new { reasoningEffort = "low", description = "Faster responses with lighter reasoning." },
                        new { reasoningEffort = "medium", description = "Balanced reasoning for everyday work." },
                        new { reasoningEffort = "high", description = "Deeper reasoning for complex work." },
                    },
                    defaultServiceTier = "standard",
                    serviceTiers = new[]
                    {
                        new { id = "standard", name = "Standard", description = "Standard Codex service." },
                        new { id = "fast", name = "Fast", description = "Prioritize lower latency." },
                    },
                    inputModalities = new[] { "text", "image" },
                    availableAccessPrograms = new { cyber = new[] { "standard", "daybreakBlue" } },
                },
                new
                {
                    model = "gpt-5",
                    displayName = "GPT-5",
                    isDefault = false,
                    hidden = false,
                    defaultReasoningEffort = "medium",
                    supportedReasoningEfforts = new[]
                    {
                        new { reasoningEffort = "medium", description = "Balanced reasoning." },
                        new { reasoningEffort = "high", description = "Deeper reasoning." },
                    },
                    inputModalities = Array.Empty<string>(),
                },
                // Hidden catalog default: filtered from the picker server-side but surfaced via isDefault.
                new
                {
                    model = "gpt-5.1-codex-max",
                    displayName = "GPT-5.1 Codex Max",
                    isDefault = true,
                    hidden = true,
                    defaultReasoningEffort = "high",
                    supportedReasoningEfforts = new[]
                    {
                        new { reasoningEffort = "medium", description = "Balanced reasoning." },
                        new { reasoningEffort = "high", description = "Deeper reasoning." },
                        new { reasoningEffort = "xhigh", description = "Maximum reasoning depth." },
                    },
                    defaultServiceTier = "standard",
                    serviceTiers = new[]
                    {
                        new { id = "standard", name = "Standard", description = "Standard Codex service." },
                        new { id = "fast", name = "Fast", description = "Prioritize lower latency." },
                    },
                },
            },
            nextCursor = (string?)null,
        },
        "modelProvider/list" when IsScenario("Issue362Bedrock") => new
        {
            defaultProviderId = defaultModelProviderId,
            canChangeDefault = false,
            data = new object[]
            {
                new { id = "bedrock", name = "Amazon Bedrock", settings = new { type = "bedrock" } },
            },
        },
        "modelProvider/list" => new
        {
            defaultProviderId = defaultModelProviderId,
            canChangeDefault = true,
            data = new object[]
            {
                new { id = "fake", name = "Fake provider", baseUrl = "https://example.invalid/v1", settings = new { type = "openai" } },
                new { id = "alternate", name = "Alternate provider", baseUrl = "https://alternate.example.invalid/v1", settings = new { type = "custom" } },
            },
        },
        "modelProvider/default/set" => SetDefaultModelProvider(root.GetProperty("params")),
        "config/value/write" => SetDefaultModelProvider(root.GetProperty("params")),
        "fake/provider/state" => new { requests = providerRequests.ToArray(), defaultProviderId = defaultModelProviderId },
        "permissionProfile/list" => new
        {
            data = new[]
            {
                new { id = "review", description = "Review commands before workspace changes.", allowed = true },
                new { id = "managed", description = "Managed by organization policy.", allowed = false },
            },
            nextCursor = (string?)null,
        },
        "skills/list" => new
        {
            data = new object[]
            {
                new
                {
                    cwd = Environment.CurrentDirectory,
                    errors = new object[]
                    {
                        new { message = "SKILL.md front matter is not valid YAML.", path = RepoSkillPath("broken", "SKILL.md") },
                    },
                    skills = new object[]
                    {
                        new
                        {
                            name = "review-diff",
                            description = "Review the current diff for correctness and style issues.",
                            enabled = true,
                            path = RepoSkillPath("review-diff", "SKILL.md"),
                            scope = "repo",
                        },
                        new
                        {
                            name = "write-tests",
                            description = "Draft unit tests for the selected file.",
                            enabled = true,
                            path = RepoSkillPath("write-tests", "SKILL.md"),
                            scope = "repo",
                        },
                        new
                        {
                            name = "summarize-thread",
                            description = "Summarize the current conversation thread.",
                            enabled = true,
                            path = UserSkillPath("summarize-thread", "SKILL.md"),
                            scope = "user",
                        },
                        new
                        {
                            name = "legacy-formatter",
                            description = "Disabled by the user; kept for reference.",
                            enabled = false,
                            path = RepoSkillPath("legacy-formatter", "SKILL.md"),
                            scope = "repo",
                        },
                    },
                },
            },
        },
        "turn/start" => StartTurn(root),
        "turn/steer" => new { turnId = root.GetProperty("params").GetProperty("expectedTurnId").GetString() },
        "turn/interrupt" => new { },
        "thread/goal/get" => GetGoal(root.GetProperty("params")),
        "thread/goal/set" => SetGoal(root.GetProperty("params")),
        "thread/goal/clear" => ClearGoal(root.GetProperty("params")),
        "fake/goal/state" => new { methods = clientMethods.ToArray(), requests = goalRequests.ToArray(), activeTurns = goalTurns.Count },
        "fake/goal/continue" => new { started = IsGoalActive(root.GetProperty("params").GetProperty("threadId").GetString() ?? string.Empty) },
        "account/read" => ReadAccount(),
        "account/securitySetup/read" => IsScenario("Issue305Diagnostics")
            ? new
            {
                notice = new
                {
                    accountId = "fake-diagnostics-account",
                    userId = "fake-diagnostics-user",
                    title = "Review account security",
                    description = "The fake account has a security reminder.",
                    action = new { label = "Open security settings", url = "https://example.test/security" },
                },
            }
            : new { notice = (object?)null },
        "fake/diagnostics/refresh" when IsScenario("Issue305Diagnostics") => RefreshDiagnosticsAccount(),
        "fake/experimental/state" => FakeExperimentalState(),
        "account/gatewayOAuth/read" => CreateGatewayOAuthRead(root),
        "account/gatewayOAuth/login" => new { },
        "account/gatewayOAuth/cancel" => new { },
        "mcpServerStatus/list" when IsScenario("Issue362LazyMcp") => new
        {
            data = new object[]
            {
                new
                {
                    name = "docs",
                    serverInfo = new { name = "docs", title = "Documentation" },
                    runtimeStatus = lazyMcpRuntimeStatus,
                    durationMs = lazyMcpStartupDurationMs,
                    tools = new Dictionary<string, string> { ["search"] = "Search documentation." },
                },
            },
            nextCursor = (string?)null,
        },
        "mcpServerStatus/list" when scenario == "interaction" => new
        {
            data = new object[]
            {
                new
                {
                    name = "docs",
                    serverInfo = new { name = "docs" },
                    authStatus = "oAuth",
                    runtimeStatus = "authenticationRequired",
                },
            },
            nextCursor = (string?)null,
        },
        "fake/mcp/state" => new { startupAttempts = lazyMcpStartupAttempts },
        "mcpServer/oauth/login" when scenario == "interaction" => new { authorizationUrl = "https://example.com/mcp-auth?state=fake", loginId = "fake-login-1" },
        "fake/interactions/start" when scenario == "interaction" => new { started = true },
        "fake/interactions/state" when scenario == "interaction" => new { responses = interactionResponses.ToArray(), pendingResponses = interactionMethods.Count, methods = clientMethods.ToArray(), initializeParams },
        "account/login/start" => StartLogin(),
        "account/logout" => Logout(),
        "account/rateLimits/read" => CreateRateLimits(),
        _ => new { },
    };
    if (method == "mcpServer/oauth/login" && scenario == "interaction")
    {
        await WriteAsync(new { method = "mcpServer/oauthLogin/completed", @params = new { name = "docs", threadId = "fake-thread-1", success = true, loginId = "fake-login-1" } }).ConfigureAwait(false);
        await WriteAsync(new { method = "mcpServer/startupStatus/updated", @params = new { name = "docs", threadId = "fake-thread-1", status = "failed", failureReason = "reauthenticationRequired" } }).ConfigureAwait(false);
    }

    if (method == "account/gatewayOAuth/login" && scenario == "interaction")
    {
        await WriteAsync(new { method = "account/gatewayOAuth/changed", @params = new { providerId = "fake", status = "started", authUrl = "https://example.com/fake-oauth" } }).ConfigureAwait(false);
        await WriteAsync(new { method = "account/gatewayOAuth/changed", @params = new { providerId = "fake", status = "succeeded", authUrl = (string?)null } }).ConfigureAwait(false);
    }

    if (method == "windowsSandbox/setupStart" && IsScenario("Issue155SandboxCompletionBeforeAck"))
    {
        await WriteAsync(new { method = "windowsSandbox/setupCompleted", @params = new { mode = "unelevated", success = true, error = (string?)null } }).ConfigureAwait(false);
    }

    if (method == "accountSession/switch" && IsScenario("Issue243UnknownSwitch"))
    {
        continue;
    }

    await WriteAsync(new { id = JsonSerializer.Deserialize<object>(id.GetRawText()), result }).ConfigureAwait(false);
    if (method is "thread/goal/set" or "thread/goal/clear")
    {
        string goalThreadId = root.GetProperty("params").GetProperty("threadId").GetString() ?? string.Empty;
        await WriteAsync(method == "thread/goal/clear"
            ? new { method = "thread/goal/cleared", @params = (object)new { threadId = goalThreadId } }
            : new { method = "thread/goal/updated", @params = (object)new { threadId = goalThreadId, goal = goals[goalThreadId] } }).ConfigureAwait(false);
        if (IsGoalActive(goalThreadId) && IsScenario("Issue174GoalStop"))
        {
            await StartGoalTurnAsync(goalThreadId).ConfigureAwait(false);
        }
    }
    if (method == "fake/goal/continue"
        && JsonSerializer.SerializeToElement(result).GetProperty("started").GetBoolean())
    {
        await StartGoalTurnAsync(root.GetProperty("params").GetProperty("threadId").GetString() ?? string.Empty).ConfigureAwait(false);
    }
    if (method == "turn/interrupt" && IsScenario("Issue174GoalStop"))
    {
        JsonElement interrupt = root.GetProperty("params");
        string interruptThreadId = interrupt.GetProperty("threadId").GetString() ?? string.Empty;
        string interruptTurnId = interrupt.GetProperty("turnId").GetString() ?? string.Empty;
        goalRequests.Add(new { method, parameters = interrupt.Clone() });
        if (goalTurns.TryGetValue(interruptThreadId, out string? currentGoalTurn)
            && string.Equals(interruptTurnId, currentGoalTurn, StringComparison.Ordinal))
        {
            goalTurns.Remove(interruptThreadId);
            await WriteAsync(new { method = "turn/completed", @params = new { threadId = interruptThreadId, turn = new { id = interruptTurnId, status = "interrupted" } } }).ConfigureAwait(false);
            await WriteAsync(new { method = "thread/status/changed", @params = new { threadId = interruptThreadId, status = new { type = "idle" } } }).ConfigureAwait(false);
        }
    }
    if (method == "initialize" && IsScenario("Issue155SandboxStaleCompletion"))
    {
        await WriteAsync(new { method = "windowsSandbox/setupCompleted", @params = new { mode = "elevated", success = true, error = (string?)null } }).ConfigureAwait(false);
    }
    if (method is "thread/start" or "thread/resume")
    {
        string threadId = method == "thread/start"
            ? JsonSerializer.SerializeToElement(result).GetProperty("thread").GetProperty("id").GetString() ?? string.Empty
            : root.GetProperty("params").GetProperty("threadId").GetString() ?? string.Empty;
        await WriteAsync(new { method = "thread/status/changed", @params = new { threadId, status = new { type = "idle" } } }).ConfigureAwait(false);
    }

    if (method == "thread/shellCommand" && IsScenario("Issue155ShellEvents"))
    {
        await EmitShellEventsAsync(root.GetProperty("params")).ConfigureAwait(false);
    }

    if (method == "windowsSandbox/setupStart" && IsScenario("Issue155SandboxStartedFalse"))
    {
        await WriteAsync(new { method = "windowsSandbox/setupCompleted", @params = new { mode = "elevated", success = false, error = "setup rejected" } }).ConfigureAwait(false);
    }

    if (method == "fake/interactions/start" && scenario == "interaction")
    {
        _ = Task.Run(EmitInteractionScenarioAsync);
    }

    if (method == "fake/diagnostics/refresh" && IsScenario("Issue305Diagnostics"))
    {
        await WriteAsync(new
        {
            method = "account/updated",
            @params = new { reason = "workspaceRoutingReady", authMode = "chatgpt", planType = "plus" },
        }).ConfigureAwait(false);
    }
}

return;

bool IsScenario(string name)
    => scenario.Split([',', ';', '+'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Contains(name, StringComparer.Ordinal);

bool SupportsExperimentalApi()
    => experimentalApiEnabled;

bool SupportsReadState()
    => SupportsExperimentalApi();

string NextReadStateRevision()
    => $"fake-revision-{nextReadStateRevision++}";

object SetThreadUnread(string threadId, string turnId)
{
    lock (readStateGate)
    {
        Dictionary<string, object?> state = EnsureThreadReadState(threadId);
        state["revision"] = NextReadStateRevision();
        state["firstUnread"] = new { type = "turn", turnId };
        return ReadThreadReadStateData(state);
    }
}

// Callers must hold readStateGate.
Dictionary<string, object?> EnsureThreadReadState(string threadId)
{
    if (!threadReadStates.TryGetValue(threadId, out Dictionary<string, object?>? state))
    {
        state = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["revision"] = NextReadStateRevision(),
            ["firstUnread"] = new { type = "threadStart" },
        };
        threadReadStates[threadId] = state;
    }

    return state;
}

object SnapshotThreadReadState(string threadId)
{
    lock (readStateGate)
    {
        return ReadThreadReadStateData(EnsureThreadReadState(threadId));
    }
}

object ReadThreadReadStateData(Dictionary<string, object?> state)
    => IsScenario("ReadStateInvalid")
        ? new { revision = 42, firstUnread = state.GetValueOrDefault("firstUnread") }
        : new { revision = (string?)state.GetValueOrDefault("revision"), firstUnread = state.GetValueOrDefault("firstUnread") };

string GetThreadId(object candidate)
{
    JsonElement thread = JsonSerializer.SerializeToElement(candidate);
    return thread.GetProperty("id").GetString() ?? string.Empty;
}

object ForkThread(JsonElement parameters)
{
    string sourceThreadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
    bool attachToSource = parameters.TryGetProperty("attachToSource", out JsonElement attach)
        && attach.ValueKind == JsonValueKind.True;
    if (!attachToSource)
    {
        return ThreadResponse(
            new { id = $"fake-thread-{nextThread++}", preview = "Forked fake thread", cwd = Environment.CurrentDirectory });
    }

    string childThreadId = $"fake-thread-{nextThread++}";
    object child = new { id = childThreadId, preview = "Linked fake fork", cwd = Environment.CurrentDirectory };
    threads.Add(child);
    attachedThreadParents[childThreadId] = sourceThreadId;
    _ = SnapshotThreadReadState(childThreadId);
    return ThreadResponse(child);
}

object ReadThreadMemory(JsonElement parameters)
{
    _ = parameters.GetProperty("threadId").GetString();
    return new { summary = (string?)null };
}

object CreateThreadUsage(JsonElement parameters)
{
    string threadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
    long? nativeUsageUsdMicros = IsScenario("Issue244NativeUsd")
        ? 4_250_000L
        : IsScenario("Issue244ZeroUsd")
            ? 0L
            : null;
    if (IsScenario("Issue244MissingUsageValues"))
    {
        return new
        {
            summary = new { },
            threadUsage = new
            {
                threadId,
                groups = Array.Empty<object>(),
                estimatedUsageCreditsMicros = 0L,
                estimatedUsageUsdMicros = (long?)null,
            },
        };
    }

    return new
    {
        summary = new { },
        threadUsage = new
        {
            threadId,
            groups = Array.Empty<object>(),
            // Native-USD scenarios isolate the native amount; the default keeps a credit estimate.
            estimatedUsageCreditsMicros = IsScenario("Issue244NativeUsd") || IsScenario("Issue244ZeroUsd") || IsScenario("Issue244NullUsd")
                ? 0L
                : 1_500_000L,
            estimatedUsageUsdMicros = (long?)null,
            nativeUsageUsdMicros,
        },
    };
}

object CreateProviderOnlyModelList()
    => new
    {
        data = new object[]
        {
            new
            {
                model = "vertex-ai-gemini",
                displayName = "Vertex AI Gemini",
                description = "Model offered through the configured provider.",
                isDefault = true,
                hidden = false,
                defaultReasoningEffort = "medium",
                supportedReasoningEfforts = new[]
                {
                    new { reasoningEffort = "medium", description = "Balanced reasoning." },
                    new { reasoningEffort = "high", description = "Deeper reasoning." },
                },
                inputModalities = new[] { "text" },
            },
            new
            {
                model = "bedrock-claude",
                displayName = "Amazon Bedrock Claude",
                description = "Model offered through the configured provider.",
                isDefault = false,
                hidden = false,
                defaultReasoningEffort = "medium",
                supportedReasoningEfforts = new[]
                {
                    new { reasoningEffort = "medium", description = "Balanced reasoning." },
                    new { reasoningEffort = "high", description = "Deeper reasoning." },
                },
                inputModalities = new[] { "text" },
            },
        },
        nextCursor = (string?)null,
    };

object CreateBedrockModelList()
    => new
    {
        data = new object[]
        {
            new
            {
                model = "bedrock-claude",
                displayName = "Bedrock Claude",
                isDefault = true,
                hidden = false,
                defaultReasoningEffort = "medium",
                supportedReasoningEfforts = new[]
                {
                    new { reasoningEffort = "medium", description = "Balanced reasoning." },
                },
                inputModalities = new[] { "text" },
            },
        },
        nextCursor = (string?)null,
    };

object CreateAlternateProviderModelList()
    => new
    {
        data = new object[]
        {
            new
            {
                model = "alternate-only-model",
                displayName = "Alternate-only model",
                isDefault = true,
                hidden = false,
                defaultReasoningEffort = "medium",
                supportedReasoningEfforts = new[]
                {
                    new { reasoningEffort = "medium", description = "Balanced reasoning." },
                },
                inputModalities = new[] { "text" },
            },
        },
        nextCursor = (string?)null,
    };

bool CanAttachThread(JsonElement parameters)
{
    string sourceThreadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
    bool sourceExists = threads.Any(candidate => string.Equals(GetThreadId(candidate), sourceThreadId, StringComparison.Ordinal));
    bool deferGoalContinuation = parameters.TryGetProperty("deferGoalContinuation", out JsonElement defer)
        && defer.ValueKind == JsonValueKind.True;
    return sourceExists
        && !ephemeralThreads.Contains(sourceThreadId)
        && !deferGoalContinuation;
}

object ListAccountSessions()
{
    object[] workspaces =
    [
        new { accountId = "fake-personal-workspace", name = "Personal", imageUrl = (string?)null, kind = "personal" },
        new { accountId = "fake-team-workspace", name = "Team", imageUrl = (string?)null, kind = "workspace" },
    ];
    object[] sessions =
    [
        new
        {
            sessionId = "fake-account-session",
            isActive = true,
            lastUsedAt = 1_800_000_000_000L,
            userId = "fake-user",
            email = "same-user@example.test",
            displayName = "Fake User",
            selectedWorkspaceAccountId,
            workspaces,
        },
    ];
    return new { activeSessionId = "fake-account-session", sessions };
}

object SwitchAccountSession(JsonElement parameters)
{
    workspaceSwitchCount++;
    string sessionId = parameters.GetProperty("sessionId").GetString() ?? string.Empty;
    string accountId = parameters.GetProperty("accountId").GetString() ?? string.Empty;
    bool allowBrowserLogin = parameters.TryGetProperty("allowBrowserLogin", out JsonElement allowLogin)
        && allowLogin.ValueKind == JsonValueKind.True;
    if (!string.Equals(sessionId, "fake-account-session", StringComparison.Ordinal)
        || accountId is not ("fake-personal-workspace" or "fake-team-workspace"))
    {
        return new { error = new { code = -32602, message = "The requested fake workspace is unavailable." } };
    }

    if (IsScenario("Issue243SsoSwitch") && accountId == "fake-team-workspace" && allowBrowserLogin)
    {
        workspaceLoginPending = true;
        return new { login_id = "fake-workspace-login", auth_url = "https://example.test/workspace-login" };
    }

    selectedWorkspaceAccountId = accountId;
    return ListAccountSessions();
}

object CancelAccountSessionLogin(JsonElement parameters)
{
    string loginId = parameters.GetProperty("loginId").GetString() ?? string.Empty;
    bool canceled = workspaceLoginPending && string.Equals(loginId, "fake-workspace-login", StringComparison.Ordinal);
    workspaceLoginPending = false;
    return new { status = canceled ? "canceled" : "notFound" };
}

object ReadAccount()
{
    if (IsScenario("Issue305Diagnostics"))
    {
        return new
        {
            account = new { type = "chatgpt", email = "diagnostics@example.test", planType = "plus", workspaceName = issue305WorkspaceName },
            userId = "fake-diagnostics-user",
            workspaceRouting = new { chatgptAccountId = "fake-diagnostics-account" },
            requiresOpenaiAuth = true,
        };
    }

    return new
    {
        account = signedIn || IsScenario("Issue243WorkspaceSwitch") || IsScenario("Issue243SsoSwitch") || IsScenario("Issue243UnknownSwitch")
            ? new { type = "chatgpt", planType = "plus" }
            : null,
        requiresOpenaiAuth = true,
    };
}

object RefreshDiagnosticsAccount()
{
    issue305WorkspaceName = "Fake diagnostics workspace after routing";
    return new { refreshed = true };
}

object FakeExperimentalState()
    => new { methods = clientMethods.ToArray(), workspaceSwitchCount, selectedWorkspaceAccountId };

object ListThreads(JsonElement parameters)
{
    string? attachedToThreadId = parameters.TryGetProperty("attachedToThreadId", out JsonElement attachedId)
        ? attachedId.GetString()
        : null;
    object[] listedThreads = attachedToThreadId is null
        ? threads.Where(candidate => !attachedThreadParents.ContainsKey(GetThreadId(candidate))).ToArray()
        : threads.Where(candidate => attachedThreadParents.TryGetValue(GetThreadId(candidate), out string? parentId)
                && string.Equals(parentId, attachedToThreadId, StringComparison.Ordinal))
            .ToArray();

    if (!SupportsReadState())
    {
        return new { data = listedThreads, nextCursor = (string?)null };
    }

    if (IsScenario("ReadStateUnavailable"))
    {
        return new { data = listedThreads, nextCursor = (string?)null, readStates = (object?)null };
    }

    var readStates = new Dictionary<string, object>(StringComparer.Ordinal);
    for (int index = 0; index < listedThreads.Length; index++)
    {
        JsonElement thread = JsonSerializer.SerializeToElement(listedThreads[index]);
        string threadId = thread.GetProperty("id").GetString() ?? string.Empty;
        if (IsScenario("ReadStateNotApplicable") && index == 0)
        {
            continue;
        }

        readStates[threadId] = SnapshotThreadReadState(threadId);
    }

    return new { data = listedThreads, nextCursor = (string?)null, readStates };
}

object ReadThread(JsonElement parameters)
{
    string threadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
    JsonElement matchingThread = default;
    foreach (object candidate in threads)
    {
        JsonElement parsed = JsonSerializer.SerializeToElement(candidate);
        if (string.Equals(parsed.GetProperty("id").GetString(), threadId, StringComparison.Ordinal))
        {
            matchingThread = parsed;
            break;
        }
    }

    object thread = matchingThread.ValueKind != JsonValueKind.Undefined
        ? JsonSerializer.Deserialize<object>(matchingThread.GetRawText()) ?? new { id = threadId }
        : new { id = threadId, preview = "Read fake thread", cwd = Environment.CurrentDirectory };
    if (!SupportsReadState())
    {
        return new { thread };
    }

    object? readState = IsScenario("ReadStateUnavailable")
        ? null
        : SnapshotThreadReadState(threadId);
    return new { thread, readState };
}

object ListThreadTurns(JsonElement parameters)
{
    _ = parameters.GetProperty("threadId").GetString();
    if (IsScenario("Issue359SpendLimits"))
    {
        return new
        {
            data = new object[]
            {
                new { id = "fake-turn-1", status = "failed", error = new { codexErrorInfo = "apiKeySpendLimitExceeded" } },
                new { id = "fake-turn-2", status = "failed", error = new { codexErrorInfo = "projectSpendLimitExceeded" } },
                new { id = "fake-turn-3", status = "failed", error = new { codexErrorInfo = "organizationSpendLimitExceeded" } },
                new { id = "fake-turn-4", status = "failed", error = new { codexErrorInfo = "sessionBudgetExceeded" } },
                new { id = "fake-turn-5", status = "completed" },
            },
            nextCursor = (string?)null,
        };
    }

    if (IsScenario("Issue305Diagnostics"))
    {
        return new
        {
            data = new object[]
            {
                new { id = "too-many-denials-replay", status = "failed", error = new { codexErrorInfo = "tooManyDenials", message = "too_many_denials Authorization: Bearer fake-diagnostics-secret" } },
            },
            nextCursor = (string?)null,
        };
    }

    if (!IsScenario("Issue292"))
    {
        return new { data = Array.Empty<object>(), nextCursor = (string?)null };
    }

    return new
    {
        data = new object[]
        {
            new { id = "rolled-back-turn", status = "rolledBack" },
            new { id = "budget-turn", status = "failed", error = new { codexErrorInfo = "sessionBudgetExceeded" } },
            new { id = "inference-hook-turn", status = "failed", error = new { codexErrorInfo = new { inferenceHookDenied = new { } } } },
        },
        nextCursor = (string?)null,
    };
}

object ResumeThread(JsonElement parameters)
{
    string threadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
    _ = SnapshotThreadReadState(threadId);
    return ThreadResponse(new { id = threadId, preview = "Resumed fake thread" });
}

bool IsGoalActive(string threadId)
    => goals.TryGetValue(threadId, out Dictionary<string, object?>? goal)
        && Equals(goal["status"], "active");

object GetGoal(JsonElement parameters)
    => new { goal = goals.GetValueOrDefault(parameters.GetProperty("threadId").GetString() ?? string.Empty) };

object SetGoal(JsonElement parameters)
{
    string threadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
    goalRequests.Add(new { method = "thread/goal/set", parameters = parameters.Clone() });
    if (!goals.TryGetValue(threadId, out Dictionary<string, object?>? goal))
    {
        goal = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["threadId"] = threadId,
            ["objective"] = GetOptionalString(parameters, "objective") ?? "Fake goal",
            ["status"] = "active",
            ["tokenBudget"] = 20_000L,
            ["tokensUsed"] = 123L,
            ["timeUsedSeconds"] = 4L,
            ["createdAt"] = 1_800_000_000_000L,
            ["updatedAt"] = 1_800_000_000_001L,
        };
        goals.Add(threadId, goal);
    }
    if (GetOptionalString(parameters, "objective") is { } objective)
    {
        goal["objective"] = objective;
    }
    if (GetOptionalString(parameters, "status") is { } goalStatus)
    {
        goal["status"] = goalStatus;
    }
    if (parameters.TryGetProperty("tokenBudget", out JsonElement budget) && budget.ValueKind == JsonValueKind.Number)
    {
        goal["tokenBudget"] = budget.GetInt64();
    }
    return new { goal };
}

object ClearGoal(JsonElement parameters)
    => new { cleared = goals.Remove(parameters.GetProperty("threadId").GetString() ?? string.Empty) };

async Task StartGoalTurnAsync(string threadId)
{
    if (goalTurns.ContainsKey(threadId))
    {
        return;
    }
    string turnId = $"fake-goal-turn-{nextTurn++}";
    goalTurns.Add(threadId, turnId);
    await WriteAsync(new { method = "turn/started", @params = new { threadId, turn = new { id = turnId, status = "inProgress", items = Array.Empty<object>() } } }).ConfigureAwait(false);
    await WriteAsync(new { method = "thread/status/changed", @params = new { threadId, status = new { type = "active", activeFlags = Array.Empty<string>() } } }).ConfigureAwait(false);
}

object AddAttachment(JsonElement parameters)
{
    string threadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
    EnsureExistingAttachmentFixture(threadId);
    string attachmentType = parameters.GetProperty("attachmentType").GetString() ?? string.Empty;
    string identityKey = parameters.GetProperty("identityKey").GetString() ?? string.Empty;
    Dictionary<string, object?>? existing = savedAttachments.FirstOrDefault(attachment =>
        Equals(attachment["threadId"], threadId)
        && Equals(attachment["attachmentType"], attachmentType)
        && Equals(attachment["identityKey"], identityKey));
    if (existing is not null)
    {
        return new { attachment = ToWireAttachment(existing), outcome = "existing" };
    }

    var created = new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["threadId"] = threadId,
        ["id"] = $"fake-attachment-{savedAttachments.Count + 1}",
        ["attachmentType"] = attachmentType,
        ["identityKey"] = identityKey,
        ["payload"] = parameters.GetProperty("payload").Clone(),
        ["createdAt"] = 1_800_000_000_000L + savedAttachments.Count,
    };
    savedAttachments.Add(created);
    return new { attachment = ToWireAttachment(created), outcome = "created" };
}

object RemoveAttachment(JsonElement parameters)
{
    string threadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
    string attachmentType = parameters.GetProperty("attachmentType").GetString() ?? string.Empty;
    string identityKey = parameters.GetProperty("identityKey").GetString() ?? string.Empty;
    savedAttachments.RemoveAll(attachment =>
        Equals(attachment["threadId"], threadId)
        && Equals(attachment["attachmentType"], attachmentType)
        && Equals(attachment["identityKey"], identityKey));
    return new { };
}

object ListAttachments(JsonElement parameters)
{
    string threadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
    EnsureExistingAttachmentFixture(threadId);
    return new
    {
        data = savedAttachments
            .Where(attachment => Equals(attachment["threadId"], threadId))
            .Select(ToWireAttachment)
            .ToArray(),
        nextCursor = (string?)null,
    };
}

void EnsureExistingAttachmentFixture(string threadId)
{
    if (!IsScenario("Issue155AttachmentExisting") || savedAttachments.Any(attachment => Equals(attachment["threadId"], threadId)))
    {
        return;
    }

    savedAttachments.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["threadId"] = threadId,
        ["id"] = "fake-attachment-existing",
        ["attachmentType"] = "relaycodex.file.v1",
        ["identityKey"] = CreateAttachmentIdentityKey(OperatingSystem.IsWindows() ? @"C:\workspace\notes.txt" : "/workspace/notes.txt"),
        ["payload"] = JsonSerializer.SerializeToElement(new
        {
            version = 1,
            serverPath = OperatingSystem.IsWindows() ? @"C:\workspace\notes.txt" : "/workspace/notes.txt",
            mimeType = "text/plain",
            displayName = "notes.txt",
        }),
        ["createdAt"] = 1_800_000_000_000L,
    });
    savedAttachments.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["threadId"] = threadId,
        ["id"] = "fake-attachment-unknown",
        ["attachmentType"] = "future.attachment.v9",
        ["identityKey"] = "opaque:v9:fixture",
        ["payload"] = JsonSerializer.SerializeToElement(new { version = 9, label = "read-only unknown type" }),
        ["createdAt"] = 1_800_000_000_001L,
    });
    savedAttachments.Add(new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["threadId"] = threadId,
        ["id"] = "fake-attachment-malformed",
        ["attachmentType"] = "relaycodex.file.v1",
        ["identityKey"] = CreateAttachmentIdentityKey(OperatingSystem.IsWindows() ? @"C:\workspace\other.txt" : "/workspace/other.txt"),
        ["payload"] = JsonSerializer.SerializeToElement(new
        {
            version = 1,
            serverPath = OperatingSystem.IsWindows() ? @"C:\workspace\bad?.txt" : "relative/path.txt",
            mimeType = "text/plain",
            displayName = "bad.txt",
        }),
        ["createdAt"] = 1_800_000_000_002L,
    });
}

static string CreateAttachmentIdentityKey(string serverPath)
{
    string identityValue = OperatingSystem.IsWindows() ? serverPath.ToUpperInvariant() : serverPath;
    byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(identityValue));
    return "sha256:v1:" + Convert.ToHexString(digest).ToLowerInvariant();
}

static object ToWireAttachment(Dictionary<string, object?> attachment)
    => new
    {
        id = attachment["id"],
        attachmentType = attachment["attachmentType"],
        identityKey = attachment["identityKey"],
        payload = attachment["payload"],
        createdAt = attachment["createdAt"],
    };

async Task EmitShellEventsAsync(JsonElement parameters)
{
    string threadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
    const string turnId = "fake-shell-event-turn-7";
    const string itemId = "fake-shell-command-item-3";
    await WriteAsync(new { method = "turn/started", @params = new { threadId, turnId, turn = new { id = turnId } } }).ConfigureAwait(false);
    await WriteAsync(new { method = "item/commandExecution/outputDelta", @params = new { threadId, turnId, itemId, delta = "fake shell output\n" } }).ConfigureAwait(false);
    await WriteAsync(new { method = "turn/completed", @params = new { threadId, turnId, turn = new { id = turnId, status = "completed" } } }).ConfigureAwait(false);
}

object CreateThread(JsonElement parameters)
{
    string threadId = $"fake-thread-{nextThread++}";
    string providerId = GetOptionalString(parameters, "modelProvider") ?? defaultModelProviderId;
    string providerName = providerId switch
    {
        "alternate" => "Alternate provider",
        "bedrock" => "Amazon Bedrock",
        _ => "Fake provider",
    };
    object thread = new { id = threadId, preview = "Fake conversation", cwd = Environment.CurrentDirectory, modelProvider = new { id = providerId, name = providerName } };
    if (parameters.TryGetProperty("ephemeral", out JsonElement ephemeral) && ephemeral.ValueKind == JsonValueKind.True)
    {
        ephemeralThreads.Add(threadId);
    }
    threads.Add(thread);
    _ = SnapshotThreadReadState(threadId);
    return ThreadResponse(thread);
}

object SetDefaultModelProvider(JsonElement parameters)
{
    string? requestedProvider = GetOptionalString(parameters, "providerId") ?? GetOptionalString(parameters, "value");
    if (requestedProvider is "fake" or "alternate")
    {
        defaultModelProviderId = requestedProvider;
    }

    return new { };
}

object CreateGatewayOAuthRead(JsonElement request)
{
    JsonElement parameters = request.TryGetProperty("params", out JsonElement value) ? value : default;
    string? requestedProviderId = GetOptionalString(parameters, "modelProvider");
    string providerId = requestedProviderId ?? defaultModelProviderId;
    return new
    {
        providerId,
        providerName = providerId switch
        {
            "alternate" => "Alternate provider",
            "bedrock" => "Amazon Bedrock",
            _ => "Fake provider",
        },
        required = scenario == "interaction",
        status = scenario == "interaction" ? "notReady" : null,
    };
}

// Platform-native absolute paths (not hardcoded POSIX strings) so manual verification on
// Windows exercises the same path shapes CodexSessionService.NormalizeSkillPath sees from a
// real codex app-server, instead of masking Windows-specific path-handling issues.
static string RepoSkillPath(params ReadOnlySpan<string> segments)
    => CombineSkillPath(Environment.CurrentDirectory, segments);

static string UserSkillPath(params ReadOnlySpan<string> segments)
    => CombineSkillPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), segments);

static string CombineSkillPath(string root, ReadOnlySpan<string> segments)
{
    string path = Path.Combine(root, ".codex", "skills");
    foreach (string segment in segments)
    {
        path = Path.Combine(path, segment);
    }

    return path;
}

// activePermissionProfile exists only on the experimental surface, as on a real app-server.
object ThreadResponse(object thread) => new
{
    thread,
    activePermissionProfile = experimentalApiEnabled
        ? IsScenario("Issue292") ? new { id = "read-only" } : new { id = ":workspace" }
        : null,
    approvalPolicy = "on-request",
    approvalsReviewer = "user",
    sandbox = new { type = "workspaceWrite" },
    effort = "medium",
    serviceTier = "standard",
};

object StartTurn(JsonElement request)
{
    JsonElement parameters = request.GetProperty("params");
    string threadId = parameters.GetProperty("threadId").GetString() ?? string.Empty;
    string? model = GetOptionalString(parameters, "model");
    string? approvalPolicy = GetOptionalString(parameters, "approvalPolicy");
    string? approvalsReviewer = GetOptionalString(parameters, "approvalsReviewer");
    string? permissions = GetOptionalString(parameters, "permissions");
    string? effort = GetOptionalString(parameters, "effort");
    string? serviceTier = GetOptionalString(parameters, "serviceTier");
    string? sandboxMode = parameters.TryGetProperty("sandboxPolicy", out JsonElement sandbox)
        ? GetOptionalString(sandbox, "type")
        : null;
    string turnId = $"fake-turn-{nextTurn++}";
    string? rootTurnId = IsScenario("Issue252RootTurnId") ? $"fake-root-turn-{nextTurn++}" : null;
    string eventTurnId = rootTurnId ?? turnId;
    object startedTurn = rootTurnId is null
        ? new { id = turnId }
        : new { id = turnId, rootTurnId };
    object completedTurn = rootTurnId is null
        ? new { id = turnId, status = "completed" }
        : new { id = rootTurnId, status = "completed" };
    object responseTurn = rootTurnId is null
        ? new { id = turnId, status = "inProgress" }
        : new { id = turnId, rootTurnId, status = "inProgress" };
    Console.Error.WriteLine($"fake turn/start model={Sanitize(model) ?? "(default)"} approvalPolicy={Sanitize(approvalPolicy) ?? "(default)"} approvalsReviewer={Sanitize(approvalsReviewer) ?? "(default)"} sandbox={Sanitize(sandboxMode) ?? "(default)"} permissions={Sanitize(permissions) ?? "(default)"} effort={Sanitize(effort) ?? "(default)"} serviceTier={Sanitize(serviceTier) ?? "(default)"}");
    _ = Task.Run(async () =>
    {
        await Task.Delay(25).ConfigureAwait(false);
        await WriteAsync(new { method = "turn/started", @params = new { threadId, turnId = eventTurnId, turn = startedTurn } }).ConfigureAwait(false);
        if (IsScenario("Issue362LazyMcp") && Interlocked.Increment(ref lazyMcpStartupAttempts) == 1)
        {
            lazyMcpRuntimeStatus = "connected";
            lazyMcpStartupDurationMs = 425L;
            await WriteAsync(new
            {
                method = "mcpServer/startupStatus/updated",
                @params = new { name = "docs", threadId, status = "ready", durationMs = 425L },
            }).ConfigureAwait(false);
        }

        await WriteAsync(new
        {
            method = "thread/settings/updated",
            @params = new
            {
                threadId,
                threadSettings = new
                {
                    activePermissionProfile = permissions is null
                        ? IsScenario("Issue292") ? new { id = "read-only" } : null
                        : new { id = permissions },
                    approvalPolicy = approvalPolicy ?? "on-request",
                    approvalsReviewer = approvalsReviewer ?? "user",
                    sandboxPolicy = new { type = sandboxMode ?? "workspaceWrite" },
                    effort = effort ?? "medium",
                    serviceTier = serviceTier ?? "standard",
                },
            },
        }).ConfigureAwait(false);
        if (IsScenario("Issue292"))
        {
            await WriteAsync(new
            {
                method = "error",
                @params = new
                {
                    threadId,
                    turnId = eventTurnId,
                    error = new { codexErrorInfo = "sessionBudgetExceeded", message = "budget_reached" },
                },
            }).ConfigureAwait(false);
            await WriteAsync(new
            {
                method = "turn/completed",
                @params = new
                {
                    threadId,
                    turnId = eventTurnId,
                    turn = new
                    {
                        id = eventTurnId,
                        status = "failed",
                        error = new { codexErrorInfo = new { inferenceHookDenied = new { } }, message = "inference_hook_denied" },
                    },
                },
            }).ConfigureAwait(false);
            return;
        }

        if (IsScenario("Issue359SpendLimits"))
        {
            string? errorCode = turnId switch
            {
                "fake-turn-1" => "apiKeySpendLimitExceeded",
                "fake-turn-2" => "projectSpendLimitExceeded",
                "fake-turn-3" => "organizationSpendLimitExceeded",
                "fake-turn-4" => "sessionBudgetExceeded",
                "fake-turn-5" => "rateLimitExceeded",
                _ => null,
            };
            if (errorCode is not null)
            {
                bool willRetry = errorCode == "rateLimitExceeded";
                await WriteAsync(new
                {
                    method = "error",
                    @params = new
                    {
                        threadId,
                        turnId = eventTurnId,
                        error = new
                        {
                            codexErrorInfo = errorCode,
                            message = errorCode == "apiKeySpendLimitExceeded"
                                ? "api_key_limit Authorization: Bearer fake-spend-secret"
                                : errorCode,
                        },
                        willRetry,
                    },
                }).ConfigureAwait(false);
                await Task.Delay(20).ConfigureAwait(false);
                if (willRetry)
                {
                    await WriteAsync(new
                    {
                        method = "turn/completed",
                        @params = new { threadId, turnId = eventTurnId, turn = new { id = eventTurnId, status = "completed" } },
                    }).ConfigureAwait(false);
                }
                else
                {
                    await WriteAsync(new
                    {
                        method = "turn/completed",
                        @params = new
                        {
                            threadId,
                            turnId = eventTurnId,
                            turn = new { id = eventTurnId, status = "failed", error = new { codexErrorInfo = errorCode } },
                        },
                    }).ConfigureAwait(false);
                }
            }

            return;
        }

        if (IsScenario("Issue305Diagnostics"))
        {
            await WriteAsync(new
            {
                method = "error",
                @params = new
                {
                    threadId,
                    turnId = eventTurnId,
                    error = new { codexErrorInfo = "tooManyDenials", message = "too_many_denials Authorization: Bearer fake-diagnostics-secret" },
                },
            }).ConfigureAwait(false);
            await WriteAsync(new
            {
                method = "item/completed",
                @params = new
                {
                    threadId,
                    turnId = eventTurnId,
                    contentTokenCount = 37,
                    item = new { type = "agentMessage", id = "fake-diagnostics-answer", text = "Diagnostics fixture response." },
                },
            }).ConfigureAwait(false);
            await WriteAsync(new
            {
                method = "turn/completed",
                @params = new
                {
                    threadId,
                    turnId = eventTurnId,
                    turn = new
                    {
                        id = eventTurnId,
                        status = "failed",
                        error = new { codexErrorInfo = "bioPolicy", message = "biometric policy denied the request" },
                    },
                },
            }).ConfigureAwait(false);
            return;
        }

        if (IsScenario("Issue155PlanDeltaFinal"))
        {
            await EmitIssue155PlanAsync(threadId, eventTurnId, includeDelta: true).ConfigureAwait(false);
        }
        else if (IsScenario("Issue155PlanWithoutDelta"))
        {
            await EmitIssue155PlanAsync(threadId, eventTurnId, includeDelta: false).ConfigureAwait(false);
        }

        if (IsScenario("Issue155NoticeBurst"))
        {
            await EmitIssue155NoticeBurstAsync(threadId, eventTurnId).ConfigureAwait(false);
        }

        if (IsScenario("Issue155MixedArtifacts"))
        {
            await EmitIssue155MixedArtifactsAsync(threadId, eventTurnId).ConfigureAwait(false);
        }

        await WriteAsync(new { method = "item/agentMessage/delta", @params = new { threadId, turnId = eventTurnId, itemId = "agent-1", delta = "Hello from the fake app-server." } }).ConfigureAwait(false);
        if (SupportsReadState())
        {
            object readState = SetThreadUnread(threadId, eventTurnId);
            await WriteAsync(new { method = "thread/readState/changed", @params = new { threadId, readState } }).ConfigureAwait(false);
        }

        await WriteAsync(new { method = "turn/completed", @params = new { threadId, turnId = eventTurnId, turn = completedTurn } }).ConfigureAwait(false);
    });
    return new { turn = responseTurn };
}

async Task EmitIssue155PlanAsync(string threadId, string turnId, bool includeDelta)
{
    await WriteAsync(new
    {
        method = "turn/plan/updated",
        @params = new
        {
            threadId,
            turnId,
            explanation = "A structured plan snapshot remains separate from its text rendering.",
            plan = new[]
            {
                new { step = "Inspect the request", status = "completed" },
                new { step = "Apply the change", status = "inProgress" },
            },
        },
    }).ConfigureAwait(false);

    if (includeDelta)
    {
        await WriteAsync(new { method = "item/plan/delta", @params = new { threadId, turnId, itemId = "fake-plan-item-9", delta = "Provisional plan text " } }).ConfigureAwait(false);
        await WriteAsync(new { method = "item/plan/delta", @params = new { threadId, turnId, itemId = "fake-plan-item-9", delta = "does not define the final plan." } }).ConfigureAwait(false);
    }

    await WriteAsync(new
    {
        method = "item/completed",
        @params = new
        {
            threadId,
            turnId,
            completedAtMs = 1_800_000_000_100L,
            item = new { type = "plan", id = "fake-plan-item-9", text = "Authoritative final plan text." },
        },
    }).ConfigureAwait(false);

    if (includeDelta)
    {
        await WriteAsync(new { method = "item/plan/delta", @params = new { threadId, turnId, itemId = "fake-plan-item-9", delta = " late text that must be ignored" } }).ConfigureAwait(false);
    }
}

async Task EmitIssue155NoticeBurstAsync(string threadId, string turnId)
{
    await WriteAsync(new { method = "thread/status/changed", @params = new { threadId, status = new { type = "active", activeFlags = FakeFixtureData.WaitingOnApproval } } }).ConfigureAwait(false);
    await WriteAsync(new { method = "thread/status/changed", @params = new { threadId, status = new { type = "idle" } } }).ConfigureAwait(false);
    await WriteAsync(new { method = "configWarning", @params = new { summary = "Fake configuration warning", details = "Fixture detail", path = "<workspace>/.codex/config.toml" } }).ConfigureAwait(false);
    await WriteAsync(new { method = "model/rerouted", @params = new { threadId, turnId, fromModel = "gpt-5-codex", toModel = "gpt-5", reason = "Fixture reroute" } }).ConfigureAwait(false);
    await WriteAsync(new { method = "model/verification", @params = new { threadId, turnId, verifications = Array.Empty<object>() } }).ConfigureAwait(false);
    await WriteAsync(new { method = "item/mcpToolCall/progress", @params = new { threadId, turnId, itemId = "fake-mcp-item-5", message = "Fixture MCP progress" } }).ConfigureAwait(false);
}

async Task EmitIssue155MixedArtifactsAsync(string threadId, string turnId)
{
    await WriteAsync(new
    {
        method = "item/completed",
        @params = new
        {
            threadId,
            turnId,
            completedAtMs = 1_800_000_000_200L,
            item = new
            {
                type = "mcpToolCall",
                id = "fake-mcp-artifact-1",
                server = "docs",
                tool = "fetch",
                status = "completed",
                arguments = new { query = "fixture" },
                result = new
                {
                    content = new object[]
                    {
                        new { type = "text", text = "Readable MCP text." },
                        new { type = "image", data = "iVBORw0KGgo=", mimeType = "image/png" },
                    },
                },
            },
        },
    }).ConfigureAwait(false);
    await WriteAsync(new
    {
        method = "item/completed",
        @params = new { threadId, turnId, completedAtMs = 1_800_000_000_201L, item = new { type = "imageView", id = "fake-image-view-2", path = "<workspace>/image.png" } },
    }).ConfigureAwait(false);
    await WriteAsync(new
    {
        method = "item/completed",
        @params = new { threadId, turnId, completedAtMs = 1_800_000_000_202L, item = new { type = "imageGeneration", id = "fake-image-generation-3", status = "completed", result = "generated image" } },
    }).ConfigureAwait(false);
    await WriteAsync(new
    {
        method = "item/completed",
        @params = new
        {
            threadId,
            turnId,
            completedAtMs = 1_800_000_000_203L,
            item = new
            {
                type = "fileChange",
                id = "fake-file-change-4",
                status = "completed",
                changes = FakeFixtureData.FileChanges,
            },
        },
    }).ConfigureAwait(false);
}

object StartLogin()
{
    string loginId = $"fake-login-{Guid.NewGuid():N}";
    _ = Task.Run(async () =>
    {
        await Task.Delay(100).ConfigureAwait(false);
        signedIn = true;
        await WriteAsync(new { method = "account/login/completed", @params = new { loginId, success = true } }).ConfigureAwait(false);
        await WriteAsync(new { method = "account/updated", @params = new { authMode = "chatgpt", planType = "plus" } }).ConfigureAwait(false);
        await WriteAsync(new { method = "account/rateLimits/updated", @params = CreateRateLimits() }).ConfigureAwait(false);
    });
    return new { type = "chatgpt", loginId, authUrl = "https://example.com/codex-login" };
}

object Logout()
{
    signedIn = false;
    return new { };
}

static object CreateRateLimits() => new
{
    rateLimits = new
    {
        limitId = "codex",
        primary = new { usedPercent = 20, resetsAt = 1_800_000_000L, windowDurationMins = 300L },
        secondary = new { usedPercent = 50, resetsAt = 1_800_000_000L, windowDurationMins = 10_080L },
        credits = new { hasCredits = true, unlimited = false, balance = "10" },
    },
};

static string? GetOptionalString(JsonElement element, string name)
    => element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out JsonElement property)
        && property.ValueKind == JsonValueKind.String
            ? property.GetString()
            : null;

static string? Sanitize(string? value)
{
    if (string.IsNullOrEmpty(value))
    {
        return value;
    }

    return new string(value.Where(character => !char.IsControl(character)).Take(128).ToArray());
}

async Task WriteAsync(object value)
{
    await outputGate.WaitAsync().ConfigureAwait(false);
    try
    {
        await Console.Out.WriteLineAsync(JsonSerializer.Serialize(value)).ConfigureAwait(false);
    }
    finally
    {
        outputGate.Release();
    }
}

Task EmitInteractionScenarioAsync()
    => Task.WhenAll(
        EmitRequestAsync(11, "mcpServer/elicitation/request", new
        {
            serverName = "docs", threadId = "fake-thread-1", mode = "form", message = "Supply typed values.",
            requestedSchema = new
            {
                type = "object",
                properties = new Dictionary<string, object>
                {
                    ["email"] = new { type = "string", format = "email", minLength = 5, maxLength = 64 },
                    ["ratio"] = new { type = "number", minimum = 0.5, maximum = 2.5 },
                    ["count"] = new { type = "integer", minimum = 1, maximum = 9 },
                    ["enabled"] = new { type = "boolean" },
                    ["tags"] = new { type = "array", items = new { anyOf = new[] { new { @const = "one", title = "One" }, new { @const = "two", title = "Two" }, new { @const = "three", title = "Three" } } }, minItems = 1, maxItems = 2 },
                    ["mode"] = new { type = "string", @enum = new List<string> { "fast", "safe" }, enumNames = new List<string> { "Fast", "Safe" } },
                },
                required = new List<string> { "email", "ratio", "count", "enabled", "mode" },
            },
        }),
        EmitRequestAsync("12", "item/tool/requestUserInput", new
        {
            threadId = "fake-thread-1", turnId = "fake-turn-1", itemId = "fake-item-question", isBlocking = false,
            questions = new[] { new { id = "language", header = "Language", question = "Choose or enter one.", isOther = true,
                options = new[] { new { label = "\u65e5\u672c\u8a9e", description = "Japanese" }, new { label = "English", description = "English" } } } },
        }),
        EmitRequestAsync(12, "item/tool/requestUserInput", new
        {
            threadId = "fake-thread-1", turnId = "fake-turn-1", itemId = "fake-item-question-numeric", isBlocking = true,
            questions = new[] { new { id = "topic", header = "Topic", question = "Choose a topic.", options = new[] { new { label = "Design", description = "Design" }, new { label = "Build", description = "Build" } } } },
        }),
        EmitRequestAsync(13, "item/tool/requestUserInput", new
        {
            threadId = "fake-thread-1", turnId = "fake-turn-1", itemId = "fake-item-secret", isBlocking = true,
            questions = new[] { new { id = "secret", header = "Credential", question = "secret test value", isSecret = true } },
        }),
        EmitRequestAsync(14, "item/permissions/requestApproval", new
        {
            cwd = Environment.CurrentDirectory, itemId = "fake-item-permission", threadId = "fake-thread-1", turnId = "fake-turn-1",
            startedAtMs = 1_800_000_000_000L,
            permissions = new { network = new { enabled = true }, fileSystem = new { read = new List<string> { "src" }, write = new List<string> { "out" } } },
            reason = "Need one additional network and file permission.",
        }),
        EmitRequestAsync(15, "item/commandExecution/requestApproval", new
        {
            itemId = "fake-item-command", startedAtMs = 1_800_000_000_000L, threadId = "fake-thread-1", turnId = "fake-turn-1",
            command = "write-item", cwd = Environment.CurrentDirectory, reason = "A concrete command needs review.",
            proposedExecpolicyAmendment = new List<string> { "write-item --safe" },
            proposedNetworkPolicyAmendments = new[] { new { action = "allow", host = "api.example.test" } },
        }),
        EmitRequestAsync(16, "mcpServer/elicitation/request", new
        {
            serverName = "docs", threadId = "fake-thread-1", mode = "url", elicitationId = "fake-elicitation-url",
            message = "Continue authentication in a browser.", url = "https://example.com/authorize?state=fake-state",
        }),
        EmitRequestAsync(17, "mcpServer/elicitation/request", new
        {
            serverName = "docs", threadId = "fake-thread-1", mode = "openai/form", message = "Unsupported extension form.",
            requestedSchema = new { type = "object" },
        }),
        EmitRequestAsync(18, "mcpServer/elicitation/request", new
        {
            serverName = "docs", threadId = "fake-thread-1", mode = "openai/userVerification",
            title = "Verify identity", description = "Untrusted challenge text must not be projected.", challenge = "fake-secret-challenge",
            proof = "fake-secret-proof",
        })
    );

async Task EmitRequestAsync<TId>(TId id, string method, object parameters)
{
    JsonElement jsonId = JsonSerializer.SerializeToElement(id);
    interactionMethods[GetRequestKey(jsonId)] = method;
    await WriteAsync(new { id, method, @params = parameters }).ConfigureAwait(false);
}

static string GetRequestKey(JsonElement id) => id.ValueKind switch
{
    JsonValueKind.String => "s:" + id.GetString(),
    JsonValueKind.Number => "n:" + id.GetRawText(),
    _ => "invalid:" + id.GetRawText(),
};

internal static class FakeFixtureData
{
    internal static readonly string[] WaitingOnApproval = ["waitingOnApproval"];

    internal static readonly object[] FileChanges =
    [
        new { path = "<workspace>/notes.txt", diff = "+fixture output", kind = new { type = "add" } },
    ];
}
