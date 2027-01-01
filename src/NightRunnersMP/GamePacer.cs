#if GAME_ONLINE
using PlanetJem.Multiplayer;
using PlanetJem.Net;

namespace NightRunnersMP;

// when my car's state goes out is the game's own call: 10 to 50 a second near others, early when the car leaves the path they predict
internal sealed class GamePacer
{
    // the relay hands one state to everyone, so the game's per receiver pacing runs for a single stand-in: whoever is nearest
    private static readonly PlayerSlot Nearest = new(0);

    private readonly SendPacer _pacer = new();

    public int Sent { get; private set; }

    public bool ShouldSend(RCC_CarControllerV3 car, double nowSeconds, double nearestMetres, bool someoneHere)
    {
        NetCars.Capture(car, 0, (uint)(nowSeconds * 1000.0), 0, out var state);
        if (!_pacer.ShouldSend(Nearest, ref state, nowSeconds, nearestMetres, someoneHere, false, false, out _))
            return false;
        Sent++;
        return true;
    }

    public int TakeSent()
    {
        var sent = Sent;
        Sent = 0;
        return sent;
    }
}
#endif
