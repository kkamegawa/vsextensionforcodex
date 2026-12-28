using System.Runtime.Serialization;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private sealed record OriginConfirmation(
        string Id, OwnerSnapshot Owner, long Revision, long Selection, string ThreadId,
        string? Identity, string CurrentPath, string Origin);

    private OriginConfirmation? originConfirmation;

    [DataMember] public AsyncCommand OriginNewCommand { get; }
    [DataMember] public AsyncCommand OriginJoinCommand { get; }
    [DataMember] public AsyncCommand OriginCancelCommand { get; }

    [DataMember] public string OriginNewText => IsJapaneseUi ? "新しい会話を開始" : "Start new conversation";
    [DataMember] public string OriginJoinText => IsJapaneseUi ? "そのまま参加" : "Join anyway";
    [DataMember] public string OriginCancelText => IsJapaneseUi ? "キャンセル" : "Cancel";
    [DataMember] public bool HasOriginConfirmation => originConfirmation is not null;
    [DataMember] public string OriginConfirmationId => originConfirmation?.Id ?? string.Empty;

    [DataMember]
    public string OriginConfirmationText => originConfirmation is { } prompt
        ? IsJapaneseUi
            ? $"現在の作業対象は {prompt.CurrentPath} です。会話の作成元は {prompt.Origin} です。参加すると、以前の作業対象を参照して回答やファイル変更を行う可能性があります。"
            : $"Current workspace: {prompt.CurrentPath}. Conversation origin: {prompt.Origin}. Joining may use the previous workspace for answers or file changes."
        : string.Empty;

    [DataMember] public bool HasOriginBanner => OriginBannerText.Length > 0;

    [DataMember]
    public string OriginBannerText => IsThreadJoined && SelectedThread is { } thread
        && MismatchedOrigin(thread) is { } origin
            ? IsJapaneseUi ? $"別の作業対象の会話に参加しています。作成元: {origin}"
                : $"Joined a conversation from another workspace. Origin: {origin}"
            : string.Empty;

    private string? CurrentOriginContext => CurrentSolutionPath ?? observedWorkspace?.Directory;

    private string? MismatchedOrigin(ThreadSummary thread)
    {
        if (CurrentOriginContext is not { } current)
        {
            return null;
        }
        if (FindOrigin(thread.Id) is { } path)
        {
            return SameLocalPath(current, path)
                ? null : SafeMarkdownService.ToSafeLiteralText(path);
        }

        // A matching directory does not establish solution membership. It only suppresses
        // the cross-folder warning for conversations that predate origin tracking.
        if (string.IsNullOrWhiteSpace(thread.Cwd) || SameLocalPath(thread.Cwd, observedWorkspace?.Directory))
        {
            return null;
        }

        string folder = ToSafeHeaderText(thread.Cwd);
        return IsJapaneseUi ? $"所属不明（作業フォルダー: {folder}）" : $"Unknown origin (working folder: {folder})";
    }

    private void SetOriginConfirmation(OriginConfirmation? prompt)
    {
        if (originConfirmation == prompt)
        {
            return;
        }
        originConfirmation = prompt;
        OnPropertyChanged(nameof(OriginConfirmationId));
        OnPropertyChanged(nameof(OriginConfirmationText));
        OnPropertyChanged(nameof(HasOriginConfirmation));
        JoinThreadCommand.RaiseCanExecuteChanged();
    }

    private void NotifyOriginBanner()
    {
        OnPropertyChanged(nameof(OriginBannerText));
        OnPropertyChanged(nameof(HasOriginBanner));
    }

    private bool IsCurrentJoin(OwnerSnapshot owner, long selection, long revision, string threadId)
        => !WorkspaceChanging && revision == Interlocked.Read(ref workspaceRevision)
            && selection == Interlocked.Read(ref selectedThreadGeneration)
            && IsCurrentOwner(owner) && SelectedThread?.Id == threadId;

    private async Task ResolveOriginConfirmationAsync(object? parameter, bool? join)
    {
        if (originConfirmation is not { } prompt || parameter is not string id || id != prompt.Id)
        {
            return;
        }
        SetOriginConfirmation(null);
        if (join is null || !IsCurrentJoin(prompt.Owner, prompt.Selection, prompt.Revision, prompt.ThreadId)
            || prompt.Identity != OriginIdentity || !CanJoinSelectedThread()
            || !await VerifyWorkspaceForSendAsync().ConfigureAwait(false))
        {
            return;
        }

        if (!IsCurrentJoin(prompt.Owner, prompt.Selection, prompt.Revision, prompt.ThreadId)
            || prompt.Identity != OriginIdentity || !CanJoinSelectedThread()
            || prompt.Origin != MismatchedOrigin(SelectedThread!))
        {
            return;
        }
        if (join.Value)
        {
            await ResumeSelectedThreadAsync(SelectedThread!, prompt.Owner, prompt.Selection, prompt.Revision, prompt.Origin).ConfigureAwait(false);
        }
        else if (Status.State == WorkerConnectionState.Ready)
        {
            await NewThreadAsync().ConfigureAwait(false);
        }
    }
}
