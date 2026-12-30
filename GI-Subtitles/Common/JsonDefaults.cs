using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GI_Subtitles.Common
{
    // Server payloads and saved files rely on case-insensitive names. A case mismatch can silently drop a field.
    // Keep Polish text readable in local JSON. This encoder is unsafe for embedding in HTML.
    public static class JsonDefaults
    {
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };

        public static readonly JsonSerializerOptions Indented = new JsonSerializerOptions(Options)
        {
            WriteIndented = true,
        };

        public static readonly JsonSerializerOptions IgnoreNulls = new JsonSerializerOptions(Options)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

    }
}
