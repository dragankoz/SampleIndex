# SampleIndex

Makes a large sample library (~137k files) searchable from Claude. This repo is the Windows half, in C# / .NET 11.
It decodes RX2 files, runs the analysis in [sample-analyzer](https://github.com/dragankoz/sample-analyzer)
(Python, WSL2), builds a SQLite index of everything the analysis found, and serves it to Claude as the
**sample-library** MCP server.

## What you can ask Claude

- "Find dark techno kick one-shots with a short tail."
- "124 BPM house drum loops that are four on the floor."
- "Vocal loops with lyrics in A minor or a compatible key, around 128 BPM."
- "Something that sounds like a warm detuned analog pad."
- "10 samples that sound like this one, from other packs."

Searches can filter on type, category, genre, tempo, key (including compatible keys), lyrics and MIDI. You can also
search by describing a sound in words (CLAP) or by similarity to another sample (CLAP, EffNet, MERT). Results are
full file paths a DAW can load.

## Quick start

```powershell
dotnet publish -c Release -o bin\publish        # build (needs the .NET 11 SDK)
bin\publish\SampleIndex.exe run --stage2         # analyze new pack folders, then rebuild the index
bin\publish\SampleIndex.exe index                # only rebuild the index (~1 minute)
bin\publish\SampleIndex.exe serve --selftest     # check the CLAP text model
claude mcp add --scope user sample-library -- E:\Dev\SampleIndex\bin\publish\SampleIndex.exe serve
```

Requirements: Windows x64; the REX Shared Library for RX2 files; and `models\clap-text\clap_text.onnx`, which is
not in git (export it with sample-analyzer's `scripts/export_clap_text.py`). Analysis runs also need WSL2 with
sample-analyzer set up. Searching does not.

## Documentation

[AGENTS.md](AGENTS.md) has the full picture:
- how the two repos fit together;
- every command and option;
- adding samples and re-indexing;
- the index schema and the MCP tools;
- known issues and ideas.
