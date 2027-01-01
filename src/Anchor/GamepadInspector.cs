using System.Runtime.InteropServices;
using Anchor.Core;

namespace Anchor;

/// <summary>
/// Reads XInput controllers (Xbox-compatible gamepads). Windows reports mouse/keyboard activity through
/// GetLastInputInfo but not gamepad input, so the idle check uses this to keep counting while a controller is used.
/// </summary>
public static class GamepadInspector
{
    private const int MaxControllers = 4;
    private static bool _unavailable;

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputGamepad
    {
        public ushort Buttons;
        public byte LeftTrigger;
        public byte RightTrigger;
        public short ThumbLX;
        public short ThumbLY;
        public short ThumbRX;
        public short ThumbRY;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint PacketNumber;
        public XInputGamepad Gamepad;
    }

    [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
    private static extern uint XInputGetState(uint userIndex, out XInputState state);

    /// <summary>True when any connected controller has a button pressed, a trigger pulled or a stick deflected.</summary>
    public static bool IsActive()
    {
        if (_unavailable) return false;
        for (uint i = 0; i < MaxControllers; i++)
        {
            try
            {
                if (XInputGetState(i, out var state) != 0) continue;
                var pad = state.Gamepad;
                if (GamepadInput.HasActivity(pad.Buttons, pad.LeftTrigger, pad.RightTrigger,
                        pad.ThumbLX, pad.ThumbLY, pad.ThumbRX, pad.ThumbRY))
                    return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
            {
                _unavailable = true;
                return false;
            }
        }
        return false;
    }
}
