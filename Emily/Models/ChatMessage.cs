using System;

namespace Emily.Models;

public enum ChatMessageRole
{
    User,
    Assistant
}

public sealed class ChatMessage
{
    public ChatMessageRole Role { get; set; }
    public string Text { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
}
