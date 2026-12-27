using System;
using System.Collections.Generic;

namespace GI_Subtitles.Services.Startup
{
    /// <summary>
    /// Windows can stop drawing a process's windows for good (KAPTION-DESKTOP-8/9): WPF's render thread ends, the overlay keeps
    /// its last line on the game and every new window is empty. Nothing in the same process brings it back, software
    /// drawing included; a new process draws at once (tried, .plan/in-progress/APP-WINDOWS-TROUBLE.md). So Kaption starts
    /// itself again, once: the copy it starts carries <see cref="StartupArguments.DrawingStopped"/> and only tells the player.
    /// </summary>
    public sealed class DrawingRecovery
    {
        // UCEERR_RENDERTHREADFAILURE (dotnet/wpf, wgx_error.h).
        private const int RenderThreadFailure = unchecked((int)0x88980406);

        private readonly Func<string, Exception, bool> _startAgain;
        private readonly Action<Exception> _tellPlayer;
        private readonly Func<bool> _tray;
        private readonly bool _secondTime;

        /// <param name="args">What this copy was started with.</param>
        /// <param name="startAgain">Starts a copy with these arguments and closes this one; false when it could not be started.</param>
        /// <param name="tellPlayer">Kaption stays as it is: say so.</param>
        /// <param name="tray">The new copy opens no app window.</param>
        public DrawingRecovery(IEnumerable<string> args, Func<string, Exception, bool> startAgain, Action<Exception> tellPlayer,
            Func<bool> tray = null)
        {
            _secondTime = StartupArguments.IsAfterDrawingStopped(args);
            _startAgain = startAgain;
            _tellPlayer = tellPlayer;
            _tray = tray;
        }

        /// <summary>This copy's windows have stopped for good.</summary>
        public bool Stopped { get; private set; }

        /// <summary>True when <paramref name="error"/> is this fault, dealt with here; one fault throws from every window.</summary>
        public bool Handle(Exception error)
        {
            if (!IsDrawingStopped(error)) return false;
            if (Stopped) return true;
            Stopped = true;
            if (_secondTime || !_startAgain(StartupArguments.AfterDrawingStopped(_tray?.Invoke() ?? true), error)) _tellPlayer(error);
            return true;
        }

        /// <summary>
        /// The code, or MediaContext.NotifyPartitionIsZombie (dotnet/wpf 11.0.1), which says the same thing as a plain
        /// OutOfMemoryException or InvalidOperationException: only the method that threw tells those apart. Called through
        /// NotifySyncChannelMessage it is about a picture drawn off screen, which gets a new connection by itself.
        /// </summary>
        private static bool IsDrawingStopped(Exception error) =>
            error != null && (error.HResult == RenderThreadFailure
                || (error is OutOfMemoryException or InvalidOperationException
                    && error.TargetSite is { Name: "NotifyPartitionIsZombie", DeclaringType.FullName: "System.Windows.Media.MediaContext" }
                    && error.StackTrace?.Contains("NotifySyncChannelMessage", StringComparison.Ordinal) != true));
    }
}
