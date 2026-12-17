using HASS.Agent.Companion.Configuration;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Mqtt;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// The whole way of a cover over the HA API, against a Home Assistant that is made up here:
/// what the integration answered to the subscription decides how the cover is sent on that
/// connection, and on that connection only.
/// </summary>
public sealed class MediaThumbnailConnectionTests : IDisposable
{
    private const string Serial = "0123456789abcdef0123456789abcdef";
    private const string Named = """{"commands":["hass_agent/media_thumbnail","hass_agent/screenshot"]}""";
    private static readonly byte[] Cover = [1, 2, 3];

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"hass-agent-cover-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // The log may still be held for a moment; the temp folder is cleaned by Windows.
        }
    }

    [Fact]
    public async Task An_integration_that_named_the_command_gets_the_cover_through_it()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: Named);
        using var log = new FileLog(Path.Combine(_folder, "named.log"));
        using var client = new HaWebSocketService(SettingsFor(homeAssistant), log);

        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await client.PublishMediaThumbnailAsync(Cover, TestContext.Current.CancellationToken);

        Assert.Equal(
            ("hass_agent/media_thumbnail", $$"""{"type":"hass_agent/media_thumbnail","serial_number":"{{Serial}}","thumbnail":"AQID"}"""),
            await homeAssistant.AfterConnectingAsync());
    }

    [Fact]
    public async Task An_integration_that_answered_with_nothing_gets_the_event()
    {
        await using var homeAssistant = new MadeUpHomeAssistant(subscribed: "null");
        using var log = new FileLog(Path.Combine(_folder, "older.log"));
        using var client = new HaWebSocketService(SettingsFor(homeAssistant), log);

        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await client.PublishMediaThumbnailAsync(Cover, TestContext.Current.CancellationToken);

        var (type, message) = await homeAssistant.AfterConnectingAsync();
        Assert.Equal("hass_agent/fire", type);
        Assert.Contains("\"event_type\":\"hass_agent_media_thumbnail\"", message);
    }

    [Fact]
    public async Task What_one_Home_Assistant_named_is_forgotten_when_connecting_to_another()
    {
        // The address changed in the settings, or the integration is not there any more: the
        // next connection must not go by the last one's answer. This one does not even know
        // the subscription (an integration before 10.9.1), so nothing new is answered.
        await using var newer = new MadeUpHomeAssistant(subscribed: Named);
        await using var older = new MadeUpHomeAssistant(subscribed: null);
        var settings = SettingsFor(newer);
        using var log = new FileLog(Path.Combine(_folder, "moved.log"));
        using var client = new HaWebSocketService(settings, log);

        await client.ConnectAsync(TestContext.Current.CancellationToken);
        settings.HaApiUrl = older.Address;
        await client.ConnectAsync(TestContext.Current.CancellationToken);
        await client.PublishMediaThumbnailAsync(Cover, TestContext.Current.CancellationToken);

        Assert.Equal("fire_event", (await older.AfterConnectingAsync()).Type);
    }

    private static CompanionSettings SettingsFor(MadeUpHomeAssistant homeAssistant) =>
        new() { SerialNumber = Serial, HaApiUrl = homeAssistant.Address };
}
