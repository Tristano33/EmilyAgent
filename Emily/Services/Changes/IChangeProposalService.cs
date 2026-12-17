using System.Collections.Generic;
using Emily.Models;

namespace Emily.Services.Changes;

public interface IChangeProposalService
{
    string ChangesFilePath(string projectId, string? sessionId = null);
    string BackupsDirectory(string projectId, string? sessionId = null);
    ChangeProposal Propose(string projectId, string projectPath, string filePath, string proposedContent, string? note = null, string? sessionId = null);
    IReadOnlyList<ChangeProposal> ProposeBatch(string projectId, string projectPath, IReadOnlyList<ChangeProposalDraft> files, string? groupTitle = null, string? sessionId = null);
    IReadOnlyList<ChangeProposal> GetProposals(string projectId, string? sessionId = null);
    ChangeProposal Apply(string projectId, string projectPath, string proposalId, string? sessionId = null);
    ChangeProposal Discard(string projectId, string proposalId, string? sessionId = null);
    ChangeProposal Revert(string projectId, string projectPath, string proposalId, string? sessionId = null);
    void MigrateLegacy(string projectId, string? defaultSessionId);
    string BuildDiff(ChangeProposal proposal);
}
