using System.Runtime.InteropServices;
using HASS.Agent.Companion.Logging;
using HASS.Agent.Companion.Media;

namespace HASS.Agent.Companion.Tests;

/// <summary>
/// A media session that is just closing can fail a call with a code and no text. The warning
/// then ended in nothing ("...in MediaSessionService.BuildStateMessageAsync: "), and it was a
/// warning for something the next round no longer sees.
/// </summary>
public sealed class MediaMonitorFailureTests
{
    private static readonly System.Reflection.Assembly Tests = typeof(MediaMonitorFailureTests).Assembly;

    private static Exception Thrown(Exception exception)
    {
        try
        {
            throw exception;
        }
        catch (Exception caught)
        {
            return caught;
        }
    }

    [Fact]
    public void A_failure_with_no_text_is_told_by_its_code()
    {
        var failure = Thrown(new COMException(string.Empty, unchecked((int)0x800706BE)));

        Assert.Equal("COMException in MediaMonitorFailureTests.Thrown: no message (0x800706BE)", ExceptionPlace.Describe(failure, Tests));
    }

    [Fact]
    public void A_failure_from_Windows_with_a_text_keeps_it_and_gets_the_code()
    {
        var failure = Thrown(new COMException("The remote procedure call failed.", unchecked((int)0x800706BE)));

        Assert.Equal(
            "COMException in MediaMonitorFailureTests.Thrown: The remote procedure call failed. (0x800706BE)",
            ExceptionPlace.Describe(failure, Tests));
    }

    [Fact]
    public void A_text_that_has_the_code_already_does_not_get_it_twice()
    {
        var failure = Thrown(new COMException("Exception from HRESULT: 0x800706be", unchecked((int)0x800706BE)));

        Assert.Equal(
            "COMException in MediaMonitorFailureTests.Thrown: Exception from HRESULT: 0x800706be",
            ExceptionPlace.Describe(failure, Tests));
    }

    [Fact]
    public void Any_other_failure_is_its_kind_its_place_and_its_text()
    {
        var failure = Thrown(new InvalidOperationException("no session"));

        Assert.Equal("InvalidOperationException in MediaMonitorFailureTests.Thrown: no session", ExceptionPlace.Describe(failure, Tests));
    }

    [Fact]
    public void One_failed_round_is_not_warned_of_and_a_second_in_a_row_is_once()
    {
        Assert.Equal(
            [false, true, false, false, false],
            Enumerable.Range(1, 5).Select(MediaSessionService.WarnsOfFailure));
    }
}
