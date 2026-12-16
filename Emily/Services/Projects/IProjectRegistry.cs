using System.Collections.Generic;
using Emily.Models;

namespace Emily.Services.Projects;

public interface IProjectRegistry
{
    IReadOnlyList<ProjectRecord> Load();
    void Save(IReadOnlyList<ProjectRecord> records);
}
