using SupportPilot.Shared.Refunds;

namespace SupportPilot.AgentWorker.Refunds;

/// <summary>
/// A refund proposal returned by the McpServer's <c>issue_refund</c> tool, for a human to approve. It has no tenant,
/// requester or ticket field: the owner of the stored refund request always comes from the stored ticket row.
/// <see cref="Reason"/> is model-written, untrusted text. <see cref="Kind"/> was decided by the McpServer from the live
/// records, never by the model.
/// </summary>
public sealed record RefundProposal(
    string OrderId,
    IReadOnlyList<string> PaymentIds,
    decimal Amount,
    string Currency,
    string Reason,
    RefundRequestKind Kind);
