# How Kaption works

This page is for developers who want to read or change the code. It follows one line of dialogue from the game's
window to the Polish subtitle, then covers the timing, the per-game data, the threads and where to start reading.
For building and running the tests, see the [README](../README.md#build-and-test).

Read [what deserves an automated test](#what-deserves-an-automated-test) before adding coverage.
The website can publish guides and tools for any game. The Windows app has its own list of supported games and verified subtitle packs.

Kaption is a .NET 11 WPF app for 64-bit Windows. The solution has four projects:

| Project | What it is |
|---|---|
| `GI-Subtitles` | The app itself, built as `Kaption.exe`. The folder and the `GI_Subtitles` namespace keep the name of the project Kaption grew out of. |
| `PaddleOCRSharp` | A wrapper that runs the PaddleOCR text-detection and recognition models on ONNX Runtime, on the graphics card through DirectML or on the processor. |
| `Screenshot` | Screen capture helpers and the window where you mark an area by hand. |
| `GI-Test` | The MSTest suite. |

Each supported game is described by one data file in [`games/`](../games/README.md).

## One line, from the screen to the subtitle

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 240}}}%%
flowchart TB
    subgraph capture ["1. Capture (UI thread, every tick)"]
        direction LR
        A["Capture the dialogue area<br/>DXGI, GDI as the fallback"] --> B["Black out Kaption's windows<br/>so it never reads its own line"] --> C["Change check at threshold 220<br/>the text has to hold still"]
    end
    subgraph read ["2. Read (worker thread, one at a time)"]
        direction LR
        D["Detect and recognise the text<br/>graphics card or processor"] --> E["Split the speaker's name<br/>a rule per game, from its manifest"]
    end
    subgraph show ["3. Match and draw (UI thread)"]
        direction LR
        F["Find the game's own line<br/>SymSpell, 4-gram candidates,<br/>a distance that knows misreads"] --> G["Place the Polish line<br/>and draw it in the overlay"]
    end
    capture --> read --> show
```

1. **Capture** (`Services/Capture/`). `DxgiScreenCapture` copies the dialogue area from the desktop picture through
   DXGI Desktop Duplication; `GdiScreenCapture` takes over where DXGI is not available. The area is set automatically
   for the game's window, or by hand.
2. **Kaption's own windows are blacked out** (`OverlayMask`) before anything reads the frame, including where the
   subtitle panel was at the previous read, so a panel that just moved or faded is covered too. See
   [Kaption never reads its own line](#kaption-never-reads-its-own-line).
3. **Change check** (`Services/OCR/ImageProcessor.cs`, `OcrTriggerGate`). The frame is turned into a black and white
   copy at a brightness threshold of 220, where the game's light text stands out. Text that types itself out letter by
   letter changes every frame, so a read starts only once the copy has held still for a set number of frames (2 for
   every game today), or when the frame has differed from the last read for longer than the game's limit.
4. **Reading** (`PaddleOCRSharp/`, `Services/OCR/`). The text-detection model finds the text boxes and the recognition
   model reads them, on the graphics card when it reads correctly there, otherwise on the processor. The five model
   files are in `PaddleOCRSharp/inference/`.
5. **Speaker name or dialogue** (`Services/OCR/Classification/`). Each game shows the speaker differently, so
   `TextBlockClassifierFactory` picks one of three classifiers from the game's manifest flags: the accent colour of
   the name (Genshin Impact, Honkai: Star Rail), the layout of the boxes (Zenless Zone Zero, Arknights: Endfield), or
   the top row of the centred column (Wuthering Waves). For Genshin Impact, a read whose dialogue boxes are almost
   dark (a fading line) counts as empty (`OcrReadEvidence`).
6. **Matching** (`Services/Translation/OptimizedMatcher.cs`). The read text is looked up among every English line of
   the game, so the Polish line shown is the translation of the game's own line, never a guess:
   - **Stage 0:** a SymSpell index returns a complete line within 2 edits at once.
   - **Stage 1:** otherwise, FNV-1a hashes of the text's 4-character pieces (2-character for other source languages)
     select the candidate lines.
   - **Stage 2:** each candidate is scored with a Levenshtein distance weighted for typical misreads, such as `l` and
     `1` or `0` and `o` (`OcrWeightedDistance`).
   - **Stage 3:** the best candidate is accepted for English only when one letter in five at most is misread, or three
     in twenty when the line goes on after the text. Without that limit a line the pack does not hold would show its
     nearest neighbour. A line with the player's name in it keeps the wider limit of `max(5, 0.4 × length)`. A line that
     is still typing out is matched only when exactly one line continues it.

   Then `SubtitleResolver` decides what to show. For Genshin Impact it also wants evidence that the text is dialogue (a
   known next line in the dialogue graph, or a known speaker saying something that reads as speech); anything else is
   not painted.
7. **Layout and drawing** (`Services/Rendering/`). `DefaultSubtitleLayoutEngine` puts the panel above or below the
   game's dialogue inside a safe zone, shrinks long lines to fit and keeps the panel within the screen's bounds at
   its DPI. The overlay is a transparent WPF window with outlined text and fades.

The index is built in memory at every start, in one to two seconds for half a million lines, and nothing of it is saved to
disk. All lines sit in one block of letters (`LineLetters`), and the index holds only numbers that point into it
(`GramIndex`, `SymSpellIndex`). The subtitles on disk load first; a newer pack from the server takes their place while the
game runs.

## Two timers

- **`OCRTimer`** drives steps 1 to 6. Its interval comes from the game's manifest: every 60 ms, and every 100 ms
  for Arknights: Endfield
  (`desktop.pacing.ocrIntervalMs` in `games/*.json`).
- **`UITimer`** refreshes the subtitle text and its animations on its own rhythm, every 150 ms by default
  (`SubtitleOverlayDefaults.UiRefreshIntervalMs`), so a slow read never stalls the overlay.

The pacing values are measured per game on recorded scenes, which is why they live in the manifests and not in
`Config.json`. `GameOcrTuning` resolves each one: a key you set in `Config.json` wins, then the game's manifest, then
a global default, then the result is clamped to safe bounds. When translation starts, the log says where each value
came from.

## Threads

- Both timers are `DispatcherTimer`s and tick on the UI thread. The capture and the change check run there.
- The read itself (detection, recognition and the speaker split) runs on a worker thread (`TriggerOcrAsync`), one read
  at a time: a tick that finds a read still running skips instead of queueing.
- The result comes back to the UI thread, where `UpdateText` matches it and moves the overlay.
- Loading the text engine and the subtitles, and building the matcher's index, run in the background and report
  progress through `Progress<T>`.
- Shared state uses `volatile` fields, `Interlocked` counters and short `lock`s; settings (`Config`) are thread-safe.

## Games are data

A game is a manifest, [`games/<id>.json`](../games/README.md), checked against
[`games/game.schema.json`](../games/game.schema.json) and embedded into `Kaption.exe`. `Services/Games/` reads it
into `GameRegionProfile`, the one object every part of the app asks about the current game: its process and window
names, where its dialogue sits, its pacing, how it shows speaker names, and which extra checks it needs. Code asks the
profile's capability flags, never `if (game == ...)`, so adding a game or changing one is mostly a data change.

The manifest is the client's half of a game. Matching also needs the game's dialogue text in the language it is played
in and a subtitle pack keyed by the same line ids, and those are the server's half: the text comes from Dimbreath's
public game data (Genshin Impact and Honkai: Star Rail, `GameDataUpdateService`) or from the server, the packs from the
server the app signs in to. [Bring a game to Kaption](../games/README.md#bring-a-game-to-kaption) walks through both.

## Kaption never reads its own line

If the reader saw Kaption's Polish panel, it would try to match it and could loop. Two layers stop that:

1. The overlay asks Windows to keep it out of screen capture (`SetWindowDisplayAffinity` with
   `WDA_EXCLUDEFROMCAPTURE`), unless you turned on *Show subtitles in recordings and streams*. Some Windows versions
   refuse this for a see-through window; `CaptureVisibility` records what Windows answered and the settings say it.
2. Whatever Windows does, `OverlayMask` paints every Kaption window black in each frame before it is read, now and
   where it was at the previous read. Black is below the reader's threshold, so the panel can never be read.

## What Kaption never does

It never reads or changes the game's files or memory, never injects anything into the game's process, and never
sends input to the game. It finds the game by its process and window name and reads only the pixels Windows shows on
screen. Screen images leave your PC only when you attach them to a report; [PRIVACY](./PRIVACY.md) lists everything the app sends and when.

## Subtitle packs and settings

- The Polish subtitles for each game arrive as a pack that Kaption downloads after you sign in and refreshes after
  game patches. Packs on disk are encrypted for your PC; [SECURITY](../.github/SECURITY.md) describes the format.
- Settings live in `%APPDATA%\Kaption\Config.json` and are read with `Config.Get<T>(key, default)`;
  [CONFIG](./CONFIG.md) lists every key.
- The interface is English and Polish. Every string the player sees is a key in
  `GI-Subtitles/Resources/Strings.en-US.xaml` and `Strings.pl-PL.xaml`, and a test checks that both files have the
  same keys.

## What deserves an automated test

**Protect critical behaviour.** Before adding a test, name the player task, business rule or
data guarantee that would break and the consequence of that failure. For example, a player
chooses a team, resumes a puzzle with the same progress or receives the right subtitle.
Access controls, data integrity, accessibility of essential actions and safe updates also qualify.

Extend an existing test at the simplest layer that can catch the failure. Reserve browser tests
for behaviour that depends on the browser. A change to a caption, CSS class, exact spacing or
internal helper should pass without rewriting tests unless that detail is itself the contract.
When a brittle check gets in the way, keep the assertion that protects the outcome and remove
the incidental one. A visual comparison usually covers purely cosmetic changes.

## Where to start reading

| To understand | Open |
|---|---|
| The read loop and both timers | `GI-Subtitles/Views/MainWindow.xaml.cs` (`GetOCR`, `TriggerOcrAsync`, `UpdateText`) |
| Matching | `GI-Subtitles/Services/Translation/OptimizedMatcher.cs`, `SubtitleResolver.cs` |
| Speaker name or dialogue | `GI-Subtitles/Services/OCR/Classification/` |
| Per-game data | `games/genshin.json`, `GI-Subtitles/Services/Games/`, `Services/Detection/GameRegionProfile.cs` |
| Capture and the overlay mask | `GI-Subtitles/Services/Capture/` |
| Placing the subtitle | `GI-Subtitles/Services/Rendering/DefaultSubtitleLayoutEngine.cs` |
| The settings window | `GI-Subtitles/Views/SettingsWindow.xaml` and its partial classes |
| Tests for any of these | `GI-Test/`, named after the class they cover |
