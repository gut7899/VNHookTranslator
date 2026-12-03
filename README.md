# VN Hook Translator

Translates Japanese visual novels while you play. It hooks the game's text with LunaHook, sends each new line to an AI or machine translator, and either puts the translation back into the game or draws it over the game window.

Enjoy.

## Getting started

1. Download `VNHookTranslator.zip` from [Releases](../../releases) and unzip it anywhere you can write to.
2. Run `VNHookTranslator.exe`. It needs Windows 10/11 x64, .NET Framework 4.8 and the WebView2 runtime (both come with Windows 11).
3. Start your game, then press **Hook game** on the **Live** page and pick the game.
4. Advance the text once in the game. Lines start showing up on the Live page.
5. If nothing is translated, open **Text hooks** and tick the thread that carries the dialogue.

Your settings and translation files are kept in the `data` folder next to the exe.

## Features

### Live
- Shows the line currently on screen and a list of recent lines with their status (translating, done, failed), original and translation.
- **Hook game / Unhook**, and **Auto-hook**, which reattaches to the last game when it starts.
- Quick switch for **Change text in game**.

### AI engine
- **Translate with** one engine, and **If it fails, use** a second one as a fallback (e.g. Claude first, Google when Claude's usage limit runs out).
- **Test** button to try the main engine or the fallback on a sentence without saving anything.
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
- **Game notes**: character names, genders, terms and style rules for this game. Sent with every line, saved in the game's translation file and included in exports.

### In-game text
- **Change text in game**: replace the game's own text with the translation. Off means the game keeps its text and never waits.
- **Show in game**:
  - Translation only
  - Original + translation
  - Translation + original
  - Original only (no replacement)
  - **Overlay**: the game keeps its own text and never waits; the translation is drawn in a click-through box over the game window. Use this for games that lag when their text is replaced.
- **Wait for translation**: how long the game waits for a new line before showing the original (the line is still translated and saved).
- **Wrap every N characters**, so English words don't get split across lines.
- **Overlay settings** (shown when Overlay is picked): font, position (bottom, middle, top), distance from the edge, width, text size (scales with the game window), text colour, background opacity, text outline, and showing the original line above the translation.
- **Game font** and **Scale text size** for replaced text.
- **Stop translating while Ctrl is held**: skipping with Ctrl doesn't spend requests. Lines already translated still show.

### Translations
- Every line in the game's translation file, with who translated it.
- Double-click a translation to edit it.
- **Retranslate** or **Delete** selected lines.
- **Import** a translation file (merges, and asks what to do with conflicts) and **Export** one to share. Exports include the game notes and chosen hooks, never your API keys.
- Lines already in the file show up instantly in the game, with no request.

### Text hooks
- Lists the game's text threads with how many lines each has, the last text and the hook code.
- Tick the dialogue thread. Threads that can be replaced in the game are translated there; others only on the Live page (or the overlay).
- LunaHook's in-game hooks are picked automatically the first time you hook a game. Your choice is remembered per game.
- **Custom hook code**: insert a hook code by hand.

### Automation
Plays the game by itself so every line gets translated, e.g. to build a full translation file before you read.
- Modes:
  - Translate in the game as it plays
  - Read-only: translate in the background
  - Collect first, translate at the end (fastest, no lag, far fewer requests, sent in batches)
  - Read silently without playing (you play, it collects)
- Collect pace and lines per batch request, and a **Translate them** button for collected lines.
- **Mute program** (Windows volume mixer) and **Hide program**, which darkens the game and hides lines in the app so you don't spoil yourself. Adjustable dimness.
- Pause per line, finish after N seconds without new text, pick the top, bottom or a random option at choices.
- **Wait out usage limits**: if the AI's usage limit runs out, wait for it to reset and carry on.
- Saves the JSON every 25 new lines and when the run ends.
- Clicks go straight to the game window, so you can keep using your PC. Don't close or minimise the game.

### Log
- Everything the program does: hooking, threads, engine errors, saves. **Copy** and **Clear** buttons.

## Building from source

Needs Visual Studio 2022 or newer (or the Build Tools) for the C# compiler. Then, in PowerShell:

```powershell
.\build.ps1                                       # builds into .\dist
.\build.ps1 -Out .\release\VNHookTranslator -Zip  # release folder plus VNHookTranslator.zip
```

- `src` holds the C# code; `src\ui` holds the interface (HTML, CSS, JS) shown in WebView2.
- `lib\luna` holds the LunaHook binaries and `lib\webview2` the WebView2 DLLs. Use `-LunaDir <folder>` to build with another LunaHook copy.
