namespace Anchor.Core;

/// <summary>Decides whether the user's activity should keep the foreground app's timer running.</summary>
public static class ActivityState
{
    /// <summary>
    /// Mouse/keyboard idle at or above the threshold pauses counting, unless a gamepad is currently in use.
    /// XInput gamepad input is reported by Windows separately from GetLastInputInfo, so it must be OR-ed in.
    /// </summary>
    public static bool IsIdle(int idleSeconds, int thresholdSeconds, bool gamepadActive)
        => idleSeconds >= thresholdSeconds && !gamepadActive;
}

/// <summary>Pure interpretation of an XInput gamepad state (kept separate from the Win32 call for testing).</summary>
public static class GamepadInput
{
    public const short StickThreshold = 10000; // about 30% of the full -32768..32767 range; ignores small drift
    public const byte TriggerThreshold = 30;

    public static bool HasActivity(ushort buttons, byte leftTrigger, byte rightTrigger,
        short leftX, short leftY, short rightX, short rightY)
        => buttons != 0
           || leftTrigger >= TriggerThreshold || rightTrigger >= TriggerThreshold
           || Math.Abs((int)leftX) >= StickThreshold || Math.Abs((int)leftY) >= StickThreshold
           || Math.Abs((int)rightX) >= StickThreshold || Math.Abs((int)rightY) >= StickThreshold;
}
