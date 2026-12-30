// Missing profile values silently inherit global defaults tuned for another game.
// Only explicit user choices belong in Config because they override every game.

using System.Linq;
using GI_Subtitles.Services.Detection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace GI_Test
{
    // The benchmark harness measures pacing on recorded gameplay.
    [TestClass]
    public class OcrPacingTests
    {
        private static readonly string[] ShippingGames = { "Genshin", "StarRail", "ZZZ", "WuWa", "Endfield", "SilverPalace", "NTE" };

        [TestMethod]
        public void Precedence_UserPin_BeatsProfileAndGlobal()
        {
            Assert.AreEqual(37, GameOcrTuning.ResolvePrecedence(true, 37, 100, 60),
                "An explicitly pinned Config value must win over the per-game profile.");
            Assert.AreEqual(0.75, GameOcrTuning.ResolvePrecedence(true, 0.75, 0.25, 1.0), 1e-9,
                "Same rule for the double-valued knob.");
        }

        [TestMethod]
        public void Precedence_NoPin_UsesProfileValue()
        {
            Assert.AreEqual(60, GameOcrTuning.ResolvePrecedence(false, 999, 60, 100),
                "With no user pin the per-game profile decides, and the Config value is irrelevant.");
            Assert.AreEqual(0.15, GameOcrTuning.ResolvePrecedence(false, 9.9, 0.15, 1.0), 1e-9);
        }

        [TestMethod]
        public void Precedence_NoPinAndNoProfileValue_FallsBackToGlobal()
        {
            Assert.AreEqual(100, GameOcrTuning.ResolvePrecedence(false, 999, null, 100),
                "A game profile that omits a knob must inherit the global default, not 0.");
            Assert.AreEqual(1.0, GameOcrTuning.ResolvePrecedence(false, 9.9, null, 1.0), 1e-9);
        }

        [TestMethod]
        public void Precedence_PinnedValueIsHonouredEvenWhenItEqualsTheGlobalDefault()
        {
            // Config.Has treats even a stored default as a user override.
            Assert.AreEqual(GameOcrTuning.DefaultOcrIntervalMs,
                GameOcrTuning.ResolvePrecedence(true, GameOcrTuning.DefaultOcrIntervalMs, 60,
                                                GameOcrTuning.DefaultOcrIntervalMs),
                "A pin equal to the global default still beats the profile — that is what makes a stale pin harmful.");
        }

        [TestMethod]
        public void EveryShippingProfile_SetsAllFivePacingKnobs()
        {
            foreach (GameRegionProfile p in GameRegionProfile.RegisteredProfiles)
            {
                Assert.IsTrue(p.OcrIntervalMs.HasValue, $"{p.GameId} leaves OcrIntervalMs null.");
                Assert.IsTrue(p.StabilityWindowFrames.HasValue, $"{p.GameId} leaves StabilityWindowFrames null.");
                Assert.IsTrue(p.StableFramesChain.HasValue, $"{p.GameId} leaves StableFramesChain null.");
                Assert.IsTrue(p.StableFramesDefault.HasValue, $"{p.GameId} leaves StableFramesDefault null.");
                Assert.IsTrue(p.ForceOcrAfterSeconds.HasValue, $"{p.GameId} leaves ForceOcrAfterSeconds null.");
            }
        }

        [TestMethod]
        public void EveryShippingProfile_KeepsPacingInsideTheResolverClampRange()
        {
            // Values outside the clamp silently run at the boundary.
            foreach (GameRegionProfile p in GameRegionProfile.RegisteredProfiles)
            {
                AssertInRange(p.GameId, "OcrIntervalMs", p.OcrIntervalMs.Value,
                    GameOcrTuning.MinOcrIntervalMs, GameOcrTuning.MaxOcrIntervalMs);
                AssertInRange(p.GameId, "StabilityWindowFrames", p.StabilityWindowFrames.Value,
                    GameOcrTuning.MinStabilityWindow, GameOcrTuning.MaxStabilityWindow);
                AssertInRange(p.GameId, "StableFramesChain", p.StableFramesChain.Value,
                    GameOcrTuning.MinStableFrames, GameOcrTuning.MaxStableFrames);
                AssertInRange(p.GameId, "StableFramesDefault", p.StableFramesDefault.Value,
                    GameOcrTuning.MinStableFrames, GameOcrTuning.MaxStableFrames);

                double f = p.ForceOcrAfterSeconds.Value;
                Assert.IsTrue(f >= GameOcrTuning.MinForceOcrAfterSeconds && f <= GameOcrTuning.MaxForceOcrAfterSeconds,
                    $"{p.GameId}.ForceOcrAfterSeconds={f} is outside the resolver clamp " +
                    $"[{GameOcrTuning.MinForceOcrAfterSeconds}, {GameOcrTuning.MaxForceOcrAfterSeconds}].");
            }
        }

        [TestMethod]
        public void StableFrameCounts_AreNotBelowTheGateFloor()
        {
            // OcrTriggerGate enforces a minimum of two stable frames regardless of the profile.
            foreach (GameRegionProfile p in GameRegionProfile.RegisteredProfiles)
            {
                Assert.IsTrue(p.StableFramesChain.Value >= GI_Subtitles.Services.OCR.OcrTriggerGate.MinStableFrames,
                    $"{p.GameId}.StableFramesChain={p.StableFramesChain} is below the gate floor and will be silently raised.");
                Assert.IsTrue(p.StableFramesDefault.Value >= GI_Subtitles.Services.OCR.OcrTriggerGate.MinStableFrames,
                    $"{p.GameId}.StableFramesDefault={p.StableFramesDefault} is below the gate floor and will be silently raised.");
            }
        }

        [TestMethod]
        public void UnknownGame_InheritsGlobalDefaults_RatherThanZero()
        {
            GameRegionProfile p = GameRegionProfile.Get("SomeGameWeDoNotShip");

            Assert.AreEqual(GameOcrTuning.DefaultOcrIntervalMs,
                GameOcrTuning.ResolvePrecedence(false, 0, p.OcrIntervalMs, GameOcrTuning.DefaultOcrIntervalMs),
                "An unrecognised game must pace at the global default, not at 0 ms.");
            Assert.AreEqual(GameOcrTuning.DefaultForceOcrAfterSeconds,
                GameOcrTuning.ResolvePrecedence(false, 0d, p.ForceOcrAfterSeconds, GameOcrTuning.DefaultForceOcrAfterSeconds), 1e-9,
                "Likewise the force timeout — 0 s would read every single tick.");
        }

        // Measured over 4,700 recorded frames in eight scenes. Repeat the sweep with
        // sweep --axis ForceOcrAfterSeconds=... before changing the timeout.
        [TestMethod]
        [DataRow("Genshin", 60, 5, 2, 2, 0.15, "against 100 ms and 0.25 s: first text after 236 ms instead of 400, 74 lines instead of 67, for 40% more reads")]
        [DataRow("StarRail", 60, 2, 2, 2, 0.15, "mostly whole lines, so eager reads cost nothing; 50 vs 60 ms measured identical")]
        [DataRow("ZZZ", 60, 2, 2, 2, 0.15, "paint churn is flat to 0.15 then jumps at 0.1; 50 vs 60 ms measured identical")]
        [DataRow("WuWa", 60, 5, 2, 2, 0.15, "Genshin-like typewriter text; 60 ms gave 431 lines, 100 ms 377; 0.15 beat 0.25 on p90 at 1x, 2x and 3x OCR cost with equal coverage (WUWA-STAGE-B.md)")]
        [DataRow("Endfield", 100, 5, 2, 2, 0.15, "provisional: WuWa's row until Endfield's replay sweep (ENDFIELD-DESIGN.md sections 5.5 and 6); a short left-to-right sweep like WuWa's")]
        [DataRow("SilverPalace", 60, 5, 2, 2, 0.15, "provisional: WuWa's row until a recording of the game is replayed (NEW-GAMES-DESKTOP.md)")]
        [DataRow("NTE", 60, 5, 2, 2, 0.15, "provisional: WuWa's row until a recording of the game is replayed (NEW-GAMES-DESKTOP.md)")]
        public void ShippingProfiles_CarryTheMeasuredPacing(
            string game, int interval, int window, int chain, int dflt, double force, string why)
        {
            GameRegionProfile p = GameRegionProfile.Get(game);

            Assert.AreEqual(interval, p.OcrIntervalMs.Value, $"{game} OcrIntervalMs — {why}");
            Assert.AreEqual(window, p.StabilityWindowFrames.Value, $"{game} StabilityWindowFrames — {why}");
            Assert.AreEqual(chain, p.StableFramesChain.Value, $"{game} StableFramesChain — {why}");
            Assert.AreEqual(dflt, p.StableFramesDefault.Value, $"{game} StableFramesDefault — {why}");
            Assert.AreEqual(force, p.ForceOcrAfterSeconds.Value, 1e-9, $"{game} ForceOcrAfterSeconds — {why}");
        }

        [TestMethod]
        public void ForceTimeout_IsAtLeastOneOcrInterval_OrTheKnobDoesNothing()
        {
            // A strict > comparison runs only at tick boundaries.
            // Even a timeout shorter than one interval must wait for the first tick.
            foreach (string game in ShippingGames)
            {
                GameRegionProfile p = GameRegionProfile.Get(game);
                double tickSeconds = p.OcrIntervalMs.Value / 1000.0;

                Assert.IsTrue(p.ForceOcrAfterSeconds.Value >= tickSeconds,
                    $"{game}: ForceOcrAfterSeconds={p.ForceOcrAfterSeconds} is below one OCR interval " +
                    $"({tickSeconds:F3} s), so it is quantised up and the number is misleading.");
            }
        }

        [TestMethod]
        public void AllShippingGames_AreCoveredByThisFile()
        {
            // Include every registered game so a missing row cannot hide a fallback to global pacing.
            var registered = GameRegionProfile.RegisteredProfiles
                .Select(p => p.GameId)
                .OrderBy(id => id, System.StringComparer.OrdinalIgnoreCase)
                .ToList();

            CollectionAssert.AreEqual(
                ShippingGames.OrderBy(g => g, System.StringComparer.OrdinalIgnoreCase).ToList(),
                registered,
                "A game was added or removed. Measure its pacing with the benchmark harness and add a DataRow, " +
                "rather than letting it inherit Genshin's global defaults.");
        }

        [TestMethod]
        public void PacingReset_ClearsExactlyTheKeysTheResolverConsults()
        {
            // The migration must use the resolver's key list. A separate list could leave a global override in place.
            CollectionAssert.AreEquivalent(
                new[] { "OcrInterval", "StabilityWindow", "StableFramesChain",
                        "StableFramesDefault", "ForceOcrAfterSeconds" },
                GameOcrTuning.ConfigKeys,
                "The pacing knob list changed. Update the v4 reset's expectations deliberately, " +
                "and re-measure — a new knob that outranks the profile needs a value in every game profile.");

            Assert.AreSame(
                GameOcrTuning.ConfigKeys,
                GI_Subtitles.Core.Config.ConfigMigrations.PacingKeys,
                "The pacing reset must read GameOcrTuning's list, not a copy — a copy goes stale " +
                "silently and leaves the new key pinned for every game, forever.");
        }

        private static void AssertInRange(string game, string knob, int value, int min, int max)
        {
            Assert.IsTrue(value >= min && value <= max,
                $"{game}.{knob}={value} is outside the resolver clamp [{min}, {max}] and will be silently rewritten.");
        }
    }
}
