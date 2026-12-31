using System;

namespace GI_Subtitles.Services.Games
{
    // Desktop subset of games/<id>.json. See games/game.schema.json for the full contract.
    public sealed class GameManifest
    {
        public const string StatusPlanned = "planned", StatusBeta = "beta", StatusLive = "live", StatusWithdrawn = "withdrawn";

        public int Schema { get; set; }
        // R2, D1 and bundles use the lower-case GameId.
        public string Id { get; set; }
        // Preserve case for Config["Game"], the data folder and Game_<GameId> resource keys.
        public string GameId { get; set; }
        public string Name { get; set; }
        public string ShortName { get; set; }
        public string Publisher { get; set; }
        public string Status { get; set; }
        public int Order { get; set; }
        public string[] Aliases { get; set; }
        // Accept IDs such as hsr only in loose lookups.
        public string[] LegacyIds { get; set; }
        public long? SteamAppId { get; set; }
        public GameDetect Detect { get; set; }
        public GameDesktop Desktop { get; set; }
        public GameLookSpec Look { get; set; }
        public GameSite Site { get; set; }
        public GameSource Source { get; set; }
        public GameTranslation Translation { get; set; }
        public GameNews News { get; set; }
        public GameStamina Stamina { get; set; }
        // Omit resets until the publisher confirms them.
        public GameResets Resets { get; set; }

        // Offer only beta and live games.
        public bool IsListed => Status == StatusBeta || Status == StatusLive;
    }

    public sealed class GameDetect
    {
        public string[] ProcessNames { get; set; }
        public string[] WindowTitles { get; set; }
        // Generic executables also require a matching window title.
        public bool RequireTitle { get; set; }
    }

    /// <summary>A region as fractions of the 16:9 reference area inside the game window.</summary>
    public class GameRect
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double W { get; set; }
        public double H { get; set; }
    }

    // Text extents include the speaker and all measured body rows, in the same 16:9 fractions.
    public sealed class GameDialogueRect : GameRect
    {
        public GameRect Text { get; set; }
        public double RowHeight { get; set; }
    }

    /// <summary>Per-game OCR pacing; null keeps the global default (GameOcrTuning).</summary>
    public sealed class GamePacing
    {
        public int? OcrIntervalMs { get; set; }
        public int? StabilityWindowFrames { get; set; }
        public int? StableFramesChain { get; set; }
        public int? StableFramesDefault { get; set; }
        public double? ForceOcrAfterSeconds { get; set; }
    }

    // Missing vision settings retain the GameRegionProfile defaults.
    public sealed class GameVision
    {
        public const string Accent = "accent", Geometry = "geometry", SpeakerRow = "speaker-row", InlineSpeaker = "inline-speaker", CentredRow = "centred-row";

        public string Classifier { get; set; }
        public bool? StripsSpeakerNameDecoration { get; set; }
        public int? SubtitlePadVertical { get; set; }
        public bool? OcrJunkFilter { get; set; }
        public bool? SideRowFilter { get; set; }
        public bool? DialogueEvidence { get; set; }
        public bool? FadedReadFilter { get; set; }
        public bool? TypingWatch { get; set; }
    }

    // Missing thresholds retain the profile's evidence requirements.
    public sealed class GameSessionCheck
    {
        public int? BlackSeconds { get; set; }
        public int? UnmatchedReads { get; set; }
        public int? QuietSeconds { get; set; }
    }

    public sealed class GameDesktop
    {
        public const string Passthrough = "passthrough";
        public const string MirrorGenshin = "dimbreath-genshin", MirrorStarRail = "dimbreath-starrail", MirrorNone = "none";

        public GameDialogueRect Dialogue { get; set; }
        public GamePacing Pacing { get; set; }
        public GameVision Vision { get; set; }
        public GameSessionCheck SessionCheck { get; set; }
        public string DialogueContext { get; set; }
        public string UpstreamTextMap { get; set; }
        public bool DisplayModeTip { get; set; }
        public bool EndgameTeams { get; set; }
        public bool QuestGuides { get; set; }
        // If omitted, use DefaultPlayerNameTokens for the player's name.
        public string[] PlayerNameTokens { get; set; }
        // Names the player chose that the game prints inside lines, where the pack holds a token.
        public GamePrintedName[] PrintedNames { get; set; }
        // Enable stamina recognition only after measuring real frames.
        public GameStaminaScreen StaminaScreen { get; set; }
        public GameAssist Assist { get; set; }
        // Enable answers only for measured choice menus.
        public GameAnswers Answers { get; set; }
        // Enable lessons only after checking the game on screen.
        public GameStudy Study { get; set; }
        // Every listed game supplies a real dialogue sample for setup.
        public GameSampleLine Sample { get; set; }

        public static readonly string[] DefaultPlayerNameTokens = { "Traveler", "traveler" };

        /// <summary>Where the game prints the player's name, tools/merge-textmap.cjs keeps this in the English line.</summary>
        public const string DefaultPackNameToken = "{NICKNAME}";
    }

    public sealed class GamePrintedName
    {
        public string Token { get; set; }
        // The hero's label reads "name | role". No other speaker may have this role.
        public string Role { get; set; }
    }

    // Use actual dialogue and the published Polish pack for setup samples. See games/README.md.
    public sealed class GameSampleLine
    {
        public string Speaker { get; set; }
        public string En { get; set; }
        public string Pl { get; set; }
        public string Source { get; set; }

        public bool IsComplete => !string.IsNullOrWhiteSpace(Speaker) && !string.IsNullOrWhiteSpace(En) && !string.IsNullOrWhiteSpace(Pl);
    }

    public sealed class GameLookSpec
    {
        public string Accent { get; set; }
        public string AccentDark { get; set; }
        public string Glow { get; set; }
        public string Signal { get; set; }
        public string Ambience { get; set; }
        /// <summary>Element colours the game draws its own way ("Physical" is yellow in ZZZ), by English name.</summary>
        public System.Collections.Generic.Dictionary<string, string> ElementHues { get; set; }
    }

    public sealed class GameSite
    {
        public string Hub { get; set; }
        public string GuideKey { get; set; }
        public string GuessName { get; set; }
        public string Currency { get; set; }
        /// <summary>The part of the game's quest list Home opens ("primogems"), null for a game without quest guides: site.quests.</summary>
        public string Quests { get; set; }
        public string Mark { get; set; }
        public string Picture { get; set; }
        public string Motif { get; set; }
    }

    public sealed class GameSource
    {
        public string Kind { get; set; }
        public string Host { get; set; }
        public string Repo { get; set; }
        /// <summary>A branch name, or "@default" to follow the repository's default branch.</summary>
        public string Branch { get; set; }
        public string KeySpace { get; set; }

    }

    // Translation sources use auto for the updater and community for reviewed fixes.
    public sealed class GameTranslation
    {
        public const string SourceAuto = "auto", SourceCommunity = "community";

        public string[] Targets { get; set; }
        public string[] Sources { get; set; }

        // Community review uses lower-case language IDs.
        public bool TakesCommunityFixes(string lang) =>
            lang != null && Sources != null && Targets != null
            && Array.IndexOf(Sources, SourceCommunity) >= 0 && Array.IndexOf(Targets, lang) >= 0;
    }

    public sealed class GameNews
    {
        /// <summary>null: the game has no redeem codes (and no codes page on the site).</summary>
        public GameCodes Codes { get; set; }
    }

    // HoYoLAB uses an HTTPS template containing {code}. In-game redemption supplies a menu path.
    public sealed class GameCodes
    {
        public const string KindHoyolab = "hoyolab", KindInGame = "ingame";
        public const string CodePlaceholder = "{code}";

        public string Kind { get; set; }
        // HTTPS template containing {code}, or null for in-game redemption.
        public string RedeemUrl { get; set; }
        public GameRedeemHow RedeemHow { get; set; }
    }

    public sealed class GameRedeemHow
    {
        public string[] Path { get; set; }
        public string Unlock { get; set; }
    }

    // Daily and weekly resets use server time.
    public sealed class GameResets
    {
        public GameResetServer[] Servers { get; set; }
        public int DailyHour { get; set; }
        // Weekly reset uses the daily reset hour, with Sunday 0 through Saturday 6.
        public int WeeklyDay { get; set; }

        // The first listed server is the fallback. An empty list has none.
        public GameResetServer Server(string id)
        {
            if (Servers == null) return null;
            foreach (GameResetServer s in Servers)
                if (s != null && string.Equals(s.Id, id?.Trim(), System.StringComparison.OrdinalIgnoreCase)) return s;
            return Servers.Length > 0 ? Servers[0] : null;
        }

        // When defined, the UID prefix before the last eight digits identifies the server.
        public GameResetServer ServerOfUid(string uid) => uid?.Length > 8
            ? System.Array.Find(Servers ?? [], s => s?.UidPrefixes != null && System.Array.IndexOf(s.UidPrefixes, uid[..^8]) >= 0)
            : null;
    }

    /// <summary>A game server: a fixed offset from UTC, no daylight saving.</summary>
    public sealed class GameResetServer
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public int UtcOffset { get; set; }
        public string[] UidPrefixes { get; set; }
    }

    /// <summary>A stamina pool: the game's English name, where regeneration stops, seconds per point.</summary>
    public class GameStaminaPool
    {
        public string Name { get; set; }
        public int Max { get; set; }
        public int RegenSeconds { get; set; }
    }

    public sealed class GameStamina : GameStaminaPool
    {
        /// <summary>The most a player can hold through refills; null when the data does not say.</summary>
        public int? Hold { get; set; }
        public GameStaminaPool Reserve { get; set; }
    }

    // Positions are client fractions and lengths are icon heights. Templates assume a 1920×1080 client.
    public sealed class GameStaminaScreen
    {
        /// <summary>Template name: Assets/Stamina/&lt;icon&gt;.png.</summary>
        public string Icon { get; set; }
        public GameRect Search { get; set; }
        /// <summary>Icon sizes tried, relative to the template (screens of one game draw it at different sizes).</summary>
        public double[] Scales { get; set; }
        public double MinIconScore { get; set; }
        public GameStaminaDigits Digits { get; set; }
        public double MinTextScore { get; set; }
        public int SampleSeconds { get; set; }
        public int Confirmations { get; set; }
        /// <summary>The same for a number higher than regeneration explains (a refill).</summary>
        public int RefillConfirmations { get; set; }
    }

    // Each reader needs opt-in. Use fixed canvas positions only for measured window shapes.
    public sealed class GameAssist
    {
        public GameAssistCanvas Canvas { get; set; }
        public GameAssistChecked Checked { get; set; }
        public System.Collections.Generic.Dictionary<string, GameAssistScreen> Screens { get; set; }
        public System.Collections.Generic.Dictionary<string, GameAssistReader> Readers { get; set; }
    }

    public sealed class GameAssistCanvas
    {
        public const string ScaleMin = "min", ScaleHeight = "height", ScaleWidth = "width";

        public int Width { get; set; }
        public int Height { get; set; }
        // Use the measured scaling rule for each game, based on width, height or the smaller ratio.
        public string Scale { get; set; }
    }

    public sealed class GameAssistChecked
    {
        public string Version { get; set; }
        public string[] Aspects { get; set; }
        public string Source { get; set; }
    }

    // X and Y offset the top-left corner from the named window anchor in canvas pixels.
    public class GameAssistBox
    {
        /// <summary>topLeft, top, topRight, left, center, right, bottomLeft, bottom or bottomRight.</summary>
        public string Edge { get; set; }
        public int X { get; set; }
        public int Y { get; set; }
        public int W { get; set; }
        public int H { get; set; }
    }

    // Unique screen template at Assets/Assist/<game>/<template>.png, at most 64×64 pixels.
    public sealed class GameAssistAnchor : GameAssistBox
    {
        public string Template { get; set; }
        /// <summary>Lowest match (normalised correlation) that counts.</summary>
        public double Threshold { get; set; }
    }

    public sealed class GameAssistScreen
    {
        // Require every anchor to match, whether the screen has one or two.
        public GameAssistAnchor[] Anchors { get; set; }
    }

    public sealed class GameAssistReader
    {
        public const string KindFraction = "fraction", KindCount = "count", KindNames = "names", KindPackText = "packText", KindPanel = "panel",
            KindTable = "table";
        public const string LocateBox = "box", LocateSearch = "search";
        public const string SpecStaminaScreen = "staminaScreen", CapStaminaMax = "stamina.max";

        public string Kind { get; set; }
        // A box requires a known screen. Search readers locate their own anchor.
        public string Locate { get; set; }
        public string Screen { get; set; }
        public GameAssistBox Box { get; set; }
        /// <summary>For "search": the desktop block that describes the search ("staminaScreen").</summary>
        public string Spec { get; set; }
        /// <summary>Where the cap a fraction must show comes from ("stamina.max").</summary>
        public string Cap { get; set; }
        public string Vocabulary { get; set; }
        // Experimental switches live outside the helper card and default to off.
        public bool Experimental { get; set; }
        public GameAssistTable Table { get; set; }
        public GameAssistPulls Pulls { get; set; }
    }

    // Use canvas pixels relative to the box. Infer rank from ink colour without reading names.
    // Require a visible page number to detect skipped pages.
    public sealed class GameAssistTable
    {
        public int PeriodMs { get; set; }
        public GameAssistTableRows Rows { get; set; }
        public GameAssistTableColumn Name { get; set; }
        public GameAssistTableColumn Time { get; set; }
        public GameAssistTableCell Page { get; set; }
        // Compare the optional filter as an image without reading its text.
        public GameAssistTableCell Filter { get; set; }
        /// <summary>How far a pixel must be from the cell's background (any channel, 0 to 255) to be ink.</summary>
        public int InkContrast { get; set; }
        // Require a majority of name pixels so two ranks cannot both match.
        public double MinShare { get; set; }
        public double MinScore { get; set; }
        public System.Collections.Generic.Dictionary<string, GameAssistRank> Ranks { get; set; }
    }

    public sealed class GameAssistTableRows
    {
        public int PerPage { get; set; }
        public int Y { get; set; }
        public int Height { get; set; }
    }

    public sealed class GameAssistTableColumn
    {
        public int X { get; set; }
        public int W { get; set; }
        // Each y, M, d, H, m and s represents one digit. Separators are literal.
        public string Format { get; set; }
        // Limit ink height to reject names wrapping onto a second line.
        public int[] InkHeight { get; set; }
    }

    public sealed class GameAssistTableCell
    {
        public const string FormatNumber = "n", FormatNumberOfTotal = "n/m";

        public int X { get; set; }
        public int Y { get; set; }
        public int W { get; set; }
        public int H { get; set; }
        /// <summary>For the page number: "n" (3) or "n/m" (3/12).</summary>
        public string Format { get; set; }
    }

    // OpenCV hue spans 0–179 and saturation spans 0–255.
    public sealed class GameAssistRank
    {
        public int[] Hue { get; set; }
        public int MinSat { get; set; }
        public int? MaxSat { get; set; }
    }

    public sealed class GameAssistPulls
    {
        public string Top { get; set; }
        public string Next { get; set; }
        /// <summary>The pull on which a top row is certain: that many rows without one are refused.</summary>
        public int TopRunMax { get; set; }
        public int NextRunMax { get; set; }
        /// <summary>How many rows one pull can add (1 and 10): rows that share a time come in these sizes.</summary>
        public int[] GroupSizes { get; set; }
    }

    // Choices use canvas pixels from a window edge and only measured aspect ratios.
    public sealed class GameAnswers
    {
        public GameAssistCanvas Canvas { get; set; }
        public GameAssistBox Box { get; set; }
        /// <summary>Dialogue-graph roles that mark an option, compared exactly; null when the game's data marks none.</summary>
        public string[] OptionRoles { get; set; }
        public GameAnswersInk Ink { get; set; }
        /// <summary>Canvas pixels from the top of an option's text box up to the top of its panel.</summary>
        public int PillPad { get; set; }
        public GameAssistChecked Checked { get; set; }
    }

    public sealed class GameStudy
    {
        // This graph role identifies player replies for lessons.
        // OptionRoles controls on-screen choice translation separately.
        public string PlayerRole { get; set; }
        // Lessons succeeded in 85–89% of sessions at 150 lines and 92% at 100 lines in Genshin.
        public int NoticeLines { get; set; } = 150;
    }

    public sealed class GameAnswersInk
    {
        /// <summary>Brightness (0-255) a letter's stroke is above; the option panel stays below it.</summary>
        public int Level { get; set; }
        /// <summary>One line of option text, tallest letter to descender, in canvas pixels (not the line pitch).</summary>
        public int LineHeight { get; set; }
    }

    public sealed class GameStaminaDigits
    {
        public double Width { get; set; }
        // Measure the start offset in icon heights.
        // Right-aligned numbers shift as their length changes.
        public double MaxStart { get; set; }
        /// <summary>A pixel is ink at this share of the brightest pixel in the strip beside the icon.</summary>
        public double InkLevel { get; set; }
        /// <summary>The widest gap inside the number, in digit heights; a wider one ends it (the "+" button).</summary>
        public double MaxGap { get; set; }
    }
}
