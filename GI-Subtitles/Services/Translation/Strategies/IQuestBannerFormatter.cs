namespace GI_Subtitles.Services.Translation.Strategies
{
    public interface IQuestBannerFormatter
    {
        /// <summary>An unknown quest or missing title hash has no banner.</summary>
        (string title, string type)? Format(long questId, IDialogueGraphAccessor graph);
    }

    /// <summary>
    /// Preserve the game-specific type code when resolving the English title.
    /// </summary>
    public sealed class DefaultQuestBannerFormatter : IQuestBannerFormatter
    {
        public (string title, string type)? Format(long questId, IDialogueGraphAccessor graph)
        {
            if (graph == null || questId == 0)
                return null;

            if (!graph.TryGetQuestInfo(questId, out var info))
                return null;

            if (!graph.TryGetTextMapValue(info.TitleHash.ToString(), out var title)
                || string.IsNullOrEmpty(title))
                return null;

            return (title, info.QuestType ?? string.Empty);
        }
    }
}
