using System;
using System.Collections.Generic;
using System.Linq;

namespace GI_Subtitles.Services.Usage;

public enum UsageGame { None, Optional, Required }

public sealed class UsageItem
{
    internal UsageItem(int index, string e, string word, UsageGame game) { Index = index; Event = e; Word = word; Game = game; }

    internal int Index { get; }
    public string Event { get; }
    public string Word { get; }
    public UsageGame Game { get; }
}

// Only count fixed events and labels allowed by contracts/api/license-heartbeat-request.schema.json and backend/src/lib/app-usage.ts.
// Update the server and contract first, and the privacy policy for new kinds of data.
public static class UsageItems
{
    private static readonly List<UsageItem> Items = new();

    public static readonly UsageItem PlaySeconds = One("play_seconds", UsageGame.Required);
    public static readonly UsageItem LinesShown = One("lines_shown", UsageGame.Required);
    public static readonly UsageItem StartOk = One("start_ok", UsageGame.Required);

    public static readonly UsageItem BlockedLicence = One("start_blocked", UsageGame.Required, "licence");
    public static readonly UsageItem BlockedSync = One("start_blocked", UsageGame.Required, "sync");
    public static readonly UsageItem BlockedEngine = One("start_blocked", UsageGame.Required, "engine");
    public static readonly UsageItem BlockedMatcher = One("start_blocked", UsageGame.Required, "matcher");
    public static readonly UsageItem BlockedRegion = One("start_blocked", UsageGame.Required, "region");
    public static readonly UsageItem BlockedNoGame = One("start_blocked", UsageGame.Required, "game_not_running");
    public static readonly UsageItem BlockedDisplayTip = One("start_blocked", UsageGame.Required, "display_tip");
    public static readonly UsageItem BlockedOverlay = One("start_blocked", UsageGame.Required, "overlay_in_region");

    public static readonly UsageItem QuickTranslateNew = One("quick_translate", UsageGame.Required, "new");
    public static readonly UsageItem QuickTranslateAgain = One("quick_translate", UsageGame.Required, "again");

    public static readonly UsageItem AppDay = One("app_day", UsageGame.None);
    public static readonly UsageItem UiEnglish = One("ui_lang", UsageGame.None, "en");
    public static readonly UsageItem UiPolish = One("ui_lang", UsageGame.None, "pl");

    public static readonly UsageItem ReaderGpu = One("reader", UsageGame.None, "gpu");
    public static readonly UsageItem ReaderCpu = One("reader", UsageGame.None, "cpu");
    public static readonly UsageItem ReaderCpuAfterGpu = One("reader", UsageGame.None, "cpu_after_gpu_failed");
    public static readonly UsageItem ReaderQuarantined = One("reader", UsageGame.None, "quarantined");
    public static readonly UsageItem ReaderTimeout = One("reader_problem", UsageGame.None, "timeout");
    public static readonly UsageItem ReaderDeviceLost = One("reader_problem", UsageGame.None, "device_lost");
    public static readonly UsageItem ReaderNoRuntime = One("reader_problem", UsageGame.None, "runtime_unavailable");
    public static readonly UsageItem SyncFailed = One("sync_failed", UsageGame.None);

    public static readonly UsageItem AutostartOn = One("setting_on", UsageGame.None, "autostart");
    public static readonly UsageItem CrashReportsOn = One("setting_on", UsageGame.None, "crash_reports");
    public static readonly UsageItem ShowInRecordingsOn = One("setting_on", UsageGame.None, "show_in_recordings");
    public static readonly UsageItem OverlayMarkOn = One("setting_on", UsageGame.None, "overlay_mark");

    public static readonly UsageItem UpdateOffered = One("update", UsageGame.None, "offered");
    public static readonly UsageItem UpdateInstalled = One("update", UsageGame.None, "installed");
    public static readonly UsageItem UpdateSkipped = One("update", UsageGame.None, "skipped");

    /// <summary>First-run steps: only for an install whose setup was run with the counts switched on, each once.</summary>
    public static readonly UsageItem FirstRunEula = One("first_run", UsageGame.Optional, "eula");
    public static readonly UsageItem FirstRunSignedIn = One("first_run", UsageGame.Optional, "signed_in");
    public static readonly UsageItem FirstRunPack = One("first_run", UsageGame.Optional, "pack");
    public static readonly UsageItem FirstRunRegion = One("first_run", UsageGame.Optional, "region");
    public static readonly UsageItem FirstRunLine = One("first_run", UsageGame.Optional, "line");

    public static readonly UsageItem HideToggle = One("hide_toggle", UsageGame.Optional);
    public static readonly UsageItem ForceRead = One("force_read", UsageGame.Optional);
    public static readonly UsageItem FrameSheet = One("frame_sheet", UsageGame.Optional);
    public static readonly UsageItem RegionSelect = One("region_select", UsageGame.Optional);
    public static readonly UsageItem FixOpen = One("fix_open", UsageGame.Optional);
    public static readonly UsageItem FixSent = One("fix_sent", UsageGame.Optional);
    public static readonly UsageItem CharactersOpen = One("characters_open", UsageGame.Optional);
    public static readonly UsageItem CharacterView = One("character_view", UsageGame.Optional);
    public static readonly UsageItem CodesOpen = One("codes_open", UsageGame.Optional);
    public static readonly UsageItem CodeUsed = One("code_used", UsageGame.Optional);
    public static readonly UsageItem LinkLibrary = One("start_link", UsageGame.Optional, "library");
    public static readonly UsageItem LinkQuests = One("start_link", UsageGame.Optional, "quests");
    public static readonly UsageItem LinkBuilds = One("start_link", UsageGame.Optional, "builds");
    public static readonly UsageItem LinkEndgame = One("start_link", UsageGame.Optional, "endgame");
    public static readonly UsageItem LinkTierList = One("start_link", UsageGame.Optional, "tier_list");
    public static readonly UsageItem LinkGuess = One("start_link", UsageGame.Optional, "guess");
    public static readonly UsageItem LinkBanners = One("start_link", UsageGame.Optional, "banners");
    public static readonly UsageItem LinkTools = One("start_link", UsageGame.Optional, "tools");
    public static readonly UsageItem LinkCharacters = One("start_link", UsageGame.Optional, "characters");
    public static readonly UsageItem LinkOther = One("start_link", UsageGame.Optional, "other");
    public static readonly UsageItem BuildCard = One("build_card", UsageGame.Optional);
    public static readonly UsageItem FarmCard = One("farm_card", UsageGame.Optional);
    public static readonly UsageItem GuideScan = One("guide_scan", UsageGame.Optional);
    public static readonly UsageItem StyleChange = One("style_change", UsageGame.Optional);
    public static readonly UsageItem SettingsOpen = One("settings_open", UsageGame.Optional);

    public static readonly UsageItem SlowPcHint = One("slow_pc_notice", UsageGame.Optional, "hint");
    public static readonly UsageItem SlowPcCannotKeepUp = One("slow_pc_notice", UsageGame.Optional, "cannot_keep_up");

    private static readonly (int Gb, UsageItem Item)[] Memory =
        new[] { 4, 8, 16, 32, 64 }.Select(gb => (gb, One("pc_memory", UsageGame.None, gb.ToString()))).ToArray();
    private static readonly UsageItem Cores4 = One("pc_cores", UsageGame.None, "4");
    private static readonly UsageItem Cores8 = One("pc_cores", UsageGame.None, "8");
    private static readonly UsageItem Cores16 = One("pc_cores", UsageGame.None, "16");
    private static readonly UsageItem CoresMore = One("pc_cores", UsageGame.None, "more");
    private static readonly UsageItem SpeedFast = One("read_speed", UsageGame.Optional, "fast");
    private static readonly UsageItem SpeedFine = One("read_speed", UsageGame.Optional, "fine");
    private static readonly UsageItem SpeedSlow = One("read_speed", UsageGame.Optional, "slow");
    private static readonly UsageItem SpeedTooSlow = One("read_speed", UsageGame.Optional, "too_slow");

    public static IReadOnlyList<UsageItem> All => Items;

    /// <summary>Installed memory as the nearest size on the list; null when Windows did not say.</summary>
    public static UsageItem PcMemory(ulong bytes)
    {
        if (bytes == 0) return null;
        double gb = bytes / (1024.0 * 1024 * 1024);
        return Memory.MinBy(m => Math.Abs(m.Gb - gb)).Item;
    }

    public static UsageItem PcCores(int logicalCores) => logicalCores switch
    {
        <= 0 => null,
        <= 4 => Cores4,
        <= 8 => Cores8,
        <= 16 => Cores16,
        _ => CoresMore,
    };

    public static UsageItem ReadSpeed(double medianMs) => medianMs switch
    {
        < 400 => SpeedFast,
        < 800 => SpeedFine,
        < 1500 => SpeedSlow,
        _ => SpeedTooSlow,
    };

    private static UsageItem One(string e, UsageGame game, string word = null)
    {
        var item = new UsageItem(Items.Count, e, word, game);
        Items.Add(item);
        return item;
    }
}
