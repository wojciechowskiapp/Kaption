using GI_Subtitles.Services.Translation.Strategies;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// Genshin and Star Rail share dialogue and quest schemas,
    /// so both can use the default strategies.
    /// </summary>
    public class NormalizedDialogueContext : DialogueContextBase
    {
        private readonly string _expectedGame;

        /// <summary>A null expected game accepts any bundle.</summary>
        public NormalizedDialogueContext(string expectedGame = null)
        {
            _expectedGame = expectedGame;
        }

        public NormalizedDialogueContext(
            string expectedGame,
            INextNodeResolver nextResolver,
            IQuestBannerFormatter questFmt,
            INpcNameNormalizer nameNorm,
            INpcRoleDisambiguator disambig)
            : base(nextResolver, questFmt, nameNorm, disambig)
        {
            _expectedGame = expectedGame;
        }

        protected override string ExpectedBundleGame => _expectedGame;
    }
}
