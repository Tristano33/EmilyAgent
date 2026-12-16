using System.Collections.Generic;
using Emily.Models;

namespace Emily.Services.Changes;

public interface IChangeProposalService
{
    string ChangesFilePath(string projectId);
    string BackupsDirectory(string projectId);
    ChangeProposal Propose(string projectId, string projectPath, string filePath, string proposedContent, string? note = null);
    IReadOnlyList<ChangeProposal> ProposeBatch(string projectId, string projectPath, IReadOnlyList<ChangeProposalDraft> files, string? groupTitle = null);
    IReadOnlyList<ChangeProposal> GetProposals(string projectId);
    ChangeProposal Apply(string projectId, string projectPath, string proposalId);
    ChangeProposal Discard(string projectId, string proposalId);
    ChangeProposal Revert(string projectId, string projectPath, string proposalId);
    string BuildDiff(ChangeProposal proposal);
}
