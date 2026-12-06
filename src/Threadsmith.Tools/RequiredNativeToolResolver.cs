namespace Threadsmith.Tools;

/// <summary>Resolves an explicitly required native helper without widening caller policy.</summary>
internal static class RequiredNativeToolResolver
{
    /// <summary>Returns an execution-local helper, never an absent privileged or ordinary tool.</summary>
    public static ToolRegistration? TryResolve(
        IToolRegistry? registry,
        string toolId,
        ToolInvocationContext context)
    {
        if (registry is null || AgentToolPolicy.IsPrivilegedTool(toolId))
        {
            return null;
        }

        try
        {
            var registration = registry.GetRegistration(toolId, context with { RequiredSkillToolIds = [toolId] });
            return registration.Tool.Definition.Category == ToolCategory.NativeSkillTools ? registration : null;
        }
        catch (KeyNotFoundException)
        {
            // The caller reports missing and consent-denied dependencies through one admission result.
            return null;
        }
    }
}
