using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.Startup
{
    // Once WPF's render thread dies, even software drawing leaves new windows blank and the last subtitle frozen.
    // Restart once with DrawingStopped to prevent a loop.
    public sealed class DrawingRecovery
    {
        // UCEERR_RENDERTHREADFAILURE (dotnet/wpf, wgx_error.h).
        private const int RenderThreadFailure = unchecked((int)0x88980406);

        private readonly Func<string, Exception, bool> _startAgain;
        private readonly Action<Exception> _tellPlayer;
        private readonly Func<bool> _tray;
        private readonly bool _secondTime;

        public DrawingRecovery(IEnumerable<string> args, Func<string, Exception, bool> startAgain, Action<Exception> tellPlayer,
            Func<bool> tray = null)
        {
            _secondTime = StartupArguments.IsAfterDrawingStopped(args);
            _startAgain = startAgain;
            _tellPlayer = tellPlayer;
            _tray = tray;
        }

        public bool Stopped { get; private set; }

        // A single rendering failure can surface in every window.
        public bool Handle(Exception error)
        {
            if (!IsDrawingStopped(error)) return false;
            if (Stopped) return true;
            Stopped = true;
            if (_secondTime || !_startAgain(StartupArguments.AfterDrawingStopped(_tray?.Invoke() ?? true), error)) _tellPlayer(error);
            return true;
        }

        // NotifyPartitionIsZombie can throw ordinary memory or operation exceptions. Check the throwing method.
        // NotifySyncChannelMessage indicates offscreen drawing, which reconnects automatically.
        private static bool IsDrawingStopped(Exception error) =>
            error != null && (error.HResult == RenderThreadFailure
                || (error is OutOfMemoryException or InvalidOperationException
                    && error.TargetSite is { Name: "NotifyPartitionIsZombie", DeclaringType.FullName: "System.Windows.Media.MediaContext" }
                    && error.StackTrace?.Contains("NotifySyncChannelMessage", StringComparison.Ordinal) != true));
    }
}
