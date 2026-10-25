using LLMGateway.Core;

namespace LLMGateway.App;

public sealed partial class MainPage
{
    private CodexModelCatalogSyncResult? _lastCodexApprovalSync;

    private void RefreshCodexApprovalDiagnostics(CodexIntegrationStatus status)
    {
        if (!status.IsApplied) _lastCodexApprovalSync = null;
        CodexConnectionView.CodexApprovalStatusText.Text = CodexApprovalDiagnostics.Describe(
            _codexIntegrationManager.InspectApprovalConfiguration(), status.IsApplied,
            _lastCodexApprovalSync?.ApprovalRouteStatus, _lastCodexApprovalSync?.ApprovalModelPresent);
    }
}
