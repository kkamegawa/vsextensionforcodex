using System.Runtime.Serialization;
using Codex.VisualStudio.Contracts;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatViewModel
{
    private readonly string managedStartupTitleText = LocalizedStrings.Get("ManagedStartup.Title");
    private readonly string managedStartupSignInText = LocalizedStrings.Get("ManagedStartup.SignIn");
    private readonly string managedStartupCancelText = LocalizedStrings.Get("ManagedStartup.Cancel");
    private string managedStartupErrorText = string.Empty;
    private AsyncCommand? managedStartupSignInCommand;
    private AsyncCommand? managedStartupCancelCommand;

    [DataMember]
    public AsyncCommand ManagedStartupSignInCommand
        => managedStartupSignInCommand ??= new AsyncCommand(
            StartManagedStartupSignInAsync,
            () => Status.State == WorkerConnectionState.ManagedStartupSignInRequired);

    [DataMember]
    public AsyncCommand ManagedStartupCancelCommand
        => managedStartupCancelCommand ??= new AsyncCommand(
            CancelManagedStartupSignInAsync,
            () => Status.RequiresManagedStartupSignIn);

    [DataMember]
    public string ManagedStartupTitleText => managedStartupTitleText;

    [DataMember]
    public string ManagedStartupSignInText => managedStartupSignInText;

    [DataMember]
    public string ManagedStartupCancelText => managedStartupCancelText;

    [DataMember]
    public string ManagedStartupErrorText
    {
        get => managedStartupErrorText;
        private set
        {
            if (SetProperty(ref managedStartupErrorText, markdown.ToSafeText(value).Trim()))
            {
                OnPropertyChanged(nameof(HasManagedStartupError));
            }
        }
    }

    [DataMember]
    public bool HasManagedStartupError => !string.IsNullOrWhiteSpace(ManagedStartupErrorText);

    private async Task StartManagedStartupSignInAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        try
        {
            WorkerStatus result = await bridge.StartManagedStartupLoginAsync(
                CreateManagedStartupRequest(owner),
                lifetime.Token).ConfigureAwait(false);
            bool ready = false;
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner) && CanApplyStatusSnapshot(result))
                {
                    ManagedStartupErrorText = string.Empty;
                    Status = result;
                    if (result.State == WorkerConnectionState.Ready)
                    {
                        unavailableSlashCommands.Clear();
                        initialized = true;
                        ready = true;
                    }
                }
            }).ConfigureAwait(false);
            if (ready && IsCurrentOwner(owner))
            {
                await RefreshReadyStateAsync(reloadThreads: true).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    ManagedStartupErrorText = exception.Message;
                }
            }).ConfigureAwait(false);
        }
    }

    private async Task CancelManagedStartupSignInAsync()
    {
        OwnerSnapshot owner = CaptureOwnerSnapshot();
        try
        {
            WorkerStatus result = await bridge.CancelManagedStartupLoginAsync(
                CreateManagedStartupRequest(owner),
                lifetime.Token).ConfigureAwait(false);
            bool ready = false;
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner) && CanApplyStatusSnapshot(result))
                {
                    ManagedStartupErrorText = string.Empty;
                    Status = result;
                    if (result.State == WorkerConnectionState.Ready)
                    {
                        unavailableSlashCommands.Clear();
                        initialized = true;
                        ready = true;
                    }
                }
            }).ConfigureAwait(false);
            if (ready && IsCurrentOwner(owner))
            {
                await RefreshReadyStateAsync(reloadThreads: true).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            await OnUiAsync(() =>
            {
                if (IsCurrentOwner(owner))
                {
                    ManagedStartupErrorText = exception.Message;
                }
            }).ConfigureAwait(false);
        }
    }

    private static ManagedStartupRequest CreateManagedStartupRequest(OwnerSnapshot owner)
    {
        return new ManagedStartupRequest
        {
            StatePartitionFingerprint = owner.StatePartitionFingerprint,
            OwnerGeneration = owner.OwnerGeneration,
            ConnectionGeneration = owner.ConnectionGeneration,
        };
    }
}
