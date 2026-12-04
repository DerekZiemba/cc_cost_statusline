# Building and platforms

Back to the [README](../README.md).
Needs a Rust toolchain ([rustup.rs](https://rustup.rs)).

| Section | What's there |
|---|---|
| [Clone and build](#clone-and-build) | `cargo build` |
| [Run](#run) | piping JSON in, `--version`, `--help` |
| [Test and lint](#test-and-lint) | tests, fmt, clippy |
| [Install locally](#install-locally) | `cargo install --path .` |
| [dist (cargo-dist)](#dist-cargo-dist) | release config |
| [Platforms](#platforms) | release targets, Windows, PATH, WSL path mapping, macOS status |

## Clone and build

```sh
git clone https://github.com/DerekZiemba/cc_cost_statusline
cd cc_cost_statusline
cargo build --release      # -> target/release/cc_cost_statusline[.exe]
```

## Run

Claude Code pipes the session as JSON on stdin; any subset of fields works (missing ones are hidden).
Run in a terminal with nothing piped in, it prints its help and exits.

```sh
echo '{"cost":{"total_cost_usd":1.234},"model":{"id":"claude-opus-4"}}' | target/release/cc_cost_statusline
target/release/cc_cost_statusline --version   # the version from Cargo.toml
target/release/cc_cost_statusline --help
```

`Cargo.toml`'s `version` is the single source of truth for releases.

## Test and lint

```sh
cargo test
cargo fmt --check                            # lint: formatting (CI runs it)
cargo clippy --all-targets -- -D warnings    # lint: clippy (CI runs it)
cargo fmt                                    # format the code
```

## Install locally

```sh
cargo install --path .      # builds release, installs ~/.cargo/bin/cc_cost_statusline[.exe]
cc_cost_statusline --setup
```

## dist (cargo-dist)

Releases are built by [dist](https://github.com/axodotdev/cargo-dist) from [`dist-workspace.toml`](../dist-workspace.toml) into [`release.yml`](../.github/workflows/release.yml).

```sh
dist plan        # what a release would build
dist generate    # regenerate release.yml
```

Run `dist generate` after any change to `dist-workspace.toml` or `[package.metadata.dist]` in `Cargo.toml`.
Otherwise CI's plan step fails.
Releasing itself: [releasing](releasing.md).

## Platforms

### Release targets

Prebuilt archives and installers are published for:
- `x86_64-pc-windows-msvc`
- `x86_64-unknown-linux-gnu`
- `aarch64-unknown-linux-gnu`

Other targets: build from source ([above](#clone-and-build)).

### Windows

The primary platform.
Both installers work: the shell installer under Git Bash (it picks the Windows archive), and the PowerShell one.

### PATH

`cargo install` and the release installers put `~/.cargo/bin` on `PATH` for typing the command; `--setup` notes when the exe's folder isn't there.

### WSL

Build inside the distro the same way for a Linux binary: `cargo build --release` -> `target/release/cc_cost_statusline`.
Or point a WSL Claude Code at the Windows exe through interop.
The Windows exe maps Linux transcript paths:
- `/mnt/<drive>/...` -> `<drive>:/...`
- others -> `\\wsl.localhost\<distro>/...`, the first distro that has the file.
  It tries `$WSL_DISTRO_NAME` if forwarded via `WSLENV`, then the default distro, then the rest.

`--setup` run from WSL through the Windows exe writes the Windows-side settings.json, not the WSL one.

### macOS

**macOS is not supported or tested.**
It might work when built from source.
Issues and PRs are welcome, but there's no promise.
