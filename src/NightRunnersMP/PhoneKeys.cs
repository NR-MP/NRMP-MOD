#if GAME_ONLINE
using PlanetJem.Phone;
using UnityEngine;

namespace NightRunnersMP;

// up and down on the phone's text screen. only from inside RouteText: the phone eats its key presses at the end of its own Update
internal static class PhoneKeys
{
    private const float HoldSeconds = 0.4f;
    private const float RepeatSeconds = 0.1f;

    private static int _held;
    private static float _next;

    public static int Move()
    {
        var input = PhoneController.SampleInput();
        var now = Time.unscaledTime;
        var move = (input.DownPressed ? 1 : 0) - (input.UpPressed ? 1 : 0);
        if (move == 0)
            move = (input.RightPressed ? 1 : 0) - (input.LeftPressed ? 1 : 0);
        if (move != 0)
        {
            _held = move;
            _next = now + HoldSeconds;
            return move;
        }
        if (_held > 0 ? !input.DownHeld : !input.UpHeld)
            _held = 0;
        if (_held == 0 || now < _next)
            return 0;
        _next = now + RepeatSeconds;
        return _held;
    }
}
#endif
