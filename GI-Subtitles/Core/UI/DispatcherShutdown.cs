using System;

namespace GI_Subtitles.Core.UI
{
    // WPF cancels pending dispatcher calls during shutdown.
    // Treat cancellations while running as failures.
    public static class DispatcherShutdown
    {
        public static bool IsShutdownCancellation(Exception ex, bool hasShutdownStarted)
            => hasShutdownStarted && ex is OperationCanceledException;
    }
}
