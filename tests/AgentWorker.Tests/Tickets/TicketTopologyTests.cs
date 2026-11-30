using SupportPilot.AgentWorker.Tickets;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.AgentWorker.Tests.Tickets;

public class TicketTopologyTests
{
    private static readonly TicketTopology Default = TicketTopology.Default(new TicketConsumerOptions());

    [Fact]
    public void Default_SubmittedQueue_MatchesGatewayDeclaration()
    {
        Assert.Equal("supportpilot.tickets.submitted", Default.SubmittedQueue);
        var spec = Assert.Single(Default.Queues, queue => queue.Name == TicketQueues.Submitted);
        Assert.Null(spec.Arguments);
    }

    [Fact]
    public void Default_DeadLetterQueue_HasNoArguments()
    {
        Assert.Equal(TicketQueues.DeadLetter, Default.DeadLetterQueue);
        var spec = Assert.Single(Default.Queues, queue => queue.Name == TicketQueues.DeadLetter);
        Assert.Null(spec.Arguments);
    }

    [Fact]
    public void Default_HasThreeRetryQueues_ThatDeadLetterBackToSubmitted()
    {
        var retries = Default.Queues.Where(queue => queue.Name.Contains(".retry.")).ToArray();

        Assert.Equal(
            ["supportpilot.tickets.submitted.retry.5000ms", "supportpilot.tickets.submitted.retry.30000ms", "supportpilot.tickets.submitted.retry.120000ms"],
            retries.Select(queue => queue.Name));
        Assert.Equal([5000L, 30000L, 120000L], retries.Select(queue => queue.Arguments!["x-message-ttl"]));
        Assert.All(retries, queue =>
        {
            Assert.IsType<long>(queue.Arguments!["x-message-ttl"]);
            Assert.Equal("", queue.Arguments["x-dead-letter-exchange"]);
            Assert.Equal("supportpilot.tickets.submitted", queue.Arguments["x-dead-letter-routing-key"]);
            Assert.Equal(3, queue.Arguments.Count);
        });
        Assert.Equal(5, Default.Queues.Count);
    }

    [Fact]
    public void RetryQueueFor_UsesTheFailedAttemptsDelay()
    {
        Assert.Equal("supportpilot.tickets.submitted.retry.5000ms", Default.RetryQueueFor(1));
        Assert.Equal("supportpilot.tickets.submitted.retry.30000ms", Default.RetryQueueFor(2));
        Assert.Equal("supportpilot.tickets.submitted.retry.120000ms", Default.RetryQueueFor(3));
        Assert.Throws<ArgumentOutOfRangeException>(() => Default.RetryQueueFor(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => Default.RetryQueueFor(4));
    }

    [Fact]
    public void DuplicateDelays_ProduceOneQueue()
    {
        var topology = new TicketTopology("q", [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)]);

        Assert.Equal(["q", "q.dead-letter", "q.retry.1000ms", "q.retry.2000ms"], topology.Queues.Select(queue => queue.Name));
        Assert.Equal("q.retry.1000ms", topology.RetryQueueFor(1));
        Assert.Equal("q.retry.1000ms", topology.RetryQueueFor(2));
        Assert.Equal("q.retry.2000ms", topology.RetryQueueFor(3));
    }

    [Fact]
    public void CustomSubmittedQueue_DerivesAllNames()
    {
        var topology = new TicketTopology("supportpilot.test.x", [TimeSpan.FromMilliseconds(100)]);

        Assert.Equal("supportpilot.test.x", topology.SubmittedQueue);
        Assert.Equal("supportpilot.test.x.dead-letter", topology.DeadLetterQueue);
        Assert.Equal("supportpilot.test.x.retry.100ms", topology.RetryQueueFor(1));
    }
}
