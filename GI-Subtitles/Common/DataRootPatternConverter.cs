using System.IO;
using GI_Subtitles.Services.Data;

namespace GI_Subtitles.Common
{
    // Keep app.log inside the isolated E2E folder so tests never open the player's log.
    public sealed class DataRootPatternConverter : log4net.Util.PatternConverter
    {
        public override void Convert(TextWriter writer, object state) => writer.Write(GameDataPaths.Root);
    }
}
