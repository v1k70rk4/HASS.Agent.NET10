namespace HASS.Agent.Companion.SystemStatus;

internal static class GamepadActivity
{
    internal static bool IsActive(ushort buttons, byte leftTrigger, byte rightTrigger,
        short leftX, short leftY, short rightX, short rightY) =>
        buttons != 0 || leftTrigger > 30 || rightTrigger > 30 ||
        OutsideDeadzone(leftX, leftY, 7849) || OutsideDeadzone(rightX, rightY, 8689);

    // XInput's standard circular deadzones. Use long so even two minimum signed axes fit.
    private static bool OutsideDeadzone(short x, short y, int deadzone) =>
        (long)x * x + (long)y * y > (long)deadzone * deadzone;
}
