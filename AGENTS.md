# SampleIndex

The Windows half of a two-repo system that makes a ~137k-file sample library (`J:\Wav`) searchable from Claude.
This repo (C# / .NET 11, Windows) decodes RX2 files, drives the analysis runs, builds the SQLite index
`J:\Wav\samples.db`, and serves it to Claude as the **sample-library** MCP server. The analysis itself is the
other repo, **sample-analyzer** (Python, WSL2 Ubuntu-26.04, `~/sample-analyzer`). Read its `AGENTS.md` too.

## Quick start

```powershell
# Added new pack folders under J:\Wav? Analyze them (stage 1 + 2) and rebuild the index:
E:\Dev\SampleIndex\bin\publish\SampleIndex.exe run --stage2

# Only rebuild the index from the existing metadata.json files (~1 minute):
E:\Dev\SampleIndex\bin\publish\SampleIndex.exe index

# Check the MCP server's CLAP text model, then run the server by hand (stdio; Claude normally starts it):
E:\Dev\SampleIndex\bin\publish\SampleIndex.exe serve --selftest
E:\Dev\SampleIndex\bin\publish\SampleIndex.exe serve
```

Build and install (from `E:\Dev\SampleIndex`; needs .NET SDK 11):

```powershell
dotnet publish -c Release -o bin\publish
```

If Claude is running, it holds `bin\publish\SampleIndex.exe` open and the publish fails. Either quit the Claude
apps first, or publish to `bin\publish-next` and copy it over `bin\publish` once they are closed.

## How the two repos fit together

```
J:\Wav\<pack>\...audio...          (library root; every top-level folder is a "pack")
   │
   ├─ SampleIndex rex      (Windows, this repo)  RX2 → WAV + slice info in J:\Wav\_analysis\rex\
   ├─ sa (stage 1)         (WSL, sample-analyzer/.venv)    → J:\Wav\<pack>\metadata.json
   │                                                         + _analysis\embeddings\<pack>\clap.npy
   ├─ sa.ml.stage2         (WSL, sample-analyzer/.venv-s2) → merged into metadata.json
   │                                                         + _analysis\embeddings\<pack>\{effnet,mert}.npy
   │                                                         + _analysis\midi\...\*.notes.mid / *.drums.mid
   ├─ SampleIndex index    (Windows, this repo)  all metadata.json + embeddings → J:\Wav\samples.db
   └─ SampleIndex serve    (Windows, this repo)  MCP server over samples.db  ← Claude desktop / Claude Code
```

- `run` calls the analyzer through `wsl.exe -d Ubuntu-26.04 --cd ~/sample-analyzer -e env ... .venv/bin/sa ...`
  (and `.venv-s2/bin/python -m sa.ml.stage2` for stage 2). Its output streams to this console.
- The contract is the analyzer's `metadata.json` format (schema `sample-analyzer/1`) plus the embedding
  sidecars `_analysis\embeddings\<pack>\<model>.npy` (float16, normalized) and `<model>.ids.json`.
  `Indexer.cs` flattens that into columns; if the analyzer adds or renames a field, update `Indexer.Cols`
  and bump `SchemaVersion`.
- Paths in `metadata.json` and in the database are relative to the library root, Windows style
  (`Pack\Sub\file.wav`). The MCP server returns full Windows paths (`J:\Wav\...`).
- The CLAP text encoder in `models\clap-text\` is exported from the analyzer's CLAP model by
  `~/sample-analyzer/scripts/export_clap_text.py`. Text queries and the stored audio embeddings must come
  from the same model and revision (`laion/larger_clap_music_and_speech` @ `195c3a3e…`, see `info.json`).
- Nothing on the search side needs WSL or Python: `serve` runs entirely on Windows (CLAP on the CPU via
  ONNX Runtime).

## Commands

| Command | What it does |
|---|---|
| `rex [--pack NAME]... [--force]` | Decodes `.rx2` with the REX Shared Library (`C:\Program Files\Common Files\Propellerhead Software\Rex\REX Shared Library.dll`, x64) into `J:\Wav\_analysis\rex\<same path>.wav` + `.json`. Skips files already decoded and unchanged since, unless `--force`. |
| `run [--pack NAME]... [--stage2] [--redo] [--workers N]` | rex (if there are .rx2 files) → stage 1 → stage 2 → index. Without `--pack`, stage 1 only does packs with no `metadata.json` and stage 2 only packs not yet through stage 2. With `--pack`, those packs are always redone. Exit code 2 if any analyzer run failed. |
| `index [--db PATH]` | Builds `samples.db` from scratch under a temp name, then swaps it in (5 retries), so a running server never sees a half-built file. |
| `serve [--db PATH] [--selftest]` | MCP server on stdin/stdout. `--selftest` checks the tokenizer and embeddings against Python's 12 test cases and exits. |

Common options: `--root J:\Wav` (default), `--distro Ubuntu-26.04`, `--analyzer ~/sample-analyzer`, `--rex-dll PATH`.

### Code map

| File | Role |
|---|---|
| `Program.cs` | Command dispatch, `Options` (argument parsing), `Library` (pack folders under the root, `_analysis`), JSON helpers |
| `Runner.cs` | `run`: rex → stage 1 → stage 2 through `wsl.exe` (output streamed) → index |
| `Rex.cs` | `rex`: wrapper over the REX Shared Library; writes float WAV + info JSON (tempo, slices, creator) |
| `Indexer.cs` | `index`: flattens every `metadata.json` + embedding sidecar into `samples.db` (`Cols`, `SchemaVersion`) |
| `Genre.cs` | Picks one genre per sample and spells genres one way (rules under "The index") |
| `Serve\` | The MCP server (see "The MCP server") |
| `logs\` | PowerShell wrappers for the long runs, and their logs |

| Script in `logs\` | What it did |
|---|---|
| `stage2-redo.ps1` | Redo stage 2 on all packs (or `-OnlyFile` list, resumable with `-From`), then rebuild the index. The one to reuse. |
| `full-run.ps1` | First full run: `run --stage2 --workers 12` with a new build in `bin\publish-next`, then copied it over `bin\publish` |
| `stage2-chain.ps1` | Waited for a running stage 1 to finish, then ran stage 2 on every pack, installed the new build and re-indexed |
| `restart.ps1` | One-off: redid 7 packs analyzed under older review rules, then continued the library run |

Each writes `logs\<name>-<yyyyMMdd-HHmm>.log` (not in git). They filter TensorFlow/CUDA start-up noise out of the log.

## Adding new samples / re-indexing

1. Put each new pack in its own **top-level folder** under `J:\Wav` (subfolders are fine; `_analysis` and
   folders starting with `.` are ignored). Formats analyzed: WAV, AIFF, RX2 and MP3.
2. `SampleIndex.exe run --stage2` — analyzes only the new packs, then rebuilds the index. The MCP server can
   stay running; it notices the new build on its next call and reloads its vectors.
3. Changed or added files inside an existing pack: `SampleIndex.exe run --stage2 --pack "<folder name>"`
   (repeat `--pack` for several).
4. Look for `FAILED`, `failures` and `analyzer exited with code` in the output. Logs of past runs and the
   PowerShell wrappers used for the big runs are in `logs\` (`*.log` files are not in git).
5. After a change to stage 2 in the analyzer, `logs\stage2-redo.ps1` redoes stage 2 on every pack (~6 h with the
   current code), then rebuilds the index. To resume after a stop, pass `-From "<pack folder name>"`: that pack
   starts over and the packs sorted before it are skipped. Without `-From` it redoes all 250 packs. To redo only
   some packs, pass `-OnlyFile packs.txt` (one pack folder name per line, UTF-8).

Timings on the RTX 4070 laptop: stage 2 on all 250 packs took 4.5 h in the first run and ~6 h since the speech
probe was added; a new pack of ~1,000 files takes a few minutes per stage; the index takes ~1 minute.

## The MCP server

### Registration
Registered as **sample-library** (command `E:\Dev\SampleIndex\bin\publish\SampleIndex.exe`, args `["serve"]`) in:
- the Claude desktop app: `%APPDATA%\Claude\claude_desktop_config.json` (the MSIX install sees the same file under
  `%LOCALAPPDATA%\Packages\Claude_pzs8sxrjxfjjc\LocalCache\Roaming\Claude\`) — restart the app after changes;
- Claude Code, user scope: `mcpServers` in `C:\Users\dragan\.claude.json` — new sessions pick it up.

To register it again (new machine, other path), add this to the desktop app's `claude_desktop_config.json`:

```json
{ "mcpServers": { "sample-library": { "command": "E:\\Dev\\SampleIndex\\bin\\publish\\SampleIndex.exe", "args": ["serve"] } } }
```

and for Claude Code:

```powershell
claude mcp add --scope user sample-library -- E:\Dev\SampleIndex\bin\publish\SampleIndex.exe serve
```

`claude mcp list` shows whether it connects. The server needs `J:\Wav\samples.db` and `models\clap-text\` next to the
exe; `--db PATH` points it at another index.

### Using it from Claude
Ask in plain words; the server's instructions tell Claude which tool fits, and it chains them (search → get_sample
→ similar_samples). Naming a tool ("use run_sql …") forces it. Results carry the full file path, so a DAW tool
can load them directly.

### Tools
All read-only. Filters shared by the search tools: `type` (loop / one-shot), `category`, `role`, `genre`,
`pack` (part of the name), `bpm` + `bpm_tolerance` (default 2) + `half_double`, `key` (`Am`, `F# minor`,
`Eb major`, `8A`) + `compatible_keys` (same, ±1 on the Camelot wheel, relative), `root_note`, `min_duration_s`,
`max_duration_s`, `bars`, `has_lyrics`, `four_on_the_floor`, `has_midi`.

| Tool | Use |
|---|---|
| `library_overview` | Totals and the values the filters accept (categories, roles, genres with counts) |
| `search_samples` | Filters + optional `text` (FTS5 prefix match over names, tags, genres, lyrics); `sort` = relevance, bpm, duration, name, random |
| `describe_sound` | Text description → CLAP text embedding → nearest audio embeddings, with filters |
| `similar_samples` | Nearest neighbours of a sample (`model` = clap: overall sound, effnet: style/genre feel, mert: musical content); `exclude_same_pack`; identical audio is left out |
| `get_sample` | Everything about one sample (by id or path); `include_raw` adds the full analysis record |
| `list_packs` | Packs with size, main categories, tempos, keys, genres |
| `run_sql` | One read-only SELECT on the index (enforced by an SQLite authorizer); `max_rows` up to 500 |

Results give `file` (full Windows path, loadable in a DAW, e.g. with LiveBridge's `live_sample_import`), tempo, key,
confidence values and, when present, `midi.notes` / `midi.drums` (transcribed MIDI) and a 16-step drum pattern.

### Example requests in Claude
- "Find dark techno kick one-shots with a short tail."
- "Show me 124 BPM house drum loops that are four on the floor."
- "Vocal loops with lyrics in A minor or a compatible key, around 128 BPM (half time is fine)."
- "Find something that sounds like a warm detuned analog pad." / "…a crunchy breakbeat with vinyl noise."
- "Give me 10 samples that sound like `<path or id from a previous result>`, from other packs."
- "Which packs have the most Drum n Bass loops?" / "What genres are in the library?"
- "Load the best match into Ableton on a new audio track." (with the LiveBridge MCP server)
- SQL: "Using run_sql, count one-shots per category where lufs > -10."

### Internals (`Serve\`)
| File | Role |
|---|---|
| `Server.cs` | Host setup, server instructions, `--selftest`. Logging goes to **stderr** (stdout is the protocol). |
| `SampleTools.cs` | The 7 tools. Parameter names are the MCP argument names (snake_case). User errors throw `McpException` so the message reaches the client. |
| `Filters.cs` | Filter parameters → SQL `WHERE`; `Keys`: key parsing, Camelot, compatible keys |
| `Store.cs` | Opens the DB per call (`Mode=ReadOnly`, `Pooling=false`, so `index` can replace the file); loads each model's embeddings into a normalized Half[] matrix on first use and reloads when `library.built` changes; parallel dot-product search with `TensorPrimitives`; path helpers |
| `ClapText.cs` | RoBERTa byte-level BPE tokenizer (bos 0, eos 2, pad 1, max 512) + ONNX Runtime CLAP text encoder → 512-d normalized vector |

Performance (measured): startup 0.9 s; filtered search 0.01–0.05 s; first `describe_sound` 2.2 s (model load), then
~0.06 s; first `similar_samples` per model 0.3–2 s, then ~0.3 s. Memory grows by the vectors loaded
(~136k × 512/1280/768 halves per model).

## The index (`samples.db`, schema version 3)

| Table | Contents |
|---|---|
| `library` | key/value: `built` time, `index_schema_version`, `root` / `root_wsl`, `packs_indexed`, `packs_pending` (no metadata.json yet), `packs_failed`, notes on paths and conventions |
| `packs` | one row per pack: name, path, analysis time, stages, file count, summary JSON |
| `samples` | one row per file: ~90 flattened columns (see `Indexer.Cols`) + `json` with the full record |
| `review_queue` / view `review` | samples where sources disagree and a human should check |
| `duplicates` | identical audio / fingerprint / near-identical CLAP matches |
| `midi_files` | MIDI files shipped in packs and the loop each belongs to |
| `embeddings` | `(sample_id, model, dim, dtype, vector BLOB)` for clap (512), effnet (1280), mert (768) |
| `samples_fts` | FTS5 over names, tags, genre, lyrics (query with `samples_fts match ...`, not an alias) |

Spoken-word samples found by the analyzer's speech probe have `category = 'vocal'`, `variant = 'spoken'` and
their transcript in `lyrics` (no tool filter for `variant` yet; use `run_sql` or `text`): 991 samples in 30 packs.
Clear words that CLAP hears as singing only become `category = 'vocal'` and keep their type, tempo, key and MIDI;
in the JSON their `$.metadata.category.source` is `whisper + clap: sung` (188 samples, mostly Siren by Veela,
Spiritual Voices, Kate Lesing, Vocal Bytes 3). About 30 of those are really speech over music; see the analyzer's
known issues.

Main columns: `type`, `category`, `role`, `variant`, `genre` / `genre_parent` / `genre_conf` / `genre_source`,
`genre_styles`, `genre_from_names`, `mood`, `mood_theme`, `instruments`, `tags`, `lyrics`, `has_words`,
`vocal_language`, `bpm`, `bars`, `swing_percent`, `key`, `camelot`, `root_note` / `root_pc` / `root_midi`,
loudness (`lufs`, `true_peak_dbtp`, `rms_dbfs`, …), stereo, envelope (`attack_ms`, `tail_ms`, …), timbre
(`brightness`, `band_*`), MIDI paths, `four_on_the_floor`, `kick_pattern` / `snare_pattern` / `hihat_pattern`,
`duplicate_count`, `review_count`. Most have a matching `*_conf`.

**Genre rules** (`Genre.cs`): `Genre.Canon` gives each genre one spelling ("Drum n Bass", "Hip Hop", "R&B",
"Lo-Fi", …). `Genre.Pick` uses the genre in the pack/folder/file names first (`genre_source = names`); otherwise,
except for fx-type categories, the audio model's first style with probability ≥ 0.15 that is not a catch-all
(Experimental, Abstract, Musique Concrète, Sound Collage, Noise, Non-Music, Children's) (`genre_source = audio`).

Library state (2026-12-14, after the stage-2 redo and the singing fix): 250 packs, 137,365 samples, 410,198
embeddings, 3.8 GB; 68,646 samples have a genre (41,161 from names, 27,485 from audio); 11,006 have lyrics; 19,531
review items.

## Files and locations

| What | Where |
|---|---|
| This repo | `E:\Dev\SampleIndex`, GitHub `dragankoz/SampleIndex` (private), branch `main` |
| Analyzer repo | `~/sample-analyzer` in WSL, GitHub `dragankoz/sample-analyzer` (private) |
| Installed build | `E:\Dev\SampleIndex\bin\publish\` (exe + `models\clap-text\`, ~527 MB) |
| CLAP text model | `models\clap-text\`: `clap_text.onnx` (501 MB, **not in git** — rebuild with the export script), `vocab.json`, `merges.txt`, `tokenizer_cases.json`, `info.json` |
| Library / index | `J:\Wav`, `J:\Wav\samples.db`, `J:\Wav\_analysis\` |
| Packages | Microsoft.Data.Sqlite, Microsoft.Extensions.Hosting, Microsoft.ML.OnnxRuntime (CPU), ModelContextProtocol 2.4.1, System.Numerics.Tensors; source pinned to nuget.org by the project's `nuget.config` |

Rebuild the ONNX model if it is missing (in WSL, from `~/sample-analyzer`):
`.venv-s2/bin/python scripts/export_clap_text.py /mnt/e/Dev/SampleIndex/models/clap-text`, then `serve --selftest`.

## Working in this repo

- `.gitattributes` keeps every file LF and `models\**` byte-exact; CRLF in `merges.txt` would break the tokenizer.
- **Testing the server:** `serve --selftest`, then drive it over stdio: write raw UTF-8 bytes + `\n` to the process's
  stdin `BaseStream` (PowerShell's `StandardInput.WriteLine` adds a BOM/CRLF and hangs), and run long tests in a
  `Start-Job` with a timeout. Send `initialize`, `notifications/initialized`, then `tools/call`.
- **Rules agreed with the owner:** write nothing inside pack folders except the analyzer's `metadata.json`
  (everything else in `J:\Wav\_analysis\`); registering MCP servers or changing other persistent config needs the
  owner's OK; don't change system or global settings (power plan, global NuGet config, `.wslconfig`) without asking.

## Known issues and ideas

- Expected tool errors (bad key, unknown sample, rejected SQL) are also logged to stderr as `fail` with a stack trace.
  Harmless but noisy; could be filtered for `McpException`.
- `index` always rebuilds everything (~1 min); incremental indexing isn't needed at this size.
- Vector search is brute force over all embeddings in memory; fine for 137k samples.
- The earlier Python MCP server in sample-analyzer was removed; this C# server replaces it with the same tool names
  and parameters.
- Ideas: tool for the review queue; "more like these several samples" (average of vectors); returning a short
  audio preview path; filtering on loudness/brightness in `search_samples`.
