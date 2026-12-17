using BrowserCommander.Contracts;

namespace BrowserCommanderServer;

public interface IBrowserAutomationService
{
    BrowserSyncAcknowledgement RegisterAgent(string connectionId, BrowserAgentRegistration registration);

    BrowserSyncAcknowledgement UpdateTabs(string connectionId, BrowserAgentTabsUpdate update);

    bool AcceptCommand(string connectionId, string commandId);

    void ReportCommandFinished(string connectionId, string commandId);

    void CompleteCommand(string connectionId, BrowserAutomationResult result);

    void RemoveConnection(string connectionId);

    IReadOnlyCollection<BrowserAgentStatus> GetAgents();

    IReadOnlyCollection<BrowserPageSummary> GetPages();


    Task<BrowserAutomationResult> ExecuteCommandAsync(BrowserAutomationCommand command, CancellationToken cancellationToken);
}
