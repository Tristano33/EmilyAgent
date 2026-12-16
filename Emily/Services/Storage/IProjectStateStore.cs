using System;
using Emily.Models;

namespace Emily.Services.Storage;

public interface IProjectStateStore
{
    string BaseDirectory { get; }
    string StateFilePath(string projectId);
    ProjectStateCache Load(string projectId);
    void Save(ProjectStateCache state);
    ProjectStateCache Update(string projectId, Action<ProjectStateCache> mutate);
}
