using System;
using System.Collections.ObjectModel;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using Emily.Models;

namespace Emily.ViewModels;

public partial class ChatMessageViewModel : ViewModelBase
{
    public ChatMessageRole Role { get; }
    public DateTimeOffset CreatedAt { get; }

    public ObservableCollection<ToolCallViewModel> ToolCalls { get; } = [];

    [ObservableProperty]
    private string _text = "";

    [ObservableProperty]
    private bool _isStreaming;

    [ObservableProperty]
    private bool _isError;

    private readonly string _agentName;

    public bool IsUser => Role == ChatMessageRole.User;
    public bool IsAssistant => !IsUser;
    public bool HasToolCalls => ToolCalls.Count > 0;
    public string AgentName => _agentName;
    public string AgentInitial => _agentName[..1].ToUpperInvariant();
    public string Author => IsUser ? "Tú" : AgentName;
    public string TimeLabel => FormatTime(CreatedAt);
    public string AuthorTimeLabel => $"{Author} · {TimeLabel}";
    public string AssistantBadgeLabel => IsStreaming
        ? (ToolCalls.Any(t => t.IsRunning) ? "Usando herramientas…" : "Escribiendo…")
        : IsError ? "Error" : "Respuesta";

    public ChatMessageViewModel(ChatMessageRole role, string text, DateTimeOffset createdAt, string? agentName = null)
    {
        Role = role;
        _text = text;
        CreatedAt = createdAt;
        _agentName = string.IsNullOrWhiteSpace(agentName) ? AppSettings.DefaultAgentName : agentName.Trim();
    }

    public static ChatMessageViewModel FromModel(ChatMessage message, string? agentName = null)
    {
        var viewModel = new ChatMessageViewModel(message.Role, message.Text, message.CreatedAt, agentName);
        foreach (var call in message.ToolCalls)
        {
            var toolCall = viewModel.AddToolCall(call.CallId, call.Name, call.Arguments);
            toolCall.Complete(call.Result, call.IsError);
        }

        viewModel.NotifyToolCallStatusChanged();
        return viewModel;
    }

    public ToolCallViewModel AddToolCall(string callId, string name, string argumentsJson)
    {
        var toolCall = new ToolCallViewModel(callId, name, argumentsJson);
        ToolCalls.Add(toolCall);
        OnPropertyChanged(nameof(HasToolCalls));
        OnPropertyChanged(nameof(AssistantBadgeLabel));
        return toolCall;
    }

    public ToolCallViewModel? FindToolCall(string callId) =>
        ToolCalls.FirstOrDefault(t => string.Equals(t.CallId, callId, StringComparison.Ordinal));

    public void NotifyToolCallStatusChanged() => OnPropertyChanged(nameof(AssistantBadgeLabel));

    partial void OnIsStreamingChanged(bool value) => OnPropertyChanged(nameof(AssistantBadgeLabel));

    partial void OnIsErrorChanged(bool value) => OnPropertyChanged(nameof(AssistantBadgeLabel));

    private static string FormatTime(DateTimeOffset createdAt)
    {
        var elapsed = DateTimeOffset.Now - createdAt;
        if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMinutes(1))
            return "ahora";
        if (elapsed >= TimeSpan.FromMinutes(1) && elapsed < TimeSpan.FromHours(1))
            return $"hace {(int)elapsed.TotalMinutes} min";
        return createdAt.ToLocalTime().ToString("HH:mm");
    }
}
