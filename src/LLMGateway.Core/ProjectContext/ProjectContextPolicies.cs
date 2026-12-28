namespace LLMGateway.Core.ProjectContext;

public static class ProjectContextPolicies
{
    public static bool CanGenerateEmbeddings(ExposedModel exposed, ProviderModel model, Provider provider)
    {
        if (BailianSystemOneProtocol.IsRoute(provider, model)) return false;
        ArgumentNullException.ThrowIfNull(exposed);
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(provider);

        return exposed.IsDirect &&
               exposed.DirectMapping is { IsEnabled: true } mapping &&
               string.Equals(mapping.ProviderModelId, model.Id, StringComparison.OrdinalIgnoreCase) &&
               model.IsEnabled &&
               model.ModelTypes.Contains(ModelType.Embedding) &&
               provider.IsEnabled &&
               provider.Kind == ProviderKind.OpenAiCompatibleApiKey &&
               ((model.ProtocolOverride ?? provider.Protocol) == UpstreamProtocol.ChatCompletions ||
                model.ProtocolOverride == UpstreamProtocol.OpenAiEmbeddings &&
                CompatibleModelProtocolPolicy.IsCompatibleProviderProtocol(provider.Protocol) &&
                CompatibleModelProtocolPolicy.TryResolve(ModelType.Embedding, provider.BaseUrl, out _));
    }

    public static bool MatchesDocument(
        ContextDocument doc,
        string? phase,
        IReadOnlyList<string>? moduleTags,
        IReadOnlyList<string>? targetPaths,
        out string? matchReason)
    {
        if (doc.ReadMode == DocumentReadMode.Always)
        {
            matchReason = "AlwaysRequired";
            return true;
        }

        if (doc.ReadMode == DocumentReadMode.Reference)
        {
            matchReason = null;
            return false;
        }

        // Conditional: All non-empty criteria dimensions must match (AND)
        // Inside each dimension: any value matches (OR)
        var hasCriteria = false;

        if (doc.ApplicablePhases.Count > 0)
        {
            hasCriteria = true;
            if (string.IsNullOrWhiteSpace(phase) ||
                !doc.ApplicablePhases.Any(p => string.Equals(p, phase.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                matchReason = null;
                return false;
            }
        }

        if (doc.ApplicableModuleTags.Count > 0)
        {
            hasCriteria = true;
            if (moduleTags is null || moduleTags.Count == 0 ||
                !moduleTags.Any(m => doc.ApplicableModuleTags.Any(t => string.Equals(t, m.Trim(), StringComparison.OrdinalIgnoreCase))))
            {
                matchReason = null;
                return false;
            }
        }

        if (doc.ApplicablePathPrefixes.Count > 0)
        {
            hasCriteria = true;
            if (targetPaths is null || targetPaths.Count == 0 ||
                !targetPaths.Any(p => doc.ApplicablePathPrefixes.Any(prefix =>
                    ProjectPathPolicy.NormalizeRelativePath(p).StartsWith(ProjectPathPolicy.NormalizeRelativePath(prefix), StringComparison.OrdinalIgnoreCase))))
            {
                matchReason = null;
                return false;
            }
        }

        if (!hasCriteria)
        {
            // Conditional without any dimension specified acts like Reference
            matchReason = null;
            return false;
        }

        matchReason = "MatchedTaskContext";
        return true;
    }
}
