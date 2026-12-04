# ClaudeCode Cost Statusline (`cc_cost_statusline`)

Statusline for [Claude Code](https://github.com/anthropics/claude-code) showing session cost, token usage, model & model settings, and a live prompt-cache expiry countdown.
One small native binary, ~4 ms per refresh, no runtime.



| Doc | What's there |
|---|---|
| [how_it_works.md](docs/how_it_works.md) | usage counts, the cache expiry countdown, from PowerShell to .NET to Rust with benchmarks |
| [building.md](docs/building.md) | build, run, test, lint, dist, local install; platforms: release targets, WSL path mapping, macOS status |
| [releasing.md](docs/releasing.md) | version bump, tag, release workflow |

**Older C# versions:**
![statusline preview](docs/img/preview_cs.png)

**New Rust version:**
![statusline preview](docs/img/preview_rs.png)

## Features
- Session cost, context size and usage, cached and new tokens, model, effort, thinking and fast mode on one line.
- Live prompt-cache expiry countdown, with a warning once the cache has expired.
- One command wires it into Claude Code's `settings.json` (`--setup`).
- Windows, Linux and WSL; a Windows exe can serve a WSL Claude Code ([platforms](docs/building.md#platforms)).

## Install
Installs to `~/.cargo/bin`

#### Prebuilt

**bash**:  
`curl --proto '=https' --tlsv1.2 -LsSf https://github.com/DerekZiemba/cc_cost_statusline/releases/latest/download/dzmba-cc_cost_statusline-installer.sh | sh`

**pwsh**:  
`powershell -ExecutionPolicy Bypass -c "irm https://github.com/DerekZiemba/cc_cost_statusline/releases/latest/download/dzmba-cc_cost_statusline-installer.ps1 | iex"`

#### From crates.io

Published as [`dzmba-cc_cost_statusline`](https://crates.io/crates/dzmba-cc_cost_statusline); the command it installs is `cc_cost_statusline`.  
**Run**:  
`cargo install dzmba-cc_cost_statusline`

#### From Source

```pwsh
cargo install --git https://github.com/DerekZiemba/cc_cost_statusline
~/.cargo/bin/cc_cost_statusline --setup

# --- or ---
git clone https://github.com/DerekZiemba/cc_cost_statusline
cd cc_cost_statusline
cargo test
cargo install --path . 
cc_cost_statusline --setup
```

### Verify & Setup

Test CLI by running **`cc_cost_statusline`**:
![alt text](docs/img/cmd_output_example.png)

Run **`cc_cost_statusline --setup`** to configure into *`~/.claude/settings.json`*. 
- Adds the following (you could also manually add): 
  ```json
    "statusLine": {
      "type": "command",
      "command": "C:/Users/<you>/.cargo/bin/cc_cost_statusline.exe",
      // "OR command": "C:/ProgramData/.rust/.cargo/bin/cc_cost_statusline.exe",
      "refreshInterval": 1
    },
  ``` 
- If you already have a statusLine configured, you will be presented with: 
![alt text](docs/img/cmd_output_setup.png)

**NOTE:** a WSL Claude Code can point `command` at the Windows exe ([WSL](docs/building.md#wsl)), you don't have to build/install it into WSL too. There is a slight (tiny) overhead doing this though. 
It finds the transcript in the default WSL distro first, then the others.
`--setup` run from WSL through the Windows exe writes the Windows-side settings.json, not the WSL one.


## Other versions

Earlier versions under [`dotnet/`](dotnet/): the PowerShell original and three .NET NativeAOT ports.
See [history and benchmarks](docs/how_it_works.md#history-and-benchmarks) for more details. 

### The Powershell version:
Deprecated because it was slow. This runs every second causing lag so severe it couldn't keep up with typing.  
*`Windows 11 24H2, overclocked i9-14900K, DDR5-6600 30-36-36-36`:* 
| Version | Size | Median | p90 | Peak WorkingSet | Peak Private |
|---|---:|---:|---:|---:|---:|
| [statusline.ps1](dotnet/statusline.ps1) (`pwsh -NoProfile`) | 9 KB + pwsh | 353 ms | 357 ms | 96.2 MB | 39.7 MB |
| (direct pwsh -> cs conversion, no AOT) | like 40MB | 100 ish | - | like 64 MB | ??? MB |
| [statusline-v1.cs](dotnet/statusline-v1.cs) (NativeAOT) | 2,817 KB | 20.5 ms | 20.9 ms | 16.1 MB | 8.5 MB |
| [statusline-v2.cs](dotnet/statusline-v2.cs) (NativeAOT) | 1,188 KB | 6.6 ms | 7.2 ms | 8.1 MB | 2.8 MB |
| [statusline.cs](dotnet/statusline.cs) (v3, NativeAOT) | 1,067 KB | 6.5 ms | 7.3 ms | 8.1 MB | 2.9 MB |
| Rust ([`src/`](src/)) | 333 KB | 3.2 ms | 3.5 ms | 4.3 MB | 0.8 MB |

### The csharp/dotnet versions: 

- *`(direct pwsh -> cs conversion)`: I didn't save the code. It used `Reflection` instead of `JsonSourceGeneration`. The stats are what I think I remember from ~5mo ago. Can't recall if `AOT`.*
  
Later versions with `JsonSourceGeneration` & AOT solved the hickup every second when typing in claude-code. 
Deprecated because code quality suffered to make it fast. Totally unreadable or maintainable.  
So I figured... ***why not rust?***

The PowerShell and .NET ones install through [`package.json`](package.json) (*bun or npm; there are no dependencies, its purely for convenience-sake/muscle memory*) :
- NativeAOT build of [dotnet/statusline.cs](dotnet/statusline.cs) -> *~/.local/bin/cc_cost_statusline-dotnet.exe*,  
  **RUN:** `npm install`
    - **Prerequisite:** Needs the .NET 11 SDK; Linux AOT also needs `clang` and `zlib1g-dev`.
- The old PowerShell [dotnet/statusline.ps1](dotnet/statusline.ps1) version -> *~/.local/bin/cc_cost_statusline-pwsh.ps1*,  
   **RUN:** `npm run pwsh:install`
