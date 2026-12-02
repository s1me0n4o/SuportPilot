using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace SupportPilot.Gateway.Tests;

/// <summary>
/// Assertions for configuration that must stop the Gateway from starting.
/// </summary>
/// <remarks>
/// When the app throws during startup, <see cref="WebApplicationFactory{TEntryPoint}"/> races the failing entry
/// point: under load the caller sometimes gets an <see cref="ObjectDisposedException"/> for the host's service
/// provider instead of the startup exception. So a startup test only asserts that startup fails, and the
/// validation error itself (its type and message) is checked by <see cref="OptionsValidationFails{TOptions}"/>,
/// which runs the app's own registration without a host.
/// </remarks>
internal static class StartupAssert
{
    public static void Fails(WebApplicationFactory<Program> factory) =>
        Assert.ThrowsAny<Exception>(() => factory.CreateClient());

    /// <summary>
    /// Registers services with the app's own extension method over <paramref name="settings"/> and asserts that
    /// resolving <typeparamref name="TOptions"/> fails validation.
    /// </summary>
    public static OptionsValidationException OptionsValidationFails<TOptions>(
        Action<IServiceCollection, IConfiguration> register,
        IEnumerable<KeyValuePair<string, string?>> settings)
        where TOptions : class
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        register(services, configuration);
        using var provider = services.BuildServiceProvider();

        return Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<TOptions>>().Value);
    }
}
