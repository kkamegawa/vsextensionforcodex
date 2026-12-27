using System.Runtime.Serialization;

namespace Codex.VisualStudio.Extension;

public sealed partial class ChatItemViewModel
{
    [DataMember]
    public bool IsMcpToolCall
    {
        get => field;
        private set => SetProperty(ref field, value);
    }

    [DataMember]
    public string McpToolCallProgressText
    {
        get => field;
        private set
        {
            if (SetProperty(ref field, value))
            {
                OnPropertyChanged(nameof(HasMcpToolCallProgress));
            }
        }
    } = string.Empty;

    [DataMember]
    public bool HasMcpToolCallProgress => !string.IsNullOrWhiteSpace(McpToolCallProgressText);

    internal void SetMcpToolCallProgress(string? progressText)
    {
        IsMcpToolCall = true;
        McpToolCallProgressText = progressText ?? string.Empty;
    }
}
