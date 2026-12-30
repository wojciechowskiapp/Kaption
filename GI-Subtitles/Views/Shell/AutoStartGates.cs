using GI_Subtitles.Services.Automation;

namespace GI_Subtitles.Views.Shell
{
    public readonly record struct GateSnapshot(
        bool SessionActive,
        bool InitialSyncRunning,
        bool EngineReady,
        bool MatcherReady,
        bool RegionSet,
        bool GameRunning,
        bool DisplayModeTipPending,
        bool OverlayOverlapsRegion);

    // Auto-start must check the same gates in the same order as manual starts,
    // without opening dialogs.
    public static class AutoStartGates
    {
        public static StartGate FirstClosed(in GateSnapshot s) =>
            !s.SessionActive ? StartGate.Session
            : s.InitialSyncRunning ? StartGate.InitialSync
            : !s.EngineReady ? StartGate.Engine
            : !s.MatcherReady ? StartGate.Matcher
            : !s.RegionSet ? StartGate.Region
            : !s.GameRunning ? StartGate.GameRunning
            : s.DisplayModeTipPending ? StartGate.DisplayModeTip
            : s.OverlayOverlapsRegion ? StartGate.OverlayOverlap
            : StartGate.None;

        // Say the app is waiting for the game only if every other gate has passed.
        public static bool IsWaitingForGame(AutoStartState state, StartGate gate) =>
            state == AutoStartState.WaitingForGame || (state == AutoStartState.Blocked && gate == StartGate.GameRunning);
    }
}
