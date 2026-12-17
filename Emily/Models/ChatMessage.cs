using System;
using System.Collections.Generic;

namespace Emily.Models;

public enum ChatMessageRole
{
    User,
    Assistant
}

/// <summary>Registro de una llamada a herramienta dentro de un turno del asistente.</summary>
public sealed class ToolExchange
{
    public string CallId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string Result { get; set; } = "";
    public bool IsError { get; set; }
}

public sealed class ChatMessage
{
    public ChatMessageRole Role { get; set; }
    public string Text { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;
    public List<ToolExchange> ToolCalls { get; set; } = [];
}
