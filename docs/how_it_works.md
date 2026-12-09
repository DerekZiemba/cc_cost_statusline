# How it works, and why

Back to the [README](../README.md#features).

| Section | What's there |
|---|---|
| [Input](#input) | the JSON Claude Code pipes in |
| [Usage counts](#usage-counts) | how `cached` and `new` are computed |
| [Prompt-cache expiry](#prompt-cache-expiry) | how the countdown reads the transcript |
| [Transcript paths across Windows and WSL](#transcript-paths-across-windows-and-wsl) | Linux paths seen by the Windows exe |
| [History and benchmarks](#history-and-benchmarks) | from PowerShell to .NET to Rust, and why |

## Input

Claude Code runs the statusline command and pipes the session as JSON on stdin.
Cost, tokens, model and settings come straight from that JSON (see the [README features](../README.md#features)).
A field with an unexpected type is treated as missing; the rest of the line still renders.
Input that isn't JSON at all is echoed back as-is.
The expiry countdown also needs the session transcript (`transcript_path` in that JSON).
Run in a terminal with no piped input, the exe prints its help and exits.

## Usage counts

The usage section is `cached:N; new:M`, from `context_window.current_usage`:
- `cached` = `cache_read_input_tokens`.
- `new` = `cache_creation_input_tokens + input_tokens + output_tokens`.
  Cache writes count as new: those tokens were not in the cache before this turn.
- A count of zero is hidden.

## Prompt-cache expiry

Claude caches your prompt prefix for 5 minutes or 1 hour.
After that, the next prompt re-reads the whole context at full input price.
The countdown shows how long you have; once it passes zero the line turns into `!!EXPIRED: 4m12s!!` plus a warning line.

It reads only the tail of `transcript_path`, growing a 64 KiB window as needed:
- **Last call**: timestamp of the newest entry with `message.usage` (an API call).
  Only the newest 20 non-blank lines are searched.
- **TTL**: 1 h if the newest cache-writing turn used `ephemeral_1h_input_tokens`, else 5 min.
  A pure cache-hit turn reports both buckets as 0, so it looks further back (up to the last 4 MiB).
  The TTL is session-wide.

Time left = last call + TTL - now.

## Transcript paths across Windows and WSL

A Windows exe serving a WSL Claude Code gets a Linux `transcript_path` and maps it to a Windows path.
The mapping is in [building: WSL](building.md#wsl).

## History and benchmarks

The earlier versions are kept under [`dotnet/`](../dotnet/); the [README](../README.md#other-versions) shows how to install them.

Measured on Windows 11 24H2 & overclocked Intel i9-14900K, same input and transcript, 30 runs after 3 warm-ups.
Times include process spawn; memory is the process's peak.

| Version | Size | Median | p90 | Peak WorkingSet | Peak Private |
|---|---:|---:|---:|---:|---:|
| [statusline.ps1](../dotnet/statusline.ps1) (`pwsh -NoProfile`) | 9 KB + pwsh | 353 ms | 357 ms | 96.2 MB | 39.7 MB |
| (direct pwsh -> cs conversion, no AOT) | like 40MB | 30-50 ish | - | like 50 MB | ??? MB |
| [statusline-v1.cs](../dotnet/statusline-v1.cs) (NativeAOT) | 2,817 KB | 20.5 ms | 20.9 ms | 16.1 MB | 8.5 MB |
| [statusline-v2.cs](../dotnet/statusline-v2.cs) (NativeAOT) | 1,188 KB | 6.6 ms | 7.2 ms | 8.1 MB | 2.8 MB |
| [statusline.cs](../dotnet/statusline.cs) (v3, NativeAOT) | 1,067 KB | 6.5 ms | 7.3 ms | 8.1 MB | 2.9 MB |
| Rust ([`src/`](../src/)) | 333 KB | 3.2 ms | 3.5 ms | 4.3 MB | 0.8 MB |

The Rust times and memory were measured before `--setup` was added, when the binary was 203 KB.
A re-run after adding it was within 0.2 ms.
I never saved the code from the `(direct pwsh -> cs conversion, no AOT)` version. These stats are what I think I remember from ~5mo ago. 

### `statusline.ps1`: the original

Hand-written PowerShell, and still the most flexible.
It calls other statusline scripts (the caveman plugin's, and `~/.claude/statusline-others.ps1`) and joins their output onto the line.
But every refresh started a PowerShell process and parsed JSON with `ConvertFrom-Json`.
That took 150-400 ms per run, often enough to make Claude Code visibly lag.

### First C# port (lost)

A direct translation of the PowerShell to C#.
Runtime fell from hundreds of milliseconds to a few.
But the single-file exe was huge (reflection-based `System.Text.Json`).
Chaining other statusline scripts wasn't practical, so that feature was dropped and has stayed dropped.

### `statusline-v1.cs`: source-generated JSON

Rewritten for speed and size with NativeAOT and a source-generated `JsonSerializerContext` (`JsonSourceGenerationOptions`) instead of reflection: 2,817 KB.
It still used `JsonSerializer` into POCOs, `Console.WriteLine`, `DateTimeOffset.TryParse`, `ToString("N2")`, LINQ, and `File.ReadAllBytes` on the whole transcript.
Faster, but readability started slipping: longer, with string-building helpers like `string.Create` lambdas.

### `statusline-v2.cs`: drop the BCL

Down to 1,188 KB and about 3x faster than v1:
- `Utf8JsonReader` walked by hand (`JsonWalk`) instead of `JsonSerializer`: no POCOs, no serializer context, property names matched as UTF-8 byte spans.
- Gone: `Console` text writers (raw UTF-8 to the stdout stream), `DateTimeOffset` parsing (hand-parsed ISO-8601), number formatting (a custom digit writer), LINQ, `List<string>`.
- `stackalloc` buffers for stdin and output; heap only if stdin outgrows them.
- Reads only a growing tail window of the transcript, not the whole file.
- Build flags: `InvariantGlobalization`, `UseSystemResourceKeys`, `SkipLocalsInit`.

The cost: it was unreadable, `Transcript.LastUsage` especially.

### `statusline.cs` (v3): readable again

The same algorithms, restructured into small named functions (`Render`, `Cents`, `ReadLastUsage`, `ReadEntry`, `ParseIsoSeconds`, `ToLocalPath`).
Parsing moved into an `Input` struct, and container names became an enum.
Another 14 trimming flags (`StackTraceSupport=false`, `IlcFoldIdenticalMethodBodies`, non-concurrent workstation GC, no event source, ...) helped.
With one 64 KiB stack buffer shared by input and output, that brought it to 1,067 KB.
Still cryptic in places (`JsonWalk.Next` consumes the value as a side effect, a right-to-left digit writer).
And any .NET process still costs about 8 MB of RAM.

### Rust

C# was still hard to follow, and .NET always carries a runtime's memory, so this version is in Rust:
- Plain `serde` structs for the statusline JSON and transcript lines. Unknown fields ignored, missing ones are `None`.
- `std` only, plus `serde_json`. No hand-written JSON walker, digit writer, or buffers.
- About 2x faster than v3, a third the size, half the working set.

Changes since the .NET versions:
- Cost is rounded up to a whole cent.
- The usage section is `cached:N; new:M` instead of `read:N; write:N; new:N` ([why](#usage-counts)).
