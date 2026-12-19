using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Emily.Services.Agent;

public interface IAgentService
{
    IAsyncEnumerable<AgentStreamEvent> StreamReplyAsync(AgentRequest request, CancellationToken cancellationToken = default);

    /// <summary>Hace una llamada corta al proveedor. Lanza una excepción con un mensaje claro si algo falla.</summary>
    Task TestConnectionAsync(Emily.Models.AppSettings settings);
}
