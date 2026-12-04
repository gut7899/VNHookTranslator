# VN Hook Translator (Luna fork)

Translates Japanese visual novels while you play. It hooks the game's text with LunaHook, sends each new line to an AI or machine translator, and either puts the translation back into the game or draws it over the game window.

![The translation drawn in a box over the game](docs/images/overlay-box.png)

## Getting started

1. Download `VNHookTranslator.zip` from [Releases](../../releases) and unzip it anywhere you can write to.
2. Run `VNHookTranslator.exe`. It needs Windows 10/11 x64, .NET Framework 4.8 and the WebView2 runtime (both come with Windows 11).
3. Start your game, then press **Hook game** on the **Live** page and pick the game.
4. Advance the text once in the game. Lines start showing up on the Live page.
5. If nothing is translated, open **Text hooks** and tick the thread that carries the dialogue.

Your settings and translation files are kept in the `data` folder next to the exe.

## Building from source

Needs Visual Studio 2022 or newer (or the Build Tools) for the C# compiler. Then, in PowerShell:

```powershell
.\build.ps1                                       # builds into .\dist
.\build.ps1 -Out .\release\VNHookTranslator -Zip  # release folder plus VNHookTranslator.zip
```

- `src` holds the C# code; `src\ui` holds the interface (HTML, CSS, JS) shown in WebView2.
- `lib\luna` holds the LunaHook binaries and `lib\webview2` the WebView2 DLLs. Use `-LunaDir <folder>` to build with another LunaHook copy.
- The UniDic dictionary for the Learning page is downloaded once by `build.ps1` into `deps\unidic` (46 MB download, about 260 MB unpacked; not in the repository) and copied into `unidic` next to the exe. UniDic is made by the UniDic Consortium and used under its BSD licence (its `BSD` and `COPYING` files ship with it).

## Features

### Welcome

![Welcome page with the Box and Hooking presets](docs/images/welcome.png)

- Shown when the app opens, with everything easing in: where to get started, and two presets. It goes away once you open any other page.
- **Box preset** draws translations in a box over the game (the game never waits). It has an **Include learning mode** switch, which also turns on the Learning page's reading aids in the game.
- **Hooking preset** replaces all the text inside the game.

### Live

![Live page: the line on screen and recent lines](docs/images/live.png)

- Shows the line currently on screen and a list of recent lines with their status (translating, done, failed), original and translation.
- **Hook game / Unhook**, and **Auto-hook**, which reattaches to the last game when it starts.
- Quick switch for **Change text in game**.

### Learning

![Learning page: furigana, word colours, a word card and the explanation of its type](docs/images/learning.png)

!["Apply to game": the overlay box shows the Japanese with furigana and colours; hovering a word shows its card](docs/images/learning-in-game.png)

### AI engine

![AI engine page: main engine, fallback, test and the Claude login](docs/images/engine.png)

- Engines:
  - **Claude** (through the Claude CLI and your Claude plan): pick the model (Haiku, Sonnet, Opus, Fable or any model name) and the thinking effort. Shows login status and plan usage.
  - **AI model via API**: any OpenAI-compatible service. Presets for Ollama, LM Studio and llama.cpp (local, free, offline), Google Gemini, Groq, OpenRouter, or a custom URL. Fetch the model list, set the temperature. Each preset keeps its own key.
  - **DeepL** (free API key, 500,000 characters a month).
  - **Google Translate** (no setup).
  - **Microsoft Translator** (free Azure key, 2 million characters a month).
- AI engines get your game notes and the previous lines as context, DeepL gets the previous lines, Google and Microsoft only the line.

### Translator
- **Translate into** any language.
- **Translate new lines with AI**: untick to only use lines already in the translation file.
- **Context lines**: how many earlier lines (with their translations) are sent along with each new line.
- **Parallel requests**: how many lines are translated at once.

### In-game text

![In-game text page: how translations appear in the game](docs/images/ingame.png)

- **Change text in game**: replaces the game's own text with the translation, or leaves it alone so the game never waits.
- **Overlay**: draws the translation in a click-through box over the game window instead of replacing the game's text.
- **Find the text box automatically**: puts the overlay box right over the game's own text box, and covers the name box with the English name. Works with any engine.
- **Choices**: each option of a choice menu gets its own box with its translation.

### Text hooks
- LunaHook's in-game hooks are picked automatically the first time you hook a game. Your choice is remembered per game.

### Automation

![Automation page: mode, collect pace and the LCTRL skip option](docs/images/automation.png)

Plays the game by itself so every line gets translated, e.g. to build a full translation file before you read.
- Modes:
  - Translate in the game as it plays
  - Read-only: translate in the background
  - Collect first, translate at the end (fastest, no lag, far fewer requests, sent in batches)
  - Read silently without playing (you play, it collects)
- Collect pace and lines per batch request, and a **Translate them** button for collected lines.

### Log
- Everything the program does: hooking, threads, engine errors, saves. **Copy** and **Clear** buttons.
