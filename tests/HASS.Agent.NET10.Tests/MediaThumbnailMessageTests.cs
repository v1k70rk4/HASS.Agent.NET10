using System.Text.Json;
using HASS.Agent.Companion.Mqtt;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// Over the HA API the cover of what plays went out as an event on Home Assistant's bus. The
/// recorder takes every event there for one to store: it warned in the log about each cover
/// over 32 KB ("Event data for hass_agent_media_thumbnail exceed maximum size"), which most
/// are, and kept the smaller ones. An integration that names a command for the cover gets it
/// through that; an older one gets the event as before.
/// </summary>
public sealed class MediaThumbnailMessageTests
{
    private const string Serial = "0123456789abcdef0123456789abcdef";
    private static readonly byte[] Cover = [1, 2, 3];

    private static IReadOnlySet<string> Named(params string[] commands) => new HashSet<string>(commands);

    private static string Message(byte[]? thumbnail, IReadOnlySet<string> commands, bool ownCommands = true) =>
        HaWebSocketService.ToJson(HaWebSocketService.MediaThumbnailMessage(7, Serial, thumbnail, commands, ownCommands));

    [Fact]
    public void An_integration_that_names_the_command_gets_the_cover_through_it()
    {
        Assert.Equal(
            """{"id":7,"type":"hass_agent/media_thumbnail","serial_number":"0123456789abcdef0123456789abcdef","thumbnail":"AQID"}""",
            Message(Cover, Named("hass_agent/media_thumbnail", "hass_agent/screenshot")));
    }

    [Fact]
    public void No_cover_goes_through_the_command_too_with_the_picture_left_out()
    {
        var expected = """{"id":7,"type":"hass_agent/media_thumbnail","serial_number":"0123456789abcdef0123456789abcdef"}""";

        Assert.Equal(expected, Message(null, Named("hass_agent/media_thumbnail")));
        Assert.Equal(expected, Message([], Named("hass_agent/media_thumbnail")));
    }

    [Fact]
    public void An_integration_that_names_no_command_for_it_gets_the_event()
    {
        var expected =
            """{"id":7,"type":"hass_agent/fire","event_type":"hass_agent_media_thumbnail","event_data":{"serial_number":"0123456789abcdef0123456789abcdef","thumbnail":"AQID"}}""";

        // 10.9.1 to 10.14.0 answer the subscription with nothing; and a list without the
        // command is no promise of it.
        Assert.Equal(expected, Message(Cover, Named()));
        Assert.Equal(expected, Message(Cover, Named("hass_agent/screenshot")));
    }

    [Fact]
    public void An_integration_without_commands_of_its_own_gets_Home_Assistant_s_event()
    {
        Assert.Equal(
            """{"id":7,"type":"fire_event","event_type":"hass_agent_media_thumbnail","event_data":{"serial_number":"0123456789abcdef0123456789abcdef","thumbnail":"AQID"}}""",
            Message(Cover, Named(), ownCommands: false));
        Assert.Equal(
            """{"id":7,"type":"fire_event","event_type":"hass_agent_media_thumbnail","event_data":{"serial_number":"0123456789abcdef0123456789abcdef"}}""",
            Message(null, Named(), ownCommands: false));
    }

    [Theory]
    [InlineData("""{"commands":["hass_agent/media_thumbnail","hass_agent/screenshot"]}""", "hass_agent/media_thumbnail,hass_agent/screenshot")]
    [InlineData("""{"commands":["hass_agent/screenshot"]}""", "hass_agent/screenshot")]
    [InlineData("""{"commands":[7,null,"hass_agent/media_thumbnail",{"a":1}]}""", "hass_agent/media_thumbnail")]
    [InlineData("""{"commands":[]}""", "")]
    [InlineData("""{"commands":"hass_agent/media_thumbnail"}""", "")]
    [InlineData("""{"other":["hass_agent/media_thumbnail"]}""", "")]
    [InlineData("""["hass_agent/media_thumbnail"]""", "")]
    [InlineData("null", "")]
    public void The_commands_are_the_ones_the_subscription_s_answer_names(string answer, string expected)
    {
        using var document = JsonDocument.Parse(answer);

        Assert.Equal(expected, string.Join(',', HaWebSocketService.CommandsOf(document.RootElement).Order()));
    }

    [Fact]
    public void An_answer_that_never_came_names_no_commands()
    {
        Assert.Empty(HaWebSocketService.CommandsOf(null));
    }
}
