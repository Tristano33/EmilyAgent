using System.Collections.Generic;
using System.Threading;

namespace Emily.Services.Agent;

public interface IAgentService
{
    IAsyncEnumerable<AgentStreamEvent> StreamReplyAsync(AgentRequest request, CancellationToken cancellationToken = default);
}
