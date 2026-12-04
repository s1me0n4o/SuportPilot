namespace SupportPilot.Gateway.Refunds.Execution;

/// <summary>
/// The marketplace fenced a refund call (<see cref="Marketplace.PaymentRefundResult.Fenced"/>): its fencing token is
/// older than one the backend has seen, so a newer executor lease holder exists. Nothing was recorded; the message is
/// fixed and carries no request data.
/// </summary>
public sealed class RefundFencedException : Exception
{
    public RefundFencedException()
        : base("The marketplace fenced the refund call: a newer refund executor lease holder exists.")
    {
    }
}
