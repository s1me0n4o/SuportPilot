using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SupportPilot.AgentWorker.Tickets;

namespace SupportPilot.AgentWorker.Tests.Tickets;

public class TicketConsumerOptionsTests
{
    [Fact]
    public void NoConfig_UsesDefaults()
    {
        var options = Resolve();

        Assert.Null(options.RetryDelays);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)], options.EffectiveRetryDelays);
        Assert.Equal(4, options.MaxAttempts);
        Assert.Equal(TimeSpan.FromMinutes(1), options.HandlerTimeout);
        Assert.Equal(TimeSpan.FromSeconds(10), options.PublishTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), options.ReconnectDelay);
    }

    [Fact]
    public void TwoConfiguredDelays_GiveExactlyTwo()
    {
        var options = Resolve(
            ("TicketConsumer:RetryDelays:0", "00:00:01"),
            ("TicketConsumer:RetryDelays:1", "00:00:02"));

        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], options.EffectiveRetryDelays);
        Assert.Equal(3, options.MaxAttempts);
    }

    [Fact]
    public void ConfiguredTimeouts_AreBound()
    {
        var options = Resolve(
            ("TicketConsumer:HandlerTimeout", "00:00:03"),
            ("TicketConsumer:PublishTimeout", "00:00:04"),
            ("TicketConsumer:ReconnectDelay", "00:00:06"));

        Assert.Equal(TimeSpan.FromSeconds(3), options.HandlerTimeout);
        Assert.Equal(TimeSpan.FromSeconds(4), options.PublishTimeout);
        Assert.Equal(TimeSpan.FromSeconds(6), options.ReconnectDelay);
    }

    [Fact]
    public void TwentyFourHourDelay_IsAllowed()
    {
        Assert.Equal(TimeSpan.FromHours(24), Assert.Single(Resolve(("TicketConsumer:RetryDelays:0", "1.00:00:00")).EffectiveRetryDelays));
    }

    public static TheoryData<string, string, string> InvalidValues()
    {
        var data = new TheoryData<string, string, string>
        {
            { "TicketConsumer:RetryDelays:0", "00:00:00", "TicketConsumer:RetryDelays" },
            { "TicketConsumer:RetryDelays:0", "-00:00:01", "TicketConsumer:RetryDelays" },
            { "TicketConsumer:RetryDelays:0", "1.00:00:01", "TicketConsumer:RetryDelays" },
            { "TicketConsumer:HandlerTimeout", "00:00:00", "TicketConsumer:HandlerTimeout" },
            { "TicketConsumer:HandlerTimeout", "-00:00:01", "TicketConsumer:HandlerTimeout" },
            { "TicketConsumer:PublishTimeout", "00:00:00", "TicketConsumer:PublishTimeout" },
            { "TicketConsumer:PublishTimeout", "-00:00:01", "TicketConsumer:PublishTimeout" },
            { "TicketConsumer:ReconnectDelay", "00:00:00", "TicketConsumer:ReconnectDelay" },
            { "TicketConsumer:ReconnectDelay", "-00:00:01", "TicketConsumer:ReconnectDelay" },
        };
        return data;
    }

    [Theory]
    [MemberData(nameof(InvalidValues))]
    public void InvalidValue_FailsValidation(string key, string value, string namedKey)
    {
        var exception = Assert.Throws<OptionsValidationException>(() => Resolve((key, value)));

        Assert.Contains(namedKey, exception.Message);
    }

    [Fact]
    public void ElevenDelays_FailValidation()
    {
        var values = Enumerable.Range(0, 11).Select(i => ($"TicketConsumer:RetryDelays:{i}", (string?)"00:00:01")).ToArray();

        var exception = Assert.Throws<OptionsValidationException>(() => Resolve(values));

        Assert.Contains("TicketConsumer:RetryDelays", exception.Message);
    }

    [Fact]
    public void TenDelays_AreAllowed()
    {
        var values = Enumerable.Range(0, 10).Select(i => ($"TicketConsumer:RetryDelays:{i}", (string?)"00:00:01")).ToArray();

        Assert.Equal(11, Resolve(values).MaxAttempts);
    }

    [Fact]
    public void InvalidValue_FailsStartupValidation()
    {
        using var provider = BuildProvider(("TicketConsumer:HandlerTimeout", "00:00:00"));

        var validator = provider.GetRequiredService<IStartupValidator>();

        Assert.Throws<OptionsValidationException>(validator.Validate);
    }

    private static TicketConsumerOptions Resolve(params (string Key, string? Value)[] values)
    {
        using var provider = BuildProvider(values);
        return provider.GetRequiredService<IOptions<TicketConsumerOptions>>().Value;
    }

    private static ServiceProvider BuildProvider(params (string Key, string? Value)[] values)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTicketConsumer(configuration);
        return services.BuildServiceProvider();
    }
}
