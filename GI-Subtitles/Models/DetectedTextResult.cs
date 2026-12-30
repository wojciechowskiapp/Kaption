using System.Collections.Generic;
using System.Drawing;
using System.Linq;

namespace GI_Subtitles.Models
{
    // Preserve speaker and dialogue boxes so the overlay can align with the game text.
    public class DetectedTextResult
    {
        public List<TextBlockInfo> NpcBlocks { get; set; } = new List<TextBlockInfo>();

        public List<TextBlockInfo> DialogueBlocks { get; set; } = new List<TextBlockInfo>();

        public string NpcName => string.Join(" ", NpcBlocks.Select(b => b.Text));

        public string DialogueText => string.Join("\n", DialogueBlocks.Select(b => b.Text));

    }
}
