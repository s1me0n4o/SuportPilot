using System.Text;
using System.Text.Json;
using SupportPilot.Shared.Tickets;

namespace SupportPilot.Shared.Tests.Tickets;

public class TicketContractTests
{
    private static readonly TicketSubmitted Message = new(
        Guid.Parse("0193a1b2-c3d4-7e5f-8a9b-0c1d2e3f4a5b"),
        "acme",
        "user-42",
        "Order not delivered",
        "My order \"#42\" never arrived. Ünïcode ✓",
        new DateTimeOffset(2026, 11, 30, 12, 34, 56, 789, TimeSpan.Zero));

    [Fact]
    public void TicketSubmitted_RoundTripsThroughUtf8Json()
    {
        var roundTripped = TicketSubmitted.FromUtf8Json(Message.ToUtf8Json());

        Assert.Equal(Message, roundTripped);
    }

    [Fact]
    public void TicketSubmitted_Json_UsesCamelCaseNames()
    {
        using var document = JsonDocument.Parse(Message.ToUtf8Json());

        var names = document.RootElement.EnumerateObject().Select(property => property.Name).ToArray();

        Assert.Equal(["ticketId", "tenantId", "requesterId", "subject", "body", "createdAt"], names);
        Assert.Equal(Message.TicketId, document.RootElement.GetProperty("ticketId").GetGuid());
    }

    [Fact]
    public void TicketSubmitted_FromUtf8Json_NullLiteral_Throws()
    {
        Assert.Throws<JsonException>(() => TicketSubmitted.FromUtf8Json(Encoding.UTF8.GetBytes("null")));
    }

    [Fact]
    public void TicketSubmitted_FromUtf8Json_Malformed_Throws()
    {
        Assert.Throws<JsonException>(() => TicketSubmitted.FromUtf8Json(Encoding.UTF8.GetBytes("{not json")));
    }

    [Fact]
    public void TicketSubmitted_JsonOptions_AreReadOnly()
    {
        Assert.True(TicketSubmitted.JsonOptions.IsReadOnly);
    }

    [Fact]
    public void TicketQueues_Submitted_HasExpectedName()
    {
        Assert.Equal("supportpilot.tickets.submitted", TicketQueues.Submitted);
    }

    [Fact]
    public void DeadLetterQueueName()
    {
        Assert.Equal("supportpilot.tickets.submitted.dead-letter", TicketQueues.DeadLetter);
    }

    [Fact]
    public void TicketStatus_Pending_IsStoredByName()
    {
        Assert.Equal("Pending", TicketStatus.Pending.ToString());
    }

    [Fact]
    public void TicketStatus_Members_ArePendingThenAnswered()
    {
        Assert.Equal(["Pending", "Answered"], Enum.GetNames<TicketStatus>());
    }

    [Theory]
    [InlineData("Pending", TicketStatus.Pending)]
    [InlineData("Answered", TicketStatus.Answered)]
    public void TicketStatusText_Parse_ReadsStoredNames(string value, TicketStatus expected)
    {
        Assert.Equal(expected, TicketStatusText.Parse(value));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bogus")]
    [InlineData("pending")]
    [InlineData("1")]
    [InlineData(" Pending")]
    public void TicketStatusText_Parse_UnknownValue_Throws(string value)
    {
        Assert.Throws<FormatException>(() => TicketStatusText.Parse(value));
    }
}
