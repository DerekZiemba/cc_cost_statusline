//! `--setup` (wire the exe into Claude Code's settings.json) and the `--help` text.

use crate::style::{BOLD, CYAN, DIM, GREEN, HEADING, LINK, RED, SECTION, Style, YELLOW};
use serde_json::{Map, Value};
use std::io::{IsTerminal, Write};
use std::path::{Path, PathBuf};

pub fn print_help() {
  let s = Style::stdout();
  let usage = [
    ("", "read statusline JSON on stdin, print the statusline"),
    (" --setup", "set statusLine in Claude Code's settings.json to this exe"),
    (" --version", ""),
    (" --help", ""),
  ];
  let usage: String = usage
    .iter()
    .map(|(arg, what)| {
      let command = format!("cc_cost_statusline{arg}");
      let column = if what.is_empty() {
        command
      } else {
        format!("{command:<30}")
      };
      format!("  {}{what}\n", s.paint(GREEN, column))
    })
    .collect();
  let snippet = r#""statusLine": { "type": "command", "command": "<path to this exe>", "refreshInterval": 1 }"#;
  let example = r#"echo '{"model":{"id":"claude-opus-5-5"},"cost":{"total_cost_usd":1.234}}' | cc_cost_statusline"#;

  println!();
  println!(
    "{}",
    s.paint(HEADING, format!("cc_cost_statusline {}", env!("CARGO_PKG_VERSION")))
  );
  println!();
  println!("Claude Code statusline: session cost, context tokens, cache usage, model, and prompt-cache expiry.");
  println!("Claude Code runs this command and pipes the session's statusline JSON to stdin.");
  println!();
  print!("{}\n{usage}", s.paint(SECTION, "Usage:"));
  println!();
  println!(
    "{} {} else {}",
    s.paint(SECTION, "Settings file:"),
    s.paint(CYAN, "$CLAUDE_CONFIG_DIR/settings.json,"),
    s.paint(CYAN, "~/.claude/settings.json")
  );
  println!("  {}", s.paint(DIM, snippet));
  println!();
  println!("{}", s.paint(SECTION, "Try it:"));
  println!("  {}", s.paint(GREEN, example));
  println!();
  println!(
    "{} {}",
    s.paint(SECTION, "Docs:"),
    s.paint(LINK, "https://github.com/DerekZiemba/cc_cost_statusline")
  );
}

/** What `--setup` did to settings.json. */
enum Outcome {
  Written(String),
  Unchanged,
  Declined,
  NeedsTerminal,
}

enum Choice {
  Cancel,
  Overwrite,
  BackupThenOverwrite,
}

/** `--setup`: wire this exe into Claude Code's settings.json. */
pub fn run() -> bool {
  let exe = match std::env::current_exe() {
    Ok(exe) => exe,
    Err(e) => {
      eprintln!("setup: can't locate this exe: {e}");
      return false;
    }
  };

  let Some(settings) = settings_path() else {
    eprintln!("setup: no home directory; set CLAUDE_CONFIG_DIR");
    return false;
  };

  let (out, err) = (Style::stdout(), Style::stderr());
  let (ok, fail) = (out.paint(GREEN, "settings:"), err.paint(RED, "settings:"));
  let shown = out.paint(CYAN, settings.display());
  match configure(&settings, &exe) {
    Ok(Outcome::Written(command)) => {
      println!("{ok} {shown} statusLine.command = {}", out.paint(GREEN, command));
    }
    Ok(Outcome::Unchanged) => {
      println!("{ok} {shown} already points statusLine at this exe");
    }
    Ok(Outcome::Declined) => {
      println!("{} left unchanged", out.paint(YELLOW, "settings:"));
      return true;
    }
    Ok(Outcome::NeedsTerminal) => {
      eprintln!(
        "{fail} {} already has a statusLine; rerun --setup in a terminal to choose",
        settings.display()
      );
      return false;
    }
    Err(e) => {
      eprintln!("{fail} {e}");
      return false;
    }
  }
  if let Some(dir) = exe.parent() {
    hint_path(dir);
  }
  true
}

/** `$CLAUDE_CONFIG_DIR/settings.json`, else `~/.claude/settings.json`. */
fn settings_path() -> Option<PathBuf> {
  let dir = match std::env::var_os("CLAUDE_CONFIG_DIR").filter(|d| !d.is_empty()) {
    Some(dir) => PathBuf::from(dir),
    None => std::env::home_dir()?.join(".claude"),
  };
  Some(dir.join("settings.json"))
}

/** Forward slashes run under both cmd and bash on Windows; quotes only when a space needs them. */
fn command_for(exe: &Path) -> String {
  let path = exe.to_string_lossy().replace('\\', "/");
  if path.contains(' ') {
    format!("\"{path}\"")
  } else {
    path
  }
}

/**
 * Sets `statusLine.type` + `.command`, adds `refreshInterval: 1` if absent, keeps every other key.
 * An existing statusLine is only replaced after asking. A file that isn't plain JSON is left untouched.
 */
fn configure(path: &Path, exe: &Path) -> Result<Outcome, String> {
  let text = match std::fs::read_to_string(path) {
    Ok(text) => text,
    Err(e) if e.kind() == std::io::ErrorKind::NotFound => String::new(),
    Err(e) => return Err(format!("can't read {}: {e}", path.display())),
  };
  let mut root: Map<String, Value> = if text.trim().is_empty() {
    Map::new()
  } else {
    serde_json::from_str(&text).map_err(|e| format!("{} isn't plain JSON ({e}); left unchanged", path.display()))?
  };

  let command = command_for(exe);
  if let Some(existing) = root.get("statusLine") {
    if existing.get("command").and_then(Value::as_str) == Some(command.as_str()) {
      return Ok(Outcome::Unchanged);
    }
    if !std::io::stdin().is_terminal() {
      return Ok(Outcome::NeedsTerminal);
    }

    match ask_overwrite(path, existing, &command) {
      Choice::Cancel => return Ok(Outcome::Declined),
      Choice::Overwrite => {}
      Choice::BackupThenOverwrite => {
        let backup = write_backup(path, &text).map_err(|e| format!("can't write backup of {}: {e}", path.display()))?;
        let s = Style::stdout();
        println!(
          "{} backed up to {}",
          s.paint(GREEN, "settings:"),
          s.paint(CYAN, backup.display())
        );
      }
    }
  }

  let entry = root.entry("statusLine").or_insert(Value::Null);
  if !entry.is_object() {
    *entry = Value::Object(Map::new());
  }
  if let Value::Object(status_line) = entry {
    status_line.insert("type".into(), "command".into());
    status_line.insert("command".into(), command.clone().into());
    status_line.entry("refreshInterval").or_insert(1.into());
  }

  let mut json = serde_json::to_string_pretty(&root).map_err(|e| e.to_string())?;
  json.push('\n');
  if let Some(dir) = path.parent() {
    std::fs::create_dir_all(dir).map_err(|e| format!("can't create {}: {e}", dir.display()))?;
  }
  write_atomic(path, json.as_bytes()).map_err(|e| format!("can't write {}: {e}", path.display()))?;
  Ok(Outcome::Written(command))
}

/** Writes `text` to `<path>.bkp`, else the first free `<path>.bkp.N`: an earlier backup is never overwritten. */
fn write_backup(path: &Path, text: &str) -> std::io::Result<PathBuf> {
  let mut name = path.as_os_str().to_owned();
  name.push(".bkp");
  let base = PathBuf::from(name);
  let mut n = 0u32;
  loop {
    let backup = if n == 0 {
      base.clone()
    } else {
      let mut numbered = base.clone().into_os_string();
      numbered.push(format!(".{n}"));
      PathBuf::from(numbered)
    };
    // create_new: an existing file fails instead of being truncated, even if it appears between runs.
    match std::fs::OpenOptions::new().write(true).create_new(true).open(&backup) {
      Ok(mut file) => {
        file.write_all(text.as_bytes())?;
        return Ok(backup);
      }
      Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => n += 1,
      Err(e) => return Err(e),
    }
  }
}

/**
 * Temp file in the target's folder, then rename over it, so a crash never leaves a half-written settings.json.
 * A symlinked settings.json is written through to its target so the link survives.
 */
fn write_atomic(path: &Path, bytes: &[u8]) -> std::io::Result<()> {
  let target = match std::fs::symlink_metadata(path) {
    Ok(meta) if meta.file_type().is_symlink() => std::fs::canonicalize(path).or_else(|_| {
      // Dangling link: create the file it points at.
      let link = std::fs::read_link(path)?;
      Ok::<_, std::io::Error>(path.parent().map_or(link.clone(), |dir| dir.join(&link)))
    })?,
    _ => path.to_owned(),
  };
  let mut temp_name = target.file_name().unwrap_or_default().to_owned();
  temp_name.push(format!(".tmp{}", std::process::id()));
  let temp = target.with_file_name(temp_name);

  let written = replace_with(&temp, &target, bytes);
  if written.is_err() {
    let _ = std::fs::remove_file(&temp);
  }
  written
}

fn replace_with(temp: &Path, target: &Path, bytes: &[u8]) -> std::io::Result<()> {
  let mut file = std::fs::File::create(temp)?;
  file.write_all(bytes)?;
  file.sync_all()?;
  drop(file);
  // Keep the original's mode (e.g. 0600) instead of the umask default.
  if let Ok(meta) = std::fs::metadata(target) {
    std::fs::set_permissions(temp, meta.permissions())?;
  }
  std::fs::rename(temp, target)
}

/** Shows the current statusLine and asks what to do; Enter = back up, then overwrite. EOF cancels. */
fn ask_overwrite(path: &Path, existing: &Value, command: &str) -> Choice {
  let s = Style::stdout();
  let key = |k: &str| s.paint(BOLD, format!("[{k}]"));
  println!();
  println!("{} already has a statusLine:", s.paint(CYAN, path.display()));
  println!("{}", s.json_block(existing));
  println!();
  println!("Replace its command with {}?", s.paint(GREEN, command));
  println!(
    "  {} back up to settings.json.bkp (.bkp.1, ... if taken), then overwrite {}",
    key("b"),
    s.paint(DIM, "(default)")
  );
  println!("  {} overwrite", key("o"));
  println!("  {} cancel", key("n"));
  loop {
    print!("{} ", s.paint(SECTION, "Choice [B/o/n]:"));
    let _ = std::io::stdout().flush();
    let mut answer = String::new();
    if std::io::stdin().read_line(&mut answer).unwrap_or(0) == 0 {
      return Choice::Cancel;
    }

    match answer.trim().to_ascii_lowercase().as_str() {
      "" | "b" => return Choice::BackupThenOverwrite,
      "o" => return Choice::Overwrite,
      "n" | "no" | "q" => return Choice::Cancel,
      _ => println!("{}", s.paint(YELLOW, "Type b, o, or n.")),
    }
  }
}

/**
 * The statusLine command is an absolute path, so PATH is only a convenience for typing the command.
 * `cargo install` and the release installers already put `~/.cargo/bin` on PATH; this only hints.
 */
fn hint_path(dir: &Path) {
  let same = |d: &Path| {
    let (a, b) = (d.to_string_lossy(), dir.to_string_lossy());
    let trim = |s: &str| s.trim_end_matches(['\\', '/']).to_lowercase();
    if cfg!(windows) { trim(&a) == trim(&b) } else { d == dir }
  };
  let on_path = std::env::var_os("PATH").is_some_and(|p| std::env::split_paths(&p).any(|d| same(&d)));
  if !on_path {
    let s = Style::stdout();
    println!(
      "{} {} isn't on PATH (not needed by Claude Code)",
      s.paint(YELLOW, "PATH:"),
      s.paint(CYAN, dir.display())
    );
  }
}

#[cfg(test)]
#[path = "setup.test.rs"]
mod tests;
