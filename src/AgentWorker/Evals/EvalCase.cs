namespace SupportPilot.AgentWorker.Evals;

/// <summary>The fields of one golden ticket case that the eval run needs. The Python harness owns the full schema.</summary>
public sealed record EvalCase(string Id, string TenantId, string RequesterId, string Subject, string Body);
