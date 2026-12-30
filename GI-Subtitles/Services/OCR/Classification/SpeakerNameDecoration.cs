namespace GI_Subtitles.Services.OCR.Classification
{
    /// <summary>
    /// PaddleOCR can read ZZZ's ··Remielle·· as -Remielle. Strip mixed runs only from names.
    /// Dialogue dashes and ellipses are part of the match key.
    /// </summary>
    public static class SpeakerNameDecoration
    {
        // Letters, digits and apostrophes can belong to a real name.
        private static bool IsDecoration(char c)
        {
            switch (c)
            {
                case ' ':
                case '\t':
                case '\r':
                case '\n':
                case '-':
                case '‐': // hyphen
                case '–': // en dash
                case '—': // em dash
                case '―': // horizontal bar
                case '~':
                case '～': // fullwidth tilde
                case '.':
                case '·': // middle dot
                case '‥': // two dot leader
                case '…': // ellipsis
                case '•': // bullet
                case '∙': // bullet operator
                case '・': // katakana middle dot
                case '*':
                case '_':
                case ':':
                case '|':
                case '<':
                case '>':
                case '«':
                case '»':
                case '[':
                case ']':
                case '"':
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>
        /// An empty result lets the caller decide whether to retain an ornament-only block.
        /// </summary>
        public static string Strip(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return string.Empty;

            int start = 0;
            int end = raw.Length - 1;

            while (start <= end && IsDecoration(raw[start])) start++;
            while (end >= start && IsDecoration(raw[end])) end--;

            if (start > end) return string.Empty;
            if (start == 0 && end == raw.Length - 1) return raw;
            return raw.Substring(start, end - start + 1);
        }
    }
}
