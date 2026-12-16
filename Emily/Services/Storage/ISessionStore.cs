using System.Collections.Generic;
using Emily.Models;

namespace Emily.Services.Storage;

public interface ISessionStore
{
    SessionCacheFile? LoadProject(string projectId);
    void SaveProject(SessionCacheFile cache);
    IReadOnlyList<ChatMessage> LoadMessages(string projectId, string sessionId);
    void AppendMessage(string projectId, string sessionId, ChatMessage message);
}
