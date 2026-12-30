using System;

namespace GI_Subtitles.Services.Automation
{
    // Defer and combine rechecks until the current start finishes.
    // Saving a region inside a gate could otherwise start translation twice.
    public sealed class GateRecheck
    {
        private readonly Action _recheck;
        private readonly Action<Action> _post;
        private bool _queued;

        public GateRecheck(Action recheck, Action<Action> post)
        {
            ArgumentNullException.ThrowIfNull(recheck);
            ArgumentNullException.ThrowIfNull(post);
            _recheck = recheck;
            _post = post;
        }

        public void Request()
        {
            if (_queued) return;
            _queued = true;
            _post(() =>
            {
                _queued = false;
                _recheck();
            });
        }
    }
}
