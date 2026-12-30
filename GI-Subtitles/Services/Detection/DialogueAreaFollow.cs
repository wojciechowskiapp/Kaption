using System.Drawing;

namespace GI_Subtitles.Services.Detection
{
    public enum FollowStep
    {
        Read,
        Hold,
        Place,
    }

    /// <summary>
    /// UI thread only. Wait for a drag to settle so the OCR input shape changes just once.
    /// </summary>
    public sealed class DialogueAreaFollow
    {
        /// <summary>About half a second at the capture tick.</summary>
        public const int StillTicks = 5;

        private Rectangle? _placedFor, _candidate;
        private int _still;

        public bool IsPlacedFor(Rectangle client) => _placedFor == client;

        /// <summary>Reuse a previous session's area if it already fits this window.</summary>
        public FollowStep Observe(Rectangle client, bool areaFitsClient)
        {
            if (_placedFor == client || areaFitsClient)
            {
                MarkPlaced(client);
                return FollowStep.Read;
            }
            if (_candidate == client) _still++;
            else
            {
                _candidate = client;
                _still = 1;
            }
            return _still >= StillTicks ? FollowStep.Place : FollowStep.Hold;
        }

        public void MarkPlaced(Rectangle client)
        {
            _placedFor = client;
            _candidate = null;
            _still = 0;
        }

        public void Reset()
        {
            _placedFor = null;
            _candidate = null;
            _still = 0;
        }
    }
}
