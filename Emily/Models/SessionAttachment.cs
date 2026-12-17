namespace Emily.Models;

/// <summary>Archivo, carpeta o componente adjunto al contexto de una sesión.</summary>
public sealed record SessionAttachment(AttachmentKind Kind, string Name);
