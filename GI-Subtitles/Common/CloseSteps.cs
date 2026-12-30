using System;

namespace GI_Subtitles.Common
{
    // A failed cleanup step must not prevent the remaining steps from running.
    internal static class CloseSteps
    {
        public static void Run(params (string Name, Action Step)[] steps)
        {
            foreach (var (name, step) in steps)
            {
                try { step(); }
                catch (Exception ex) { Logger.Log.Warn($"Closing: {name} failed ({ex.GetType().Name}: {ex.Message})."); }
            }
        }
    }
}
