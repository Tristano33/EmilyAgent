using System.Collections.Generic;
using Emily.Models;

namespace Emily.Services.Storage;

public interface ISessionStore
{
    SessionCacheFile? LoadProject(string projectId);
    void SaveProject(SessionCacheFile cache);
    SessionRecoveryReport RepairProject(string projectId);
    void DeleteMessageJournal(string projectId, string sessionId);
    IReadOnlyList<ChatMessage> LoadMessages(string projectId, string sessionId);
    void AppendMessage(string projectId, string sessionId, ChatMessage message);
}
