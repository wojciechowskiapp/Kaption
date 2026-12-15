namespace GI_Subtitles.Services.Characters
{
    // One foreground session. A missed heartbeat (sleep, lock or suspended UI) ends it permanently.
    internal sealed class QuestWatch
    {
        private readonly long _start;
        private long _lastCheck;
        private long _next;
        private bool _reading;
        private volatile bool _ended;
        private const long HeartbeatLimit = 1500;

        public QuestWatch(long start) => _start = _lastCheck = _next = start;

        public bool Check(long now, bool foreground)
        {
            _ended |= !foreground || !CanCapture(now);
            System.Threading.Volatile.Write(ref _lastCheck, now);
            return !_ended;
        }

        // The worker can reject a delayed capture. Only the UI can renew the heartbeat.
        public bool CanCapture(long now) => !_ended && now < Deadline &&
            now - System.Threading.Volatile.Read(ref _lastCheck) <= HeartbeatLimit;

        public int SecondsLeft(long now) => (int)((45_000 - (now - _start) + 999) / 1000);
        public long Deadline => _start + 45_000;
        public bool TryBeginRead(long now)
        {
            if (_reading || _ended || now < _next || now >= Deadline) return false;
            _reading = true;
            return true;
        }

        public void Finished(long now)
        {
            _reading = false;
            _next = now + 5_000;
        }
    }
}
