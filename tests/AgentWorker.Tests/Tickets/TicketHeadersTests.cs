using System.Text;
using RabbitMQ.Client;
using SupportPilot.AgentWorker.Tickets;

namespace SupportPilot.AgentWorker.Tests.Tickets;

public class TicketHeadersTests
{
    private const string Missing = "<missing>";

    public static TheoryData<string, object?, int> AttemptValues() => new()
    {
        { "missing header", Missing, 1 },
        { "null value", null, 1 },
        { "bytes abc", Encoding.UTF8.GetBytes("abc"), 1 },
        { "empty bytes", Array.Empty<byte>(), 1 },
        { "bytes -1", Encoding.UTF8.GetBytes("-1"), 1 },
        { "bytes 0", Encoding.UTF8.GetBytes("0"), 1 },
        { "string 3 (unsupported type)", "3", 1 },
        { "int 0", 0, 1 },
        { "int -1", -1, 1 },
        { "long 0", 0L, 1 },
        { "long -1", -1L, 1 },
        { "int 3", 3, 3 },
        { "long 3", 3L, 3 },
        { "bytes 3", Encoding.UTF8.GetBytes("3"), 3 },
        { "long above int.MaxValue", (long)int.MaxValue + 1, int.MaxValue },
        { "long.MaxValue", long.MaxValue, int.MaxValue },
        { "bytes above int.MaxValue", Encoding.UTF8.GetBytes("99999999999"), int.MaxValue },
        { "bytes above long.MaxValue", Encoding.UTF8.GetBytes("99999999999999999999999"), int.MaxValue },
    };

    [Theory]
    [MemberData(nameof(AttemptValues))]
    public void ReadAttempt(string description, object? value, int expected)
    {
        _ = description;
        var headers = new Dictionary<string, object?> { ["other"] = 7 };
        if (value is not Missing)
        {
            headers[TicketHeaders.Attempt] = value;
        }

        Assert.Equal(expected, TicketHeaders.ReadAttempt(new BasicProperties { Headers = headers }));
    }

    [Fact]
    public void ReadAttempt_NoHeaders_Returns1()
    {
        Assert.Equal(1, TicketHeaders.ReadAttempt(new BasicProperties()));
    }

    [Fact]
    public void CopyForRepublish_DropsBrokerDeathHeaders()
    {
        var original = new BasicProperties
        {
            MessageId = "message-1",
            ContentType = "application/json",
            Type = "ticket.submitted",
            Persistent = false,
            Headers = new Dictionary<string, object?>
            {
                ["x-custom"] = "value"u8.ToArray(),
                [TicketHeaders.Attempt] = 2,
                ["x-death"] = new List<object>(),
                ["x-first-death-queue"] = "q"u8.ToArray(),
                ["x-first-death-reason"] = "expired"u8.ToArray(),
                ["x-last-death-reason"] = "expired"u8.ToArray(),
                ["x-last-death-exchange"] = ""u8.ToArray(),
            },
        };

        var copy = TicketHeaders.CopyForRepublish(original);

        Assert.Equal("message-1", copy.MessageId);
        Assert.Equal("application/json", copy.ContentType);
        Assert.Equal("ticket.submitted", copy.Type);
        Assert.True(copy.Persistent);
        Assert.Equal(["x-custom", TicketHeaders.Attempt], copy.Headers!.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("value"u8.ToArray(), copy.Headers["x-custom"]);
        Assert.Equal(2, copy.Headers[TicketHeaders.Attempt]);

        // The copy is independent: changing it leaves the original alone.
        copy.Headers[TicketHeaders.Attempt] = 3;
        Assert.Equal(2, original.Headers[TicketHeaders.Attempt]);
    }

    [Fact]
    public void CopyForRepublish_NoHeaders_GivesEmptyHeaders()
    {
        var copy = TicketHeaders.CopyForRepublish(new BasicProperties { MessageId = "m" });

        Assert.NotNull(copy.Headers);
        Assert.Empty(copy.Headers);
        Assert.True(copy.Persistent);
    }
}
