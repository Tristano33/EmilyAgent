using System;
using System.Collections.Generic;
using Emily.Models;
using Emily.Services.Storage;

namespace Emily.Services;

public interface IWorkspaceService
{
    IReadOnlyList<AgentMode> GetAgentModes();
    IReadOnlyList<Project> GetProjects();
    Project AddProject(string path);
    void RenameProject(string projectId, string name);
    void RemoveProject(string projectId);
    Session CreateSession(string projectId, AgentModeKind mode);
    void RenameSession(string projectId, string sessionId, string title);
    void DeleteSession(string projectId, string sessionId);
    IReadOnlyList<ChatMessage> LoadMessages(string projectId, string sessionId);
    ChatMessage AppendMessage(string projectId, string sessionId, ChatMessageRole role, string text, IReadOnlyList<ToolExchange>? toolCalls = null);
    void UpdateSessionMode(string projectId, string sessionId, AgentModeKind mode);

    // Contexto propio de cada sesión (archivos, carpetas y componentes adjuntos).
    IReadOnlyList<SessionAttachment> GetSessionAttachments(string projectId, string sessionId);
    void SaveSessionAttachments(string projectId, string sessionId, IReadOnlyList<SessionAttachment> attachments);

    // Checkpoints y compactación de sesiones largas.
    SessionCheckpoint? GetSessionCheckpoint(string projectId, string sessionId);
    IReadOnlyList<ChatMessage> LoadContextMessages(string projectId, string sessionId);
    void FlushSession(string projectId, string sessionId);

    // Recuperación de sesiones dañadas (caché corrupta, journals truncados o huérfanos).
    SessionRecoveryReport RepairSessions(string projectId);

    // Caché de estado por proyecto (instantánea, sesión activa, verificaciones y seguridad).
    ProjectStateCache LoadProjectState(string projectId);
    void SaveProjectState(ProjectStateCache state);
    ProjectStateCache UpdateProjectState(string projectId, Action<ProjectStateCache> mutate);

    // Memoria compartida entre sesiones de un mismo proyecto.
    IReadOnlyList<ProjectMemoryEntry> LoadProjectMemory(string projectId);
    ProjectMemoryEntry? AppendProjectMemory(string projectId, string kind, string text, string? sessionId = null);
}
