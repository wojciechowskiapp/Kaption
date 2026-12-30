using System.Drawing;

namespace GI_Subtitles.Services.Detection
{
    /// <summary>A title match alone cannot identify the game's own window.</summary>
    public enum GameWindowState { NotFound, Minimised, Found }

    public enum WatchStep { Wait, Ready, GiveUp }

    /// <summary>
    /// UI thread only. A minimised game does not use up the attempt to find a stable window.
    /// </summary>
    public sealed class DialogueAreaWatch
    {
        /// <summary>
        /// At 1.5 s per probe, allow about 3 s for startup or a full-screen transition.
        /// </summary>
        public const int StableProbes = 3;

        public const int MaxProbes = 12;

        private Rectangle? _last, _decidedFor;
        private int _steady, _probes;
        private bool _everDecided;

        public bool GaveUp { get; private set; }

        public WatchStep Observe(GameWindowState state, Rectangle client)
        {
            if (state == GameWindowState.Minimised)
            {
                Interrupt();
                return WatchStep.Wait;
            }
            _probes++;
            if (state == GameWindowState.Found && DialogueAreaPlacement.IsUsable(client))
            {
                _steady = _last == client ? _steady + 1 : 1;
                _last = client;
                if (_steady >= StableProbes && _decidedFor != client) return WatchStep.Ready;
            }
            else
            {
                Interrupt();
            }
            if (!_everDecided && !GaveUp && _probes >= MaxProbes)
            {
                GaveUp = true;
                return WatchStep.GiveUp;
            }
            return WatchStep.Wait;
        }

        public void MarkDecided(Rectangle client)
        {
            _decidedFor = client;
            _everDecided = true;
        }

        /// <summary>
        /// Retry placement only after the window changes.
        /// Keep counting probes so the player can use the picker.
        /// </summary>
        public void MarkUnplaceable(Rectangle client) => _decidedFor = client;

        public void Interrupt()
        {
            _steady = 0;
            _last = null;
        }

        public void Forget() => _decidedFor = null;
    }
}
