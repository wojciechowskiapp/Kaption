# Kaption

> **Windows development snapshot.** This branch contains the new subtitle options and the startup fix for systems that blocked Lucene.Net. Local builds use the source tree’s fallback version and are unsigned. For the current installer, see [Releases](https://github.com/wojciechowskiapp/Kaption/releases/latest).

**Kaption shows a translation over a game's dialogue as you play. It reads each line from the screen, finds it in the game's own script and shows the translation prepared for that line.** The app is not tied to one game: a game is a data file that says where its dialogue sits, and a translation is a subtitle pack keyed to the game's own lines, delivered by a server. Today Kaption's server serves Polish for Genshin Impact, Honkai: Star Rail, Zenless Zone Zero, Wuthering Waves and Arknights: Endfield, and more games can follow. A free Windows app, in open beta.

[![Download for Windows](https://img.shields.io/badge/Download_for_Windows-free-2563eb?style=for-the-badge)](https://files.kaption.one/releases/stable/Kaption-stable-Setup.exe)
[![Questions? Join the Discord](https://img.shields.io/badge/Questions%3F-Join_the_Discord-5865F2?style=for-the-badge&logo=discord&logoColor=white)](https://discord.gg/zUAbXEZktw)

![A Polish subtitle from Kaption over a Genshin Impact dialogue](./docs/screenshots/hero-dialog.jpg)

**Po polsku:** Kaption wyświetla polskie napisy nad dialogami w Genshin Impact, Honkai: Star Rail, Zenless Zone Zero, Wuthering Waves i Arknights: Endfield. To darmowa aplikacja na Windowsa, na razie w otwartej becie. Pobierz ją z [kaption.one/pl](https://kaption.one/pl/?src=github), a pytania zadawaj na [Discordzie](https://discord.gg/zUAbXEZktw).

**To play with it:** set the game's text to English and sign in once in the app with a free account (Google or Discord). Kaption downloads the Polish subtitles for your game, updates them after each game patch and starts by itself when the game is on screen. It never touches the game's files or memory. More at [kaption.one](https://kaption.one/?src=github).

[![CI](https://github.com/wojciechowskiapp/Kaption/actions/workflows/ci.yml/badge.svg)](https://github.com/wojciechowskiapp/Kaption/actions/workflows/ci.yml)
[![CodeQL](https://github.com/wojciechowskiapp/Kaption/actions/workflows/codeql.yml/badge.svg)](https://github.com/wojciechowskiapp/Kaption/actions/workflows/codeql.yml)
[![License: AGPL-3.0 OR Commercial](https://img.shields.io/badge/license-AGPL--3.0%20OR%20Commercial-blue.svg)](./LICENSE)

## How it works

<p align="center">
  <a href="https://www.youtube.com/watch?v=rsByQMuYKKw"><img src="https://i.ytimg.com/vi/rsByQMuYKKw/maxresdefault.jpg" width="520" alt="Watch the film on YouTube. The same frame before and after filtering for dialogue."></a>
  <br>
  <strong><a href="https://www.youtube.com/watch?v=rsByQMuYKKw">I Taught My Computer to Read Games</a></strong>
  <br>
  <sub>Woot In Prod · 27:52 · English audio · English and Polish subtitles</sub>
</p>

The film follows one line of dialogue from the screen to the subtitle. Jump to [reading pixels with OCR](https://www.youtube.com/watch?v=rsByQMuYKKw&t=369s), [searching half a million lines](https://www.youtube.com/watch?v=rsByQMuYKKw&t=822s) or [the bug that made Kaption read its own subtitles](https://www.youtube.com/watch?v=rsByQMuYKKw&t=1221s).

For subtitles, Kaption looks only at the part of the screen where the game shows dialogue, and does everything on your PC. How often it looks is set per game:

```mermaid
%%{init: {"flowchart": {"wrappingWidth": 240}}}%%
flowchart TB
    subgraph read ["1. Read the screen"]
        direction LR
        A["Capture the dialogue area<br/>every 60 to 100 ms"] --> B["Wait for the text to settle<br/>2 matching frames"] --> C["Read the text on your PC<br/>graphics card or processor"]
    end
    subgraph show ["2. Match and show"]
        direction LR
        D["Split the speaker's name<br/>from the line"] --> E["Find the game's own line<br/>even with misread letters"] --> F["Show its translation<br/>redrawn every 150 ms"]
    end
    read --> show
```

- **The line you see is the game's own line.** Kaption never translates while you play. It finds the exact line in the game's text and shows the translation made for it, so the subtitle matches what the character said and its wording is the same every time and across a quest.
- **Nothing in the game is touched.** Kaption never reads or changes the game's files or memory, never injects anything into it and never sends it input. It finds the game by its window and reads only what Windows shows on screen.
- **Screen images stay on your PC.** Crash reports stay off unless you turn them on, and [docs/PRIVACY.md](./docs/PRIVACY.md) lists what the app sends and when.
- **It never reads its own subtitle:** its windows are blacked out of every frame before the frame is read.

The full walk-through for developers, with the matcher's stages, the timers and the threads: [docs/ARCHITECTURE.md](./docs/ARCHITECTURE.md).

## See it

<table>
  <tr>
    <td width="50%" valign="top">
      <img src="./docs/screenshots/in-game-hint-card.webp" alt="Honkai: Star Rail dialogue with the Polish line above the English one, and a small Kaption card in the top right corner listing the shortcuts">
      <br><sub>In the game: the Polish line sits above the dialogue. A small card lists the shortcuts and, when no line appears, says why.</sub>
    </td>
    <td width="50%" valign="top">
      <img src="./docs/screenshots/app-home.png" alt="Kaption's Home page saying Waiting for the game, with the subtitle packs and the shortcuts below">
      <br><sub>Home, waiting for the game. Kaption starts translating by itself once the game is on screen.</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" valign="top">
      <img src="./docs/screenshots/app-dialogue-frame.webp" alt="Game and subtitles page with the Dialogue frame card: a preview of the game with the frame around the dialogue, set automatically">
      <br><sub>The dialogue frame is found automatically and follows the game's window. You can still mark it by hand.</sub>
    </td>
    <td width="50%" valign="top">
      <img src="./docs/screenshots/app-fix-this-line.png" alt="The Fix this line window with the English line, the current Polish translation and a box for your own version">
      <br><sub>Ctrl+Shift+E fixes the last line. Your version shows at once and goes to other players after review.</sub>
    </td>
  </tr>
</table>

<sub>The app pictures are Kaption's own windows, rendered by its test suite in November 2026 (`GuideShotTests`, `HintCardRenderTests` and `CommunityFixWindowShotTests` in `GI-Test/`), while Arknights: Endfield was still in beta, so it is not in their lists. The in-game picture puts the card, rendered the same way, on a capture of Honkai: Star Rail with Kaption running.</sub>

## How it compares

Tools that translate a game as you play usually send each line to a translation service, or to a model on your PC, the moment it appears. Kaption looks the line up instead. Here it is next to four tools people use for this, as each project describes itself on its own page (read in December 2026):

| Tool | Gets the text from | The translation comes from | You need | Made for | Licence |
|---|---|---|---|---|---|
| **Kaption** | the screen: the dialogue area for subtitles, an area you select for Ctrl+Q | a translation prepared for that line of the game's script, downloaded as a pack | a free account; the game's text in English (Japanese is also offered for Genshin Impact and Honkai: Star Rail) | any game that shows its dialogue as text, given a manifest, its script and a pack (a dialogue layout none of its speaker rules handles needs code); five are served today | AGPL-3.0 or commercial |
| [Translumo](https://github.com/ramjke/Translumo) | the screen (Windows OCR, EasyOCR) | machine translation as the line appears: Google Translate, DeepL or Yandex | nothing for Google; an API key for DeepL or Yandex; an Nvidia GPU for EasyOCR | "PC games, but works anywhere on the screen with any application" | Apache-2.0 |
| [LunaTranslator](https://github.com/HIllya51/LunaTranslator) | mainly a hook injected into the game's process; also the screen, and games in an emulator | "almost all translation engines, including large language model translation, offline translation" | pick the game's process and its line of text; an API key for online language models | visual novels; NS, PSP, PSV and PS2 games in an emulator | GPL-3.0 |
| [Textractor](https://github.com/Artikash/Textractor) | a hook it injects into the game's process | none built in: extensions send the text to Google, Bing or DeepL | attach it to the game's process; a hook code for engines it does not hook by itself | video games and visual novels, on Windows 7 or later and Wine | GPL-3.0 |
| [XUnity.AutoTranslator](https://github.com/bbepis/XUnity.AutoTranslator) | a plugin installed into the game | online machine translation (some services need a key), translators from other projects, or translation files you write | the plugin in the game's folder (BepInEx, MelonLoader or its own patcher) | games built on Unity | MIT |

**Where Kaption is different.** It never translates while you play: it finds the exact line in the game's script and shows a translation prepared for that line, so the wording is the same every time and across a quest. It reads only the screen: nothing is injected into the game and nothing is installed in its folder. (Translumo reads only the screen too, and XUnity.AutoTranslator can also use translation files written by hand.)

**Where the others are stronger.** They need no prepared script and no pack, and they work on almost any game in their range and in many language pairs at once, so a new game costs them nothing (whether they need a network or an API key depends on the translation engine you pick). For Kaption a new game costs a manifest, the game's script and a translation prepared for its lines, served from a server: that is the price of showing a prepared translation of the exact line.

## Games and languages

This repository is the client, and it is not tied to any game: it reads a game's manifest, reads the screen, finds the line and shows the subtitle. A server signs the player in and delivers the subtitle packs, and for three of today's games the game's text too (for Genshin Impact and Honkai: Star Rail the client downloads the text itself, from Dimbreath's public game data). The client talks to the server that `ApiUrl` names ([docs/CONFIG.md](./docs/CONFIG.md)), Kaption's own unless you change it.

### Served today

Kaption's server serves Polish subtitle packs for five games, for players who keep the game's text in English:

| Game | Publisher | Polish | Data file |
|---|---|---|---|
| Genshin Impact | HoYoverse | Live | [`genshin.json`](./games/genshin.json) |
| Honkai: Star Rail | HoYoverse | Live | [`starrail.json`](./games/starrail.json) |
| Zenless Zone Zero | HoYoverse | Live | [`zzz.json`](./games/zzz.json) |
| Wuthering Waves | Kuro Games | Live | [`wuwa.json`](./games/wuwa.json) |
| Arknights: Endfield | GRYPHLINE | Live | [`endfield.json`](./games/endfield.json) |

In Arknights: Endfield, conversations, story scenes and radio calls are translated; the dialogue choices are not yet.

### What may come next

The site runs a vote for the next game. Its list today: Where Winds Meet, Path of Exile 2, Yakuza / Like a Dragon, Neverness to Everness, Umamusume: Pretty Derby, Limbus Company and Final Fantasy XIV ([`games/candidates.json`](./games/candidates.json)). Nothing on that list is promised or dated; [vote for the game you want](https://kaption.one/supported-games/#next-game). A candidate becomes a served game the way *Add a game* below describes: a manifest on the client, the game's text and a pack on the server. The engine suits a game that draws its dialogue as text in a steady place on screen and whose lines exist as a script it can match against; this README does not say which candidates meet that.

### Add a game

A new game needs both halves. On the client: a manifest, `games/<id>.json` (how to find the game, where its dialogue box sits, which rule splits the speaker's name from the line), the game's name in the two string files, and a build to try it; the code asks a manifest's flags, never the game's name. On the server: the game's dialogue text in the language players read it in, and a subtitle pack keyed to the same lines. [games/README.md](./games/README.md#bring-a-game-to-kaption) walks through it in a few steps.

The client takes its packs from the server it signs in to, so a new game is served one of two ways:

- **With us.** You bring the manifest and say where the game's text comes from; we try the game with you and, if it works, Kaption's server serves its pack. Open a [feature request](https://github.com/wojciechowskiapp/Kaption/issues/new?template=feature.yml) or come to the [Discord](https://discord.gg/zUAbXEZktw). We can't promise a date, or that every game fits.
- **From your own server.** A fork sets `ApiUrl` and answers the calls the client makes, all in `Services/Network/KaptionApiClient.cs`. That server is not in this repository.

### Another language

- **The language the game shows.** The matcher is tuned for English: it compares letters and digits in 4-character pieces, with a spelling index and a table of typical misreads (`OptimizedMatcher.cs`, `SymSpellIndex.cs` and `OcrWeightedDistance.cs` in `Services/Translation/`). Any other language goes through a plainer path: 2-character pieces, spaces ignored. The settings offer English and Japanese, and the app can download Japanese game text only for Genshin Impact and Honkai: Star Rail.
- **The language of the subtitle.** Nothing in the matching depends on it: a pack maps the game's line ids to lines in any language, and the packs list on the Game and subtitles page shows the packs the server has for your game (the choice is `Output` in [docs/CONFIG.md](./docs/CONFIG.md)). Polish is what Kaption's server serves today.
- **Kaption's own windows** are in English and Polish (`GI-Subtitles/Resources/Strings.en-US.xaml` and `Strings.pl-PL.xaml`). A third language is a third strings file plus the few places that list the two, such as `Views/Shell/UiLanguage.cs` and `App.xaml.cs`.

## Install

1. Download **[Kaption-stable-Setup.exe](https://files.kaption.one/releases/stable/Kaption-stable-Setup.exe)** or get the portable ZIP from [GitHub Releases](https://github.com/wojciechowskiapp/Kaption/releases). Before opening the installer, compare its SHA-256 with **Verify** for the same version. If that release lists a Windows publisher, [check the digital signature](https://kaption.one/security/#verify) too. Stop if the expected signature is missing, invalid or the details differ.
2. Set the game to **Borderless** or **Windowed** (in exclusive full screen the subtitles flicker) and its text language to **English**.
3. Kaption's setup asks for your game, signs you in and downloads the subtitles. After that it starts by itself whenever the game is on screen.

The installer brings the .NET runtime with it, and Kaption updates itself.

**Requirements**

- Windows 10 version 2004 or later (or Windows 11), 64-bit
- A 64-bit processor with SSE4.2 (from about 2009 on); one with AVX2 (from about 2013 on, nearly every gaming PC) starts Kaption faster
- A DirectX 12 graphics card is recommended; without one, reading runs on the processor, more slowly
- About 500 MB of disk space for the subtitle packs

<details>
<summary>An older processor</summary>

Older processors with SSE4.2 but no AVX2 (Intel Core 1st to 3rd generation, AMD FX, Pentium, Celeron and Atom chips sold until about 2021) run Kaption but start it more slowly. Processors without SSE4.2 (Intel Core 2, AMD Phenom and Athlon II, the oldest Pentium, Celeron and Atom chips) cannot run versions after 2.6.0, which is built on .NET 10. On such a PC, install [Kaption-2.6.0-Setup.exe](https://github.com/wojciechowskiapp/Kaption/releases/download/v2.6.0/Kaption-2.6.0-Setup.exe) (from the [2.6.0 release](https://github.com/wojciechowskiapp/Kaption/releases/tag/v2.6.0); the big link at the top of that page gets the newest version, which won't run there), and don't install the updates it offers.

</details>

## What's in the app

<img src="./docs/screenshots/app-subtitle-style-light.webp" width="760" alt="Kaption's Subtitle style page in the light theme, with the quick translate popup preview and the theme and language settings">

- **Auto-start:** Kaption starts translating when the game is on screen and stops when you close it.
- **Subtitles you can read:** a clear typeface that stays readable over bright scenes, three looks to choose from on the Subtitle style page, with a true-scale preview.
- **Ctrl+Q quick translate:** select any panel in the game and read it in Polish.
- **Characters:** skills, builds and materials for every character in Genshin Impact, Honkai: Star Rail and Zenless Zone Zero, with game terms in English and the Polish next to them.
- **Ctrl+Shift+E fixes a line:** your version replaces it on your PC at once and goes to the community for review.
- **English or Polish, dark or light:** the app follows your Windows theme unless you pick one.

## Build from source

You need Windows 10 or 11 (64-bit) and the [.NET 11 SDK](https://dotnet.microsoft.com/download), 11.0.100 or newer. `global.json` picks the newest installed 11.0 SDK and never a preview. NuGet restores everything else, ONNX Runtime, DirectML and OpenCV included; Visual Studio is optional.

```
git clone https://github.com/wojciechowskiapp/Kaption.git
cd Kaption
dotnet build GI-Subtitles.sln -c Release
```

The app lands in `GI-Subtitles\bin\Release\Kaption.exe`. A build from source talks to the same server as the released app (`ApiUrl` in [docs/CONFIG.md](./docs/CONFIG.md), which lists every setting a fork may want to change). It has no crash-reporting address built in. If you share a fork, please give it its own name and icon.

## Run the tests

```
dotnet test GI-Test/GI-Test.csproj -c Debug
```

About 2,600 tests run in about five minutes. Expect **0 failed** and about 48 skipped. The skipped ones need files that are not in this repository (the website's data and its API contracts, recorded game footage and game text), a graphics card switched on for tests, or are picture renders you turn on yourself. One class at a time:

```
dotnet test GI-Test/GI-Test.csproj -c Debug --filter "FullyQualifiedName~MatcherExactMatchTests"
```

## Project layout

| Path | What's in it |
|---|---|
| `GI-Subtitles/` | The app, built as `Kaption.exe`: `Views/` for windows and pages, `Services/` for capture, reading, matching, the overlay, sign-in and updates, `Resources/` for the English and Polish strings. The folder keeps the name of the project Kaption grew out of. |
| `PaddleOCRSharp/` | Runs the text-detection and recognition models on ONNX Runtime; the five model files are in `inference/`. |
| `Screenshot/` | Screen capture helpers and the window where you mark an area by hand. |
| `GI-Test/` | The MSTest suite. |
| `games/` | One manifest per game, with its schema. |
| `docs/` | [Architecture](./docs/ARCHITECTURE.md), [settings](./docs/CONFIG.md), [privacy](./docs/PRIVACY.md) and these pictures. |

## How this repository is developed

Kaption is built in a private repository, together with the website, the server the app signs in to and the tools that prepare the subtitle packs. This repository is the public copy of the desktop app's source:

- **One commit per released version.** When a version ships, the release copies the app's source here as one commit named after it, such as `Kaption 2.6.3: The dialogue frame sets itself, a hint card in the game`, tags it `v2.6.3` and attaches the installer and a portable zip to the [GitHub release](https://github.com/wojciechowskiapp/Kaption/releases). The code here is always the code of a released version, and [CHANGELOG.md](./CHANGELOG.md) says what each version brought.
- **Between versions** only small fixes to the documentation or the tests land here, like the one that brought this README.
- **Not here:** the website, the server, the translation tools and the subtitle packs themselves.
- **CI** builds the solution and runs the tests on every push and pull request, and CodeQL scans the code every week.
- **Issues and pull requests are read.** The next release replaces this branch, so a pull request is not merged here directly. If we take your change, we apply it in the private repository and it ships with the next version. For anything bigger than a small fix, open an issue first. The [contributing guide](./.github/CONTRIBUTING.md) covers building and finding your way around the code.

## Help and contact

- **Questions, ideas, or a chat with other players:** the [Kaption Discord](https://discord.gg/zUAbXEZktw).
- **First setup:** the [setup guide](https://kaption.one/setup-guide/) and the [FAQ](https://kaption.one/faq/).
- **A wrong Polish line in a game:** press **Ctrl+Shift+E** while Kaption runs and fix the last line you saw.
- **Something in the app is broken:** [open a bug report](https://github.com/wojciechowskiapp/Kaption/issues/new/choose). To share your logs privately instead, use **Help › Report a problem** in Kaption and email the file it makes to the address on [kaption.one/contact](https://kaption.one/contact/), never in a Discord channel.
- **A security problem:** [report it privately](https://github.com/wojciechowskiapp/Kaption/security/advisories/new), never in a public issue.
- **Anything else** (press, rights, your account): [kaption.one/contact](https://kaption.one/contact/).

## Licence

Kaption is dual-licensed under [AGPL-3.0](./LICENSE-AGPL) or a [commercial licence](./LICENSE-COMMERCIAL); [LICENSE](./LICENSE) explains which applies. Third-party components and their licences are listed in [THIRD_PARTY_LICENSES.txt](./THIRD_PARTY_LICENSES.txt).

## Credits

Kaption began as a fork of [qew21/Genshin-Subtitles](https://github.com/qew21/Genshin-Subtitles) (Apache-2.0), where the idea of reading the dialogue and looking it up in the game's text came from. Lines from Genshin Impact, Honkai: Star Rail and Zenless Zone Zero are matched against game data maintained by [Dimbreath](https://www.patreon.com/c/dimbreath/posts): [AnimeGameData2](https://gitlab.com/Dimbreath/animegamedata2), [turnbasedgamedata](https://gitlab.com/Dimbreath/turnbasedgamedata) and [ZenlessData](https://git.mero.moe/dimbreath/ZenlessData). If that work helps you too, please support it. Kaption is built on PaddleOCR, ONNX Runtime, OpenCV, Velopack, Lucene.NET and Sentry.

Kaption is independent and not affiliated with HoYoverse, Cognosphere, miHoYo, Kuro Games or GRYPHLINE.
