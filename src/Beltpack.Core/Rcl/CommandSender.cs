using Beltpack.Core.Run8;

namespace Beltpack.Core.Rcl;

/// <summary>
/// Pushes a <see cref="LocoCommand"/> to Run8: changed values immediately, and the levers again on
/// a refresh interval so keyboard or mouse input in the sim can't leave them out of step.
/// </summary>
public sealed class CommandSender
{
    // Run8's bell is a push button that turns the bell on or off with each press, so the bell switch
    // is matched to Run8's reported bell state by pressing it, for a while after each switch move.
    public const double BellPressSeconds = 0.15;
    public const double BellConfirmSeconds = 1.0;
    public const double BellMatchSeconds = 3.0;

    private readonly Action<Run8Message, byte> _send;
    private readonly double _refreshSeconds;
    private readonly Dictionary<Run8Message, byte> _last = new();
    private double _sinceRefresh;
    private readonly ToggleButton _bell;
    private readonly ToggleButton _sander;

    public CommandSender(Action<Run8Message, byte> send, double refreshSeconds = 0.5)
    {
        _send = send;
        _refreshSeconds = refreshSeconds;
        _bell = new ToggleButton(send, Run8Message.Bell, LocoStatus1.BellOn);
        _sander = new ToggleButton(send, Run8Message.Sander, LocoStatus1.Sander);
    }

    /// <summary>Lets go of any held button and starts afresh, for a changeover or shutdown.</summary>
    public void Reset()
    {
        if (_last.GetValueOrDefault(Run8Message.IndyBailoff) == 1)
            _send(Run8Message.IndyBailoff, 0);
        _last.Clear();
        _bell.Reset();
        _sander.Reset();
    }

    /// <summary>
    /// Pushes train-brake release into Run8. Taking or dropping a locomotive there often leaves a
    /// minimum automatic application that keeps the brake pipe from charging; the OCU needs a
    /// release on the wire even before BELTPACK is sending every lever.
    /// </summary>
    public void ForceTrainBrakeRelease()
    {
        _last[Run8Message.TrainBrakeLever] = 0;
        _send(Run8Message.TrainBrakeLever, 0);
    }

    public void Send(LocoCommand c, double dt, Run8Telemetry? telemetry = null)
    {
        _bell.Send(c.Bell, dt, telemetry);
        _sander.Send(c.Sander, dt, telemetry);
        _sinceRefresh += dt;
        bool refresh = _sinceRefresh >= _refreshSeconds;
        if (refresh)
            _sinceRefresh = 0;

        Put(Run8Message.ThrottleLever, (byte)c.Throttle, refresh);
        Put(Run8Message.IndyBrakeLever, c.Indy, refresh);
        Put(Run8Message.IndyBailoff, Bool(c.IndyBailoff), false);
        Put(Run8Message.TrainBrakeLever, c.TrainBrake, refresh);
        Put(Run8Message.ReverserLever, c.Reverser switch
        {
            ReverserState.Fwd => Run8Protocol.ReverserForward,
            ReverserState.Rev => Run8Protocol.ReverserReverse,
            _ => Run8Protocol.ReverserNeutral,
        }, refresh);
        Put(Run8Message.DynBrakeLever, 0, refresh);
        Put(Run8Message.HeadlightFront, c.HeadlightFront, false);
        Put(Run8Message.HeadlightRear, c.HeadlightRear, false);
        Put(Run8Message.Horn, Bool(c.Horn), false);
        Put(Run8Message.Alerter, Bool(c.Alerter), false);
        // Run8's slow speed control cuts power at whatever speed it was set at, which would cap the
        // selected speed. Its state isn't in telemetry, so it's switched off once per changeover.
        Put(Run8Message.SlowSpeedOnOff, 0, false);
    }

    /// <summary>
    /// Run8's bell and sander are push-button toggles that flip on/off with each press, so each is
    /// matched to Run8's reported status flag by pulsing it for a short window after a change.
    /// </summary>
    private sealed class ToggleButton(Action<Run8Message, byte> send, Run8Message message, LocoStatus1 flag)
    {
        private bool? _wanted;
        private double _pressLeft, _confirmLeft, _matchLeft;

        public void Reset()
        {
            _wanted = null;
            if (_pressLeft > 0)
            {
                _pressLeft = 0;
                send(message, 0);
            }
        }

        public void Send(bool wanted, double dt, Run8Telemetry? telemetry)
        {
            bool moved = _wanted is not null && _wanted != wanted;
            if (_wanted != wanted)
            {
                _wanted = wanted;
                _matchLeft = BellMatchSeconds;
                _confirmLeft = 0;
            }

            if (_pressLeft > 0)
            {
                _pressLeft -= dt;
                if (_pressLeft <= 0)
                {
                    send(message, 0);
                    _confirmLeft = BellConfirmSeconds;
                }
                return;
            }

            _confirmLeft -= dt;
            _matchLeft -= dt;
            bool press = telemetry is null
                ? moved
                : _matchLeft > 0 && _confirmLeft <= 0
                  && telemetry.LocoStatus1.HasFlag(flag) != wanted;
            if (press)
            {
                send(message, 1);
                _pressLeft = BellPressSeconds;
            }
        }
    }

    private void Put(Run8Message type, byte value, bool force)
    {
        if (!force && _last.TryGetValue(type, out var previous) && previous == value)
            return;
        _last[type] = value;
        _send(type, value);
    }

    private static byte Bool(bool b) => b ? (byte)1 : (byte)0;
}
