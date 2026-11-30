namespace SupportPilot.Gateway.Tests.Tickets;

/// <summary>
/// A readable stream that hides its length, so a request built from it has no Content-Length.
/// </summary>
internal sealed class UnknownLengthStream(byte[] buffer) : MemoryStream(buffer, writable: false)
{
    public override bool CanSeek => false;
}
