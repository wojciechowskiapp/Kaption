using System;
using System.Collections.Generic;
using GI_Subtitles.Services.Hints;

namespace GI_Subtitles.Views
{
    public sealed record HintKeyRow(string Keys, string Label);

    // Without a key binding, Before holds the entire sentence.
    public readonly record struct HintLine(string Before, string Keys, string After)
    {
        private const string Slot = "{0}";

        public bool IsEmpty => string.IsNullOrEmpty(Before) && Keys == null && string.IsNullOrEmpty(After);

        public int Length => (Before?.Length ?? 0) + (Keys?.Length ?? 0) + (After?.Length ?? 0);

        public static HintLine Of(string template, string keys)
        {
            template ??= "";
            int at = template.IndexOf(Slot, StringComparison.Ordinal);
            if (at < 0) return new HintLine(template, null, "");
            if (string.IsNullOrEmpty(keys)) return new HintLine(template.Remove(at, Slot.Length).Trim(), null, "");
            return new HintLine(template[..at], keys, template[(at + Slot.Length)..]);
        }
    }

    // Use the player's current shortcuts and omit unbound actions.
    public sealed class HintCardViewModel
    {
        public bool IsSheet { get; }
        public string Header { get; }
        public IReadOnlyList<HintKeyRow> Rows { get; }
        public HintLine Footer { get; }
        public HintLine Message { get; }
        public bool HasClock { get; }

        private HintCardViewModel(bool isSheet, string header, IReadOnlyList<HintKeyRow> rows, HintLine footer, HintLine message, bool hasClock)
        {
            IsSheet = isSheet;
            Header = header;
            Rows = rows;
            Footer = footer;
            Message = message;
            HasClock = hasClock;
        }

        public static HintCardViewModel Sheet(HintBindings bindings, Func<string, string, string> text, bool clock)
        {
            ArgumentNullException.ThrowIfNull(text);
            var rows = new List<HintKeyRow>(HintCatalog.SheetRows.Count);
            foreach (HintEntry row in HintCatalog.RowsFor(bindings))
                rows.Add(new HintKeyRow(bindings.Of(row.KeyId), text(row.TextKey, row.Fallback)));

            HintEntry back = HintCatalog.SheetFooter;
            HintLine footer = bindings.Of(back.KeyId) is string keys
                ? HintLine.Of(text(back.TextKey, back.Fallback), keys)
                : new HintLine(text(HintCatalog.SheetFooterNoKey.Key, HintCatalog.SheetFooterNoKey.Fallback), null, "");
            return new HintCardViewModel(true, text(HintCatalog.SheetHeader.Key, HintCatalog.SheetHeader.Fallback), rows, footer, default, clock);
        }

        public static HintCardViewModel Line(HintEntry entry, HintBindings bindings, Func<string, string, string> text)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentNullException.ThrowIfNull(text);
            string sentence = text(entry.TextKey, entry.Fallback);
            if (entry.LeadKey != null) sentence = HintCatalog.Compose(text(entry.LeadKey, entry.LeadFallback), sentence);
            HintLine message = HintLine.Of(sentence, entry.KeyId == 0 ? null : bindings.Of(entry.KeyId));
            return new HintCardViewModel(false, null, Array.Empty<HintKeyRow>(), default, message, entry.Kind != HintEntryKind.Echo);
        }
    }
}
