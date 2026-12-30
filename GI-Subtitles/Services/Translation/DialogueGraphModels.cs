using System;

namespace GI_Subtitles.Services.Translation
{
    /// <summary>
    /// Dialogue, talk and quest IDs exceed 32 bits. Star Rail uses unsigned xxHash64 values,
    /// about half of which overflow Int64.
    /// </summary>
    public struct DialogNode
    {
        public ulong ContentHash;

        /// <summary>TextMap hash of the speaker-name field (0 for player lines).</summary>
        public ulong NameHash;

        /// <summary>The talk whose chain runs through this node; 0 when none does.</summary>
        public long TalkId;

        public long[] NextDialogIds;

        /// <summary>Genshin: "NPC" / "PLAYER" / "BLACK_SCREEN" / …</summary>
        public string RoleType;

        /// <summary>Stable NPC role id; joins with NpcNames.gisub.</summary>
        public string RoleId;

        /// <summary>
        /// A removed line or a different map version can leave the English text unresolved.
        /// </summary>
        public string EnText;
    }

    /// <summary>A talk groups a conversation's nodes and may link them to a quest.</summary>
    public struct TalkNode
    {
        public long InitDialog;

        /// <summary>Owning quest id (0 when the talk isn't quest-scoped).</summary>
        public long QuestId;

        public long[] NextTalks;
    }

    /// <summary>Strategies can inspect the graph without mutating prediction state.</summary>
    public interface IDialogueGraphAccessor
    {
        /// <summary>Currently-active dialog id, or 0 when idle.</summary>
        long ActiveDialogId { get; }

        bool TryGetNode(long id, out DialogNode node);

        bool TryGetTalkNode(long id, out TalkNode node);

        bool TryGetNpcName(string roleId, out string displayName);

        bool TryGetQuestInfo(long questId, out (ulong TitleHash, string QuestType) info);

        /// <summary>
        /// Only graph-referenced hashes are retained. Line text lives on DialogNode.EnText.
        /// </summary>
        bool TryGetTextMapValue(string hashStr, out string text);
    }
}
