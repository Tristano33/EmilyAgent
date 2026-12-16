using System.Collections.Generic;
using Emily.Models;
using Microsoft.Extensions.AI;

namespace Emily.Services.Tools;

public interface IProjectToolService
{
    IReadOnlyList<AITool> CreateTools(Project project);
    IReadOnlyList<McpToolInfo> GetBuiltInToolInfos();
}
