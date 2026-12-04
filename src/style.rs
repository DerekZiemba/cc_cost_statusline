//! ANSI colors for terminal output (`--help`, `--setup`). Off when the stream isn't a terminal or `NO_COLOR` is set.

use serde_json::Value;
use std::fmt::Display;
use std::io::IsTerminal;

pub const BOLD: &str = "1";
pub const DIM: &str = "2";
pub const RED: &str = "31";
pub const GREEN: &str = "32";
pub const YELLOW: &str = "33";
pub const CYAN: &str = "36";
pub const HEADING: &str = "1;36";
pub const SECTION: &str = "1;33";
pub const LINK: &str = "4;34";

/** The JSON block: one foreground (orange) on a background a step lighter than a dark terminal's. */
const JSON_BLOCK: &str = "38;5;215;48;5;236";

#[derive(Clone, Copy)]
pub struct Style(bool);

impl Style {
  pub fn stdout() -> Self {
    Style(std::io::stdout().is_terminal() && color_allowed() && enable_ansi(false))
  }

  pub fn stderr() -> Self {
    Style(std::io::stderr().is_terminal() && color_allowed() && enable_ansi(true))
  }

  pub fn paint(self, code: &str, text: impl Display) -> String {
    if self.0 {
      format!("\x1b[{code}m{text}\x1b[0m")
    } else {
      text.to_string()
    }
  }

  /** Pretty JSON as a padded block, so the background forms a rectangle. */
  pub fn json_block(self, value: &Value) -> String {
    let pretty = serde_json::to_string_pretty(value).unwrap_or_default();
    if !self.0 {
      return pretty;
    }

    let width = pretty.lines().map(|l| l.chars().count()).max().unwrap_or(0);
    let lines: Vec<String> = pretty
      .lines()
      .map(|l| self.paint(JSON_BLOCK, format!("  {l:width$}  ")))
      .collect();
    lines.join("\n")
  }
}

fn color_allowed() -> bool {
  std::env::var_os("NO_COLOR").is_none_or(|v| v.is_empty())
}

/**
 * Windows consoles need VT processing switched on before they render ANSI codes.
 * No console mode (mintty/MSYS pty, which `is_terminal` also accepts) means the terminal parses ANSI itself.
 */
#[cfg(windows)]
fn enable_ansi(stderr: bool) -> bool {
  type Handle = *mut core::ffi::c_void;
  #[link(name = "kernel32")]
  unsafe extern "system" {
    fn GetStdHandle(which: u32) -> Handle;
    fn GetConsoleMode(handle: Handle, mode: *mut u32) -> i32;
    fn SetConsoleMode(handle: Handle, mode: u32) -> i32;
  }
  const STD_OUTPUT_HANDLE: u32 = -11i32 as u32;
  const STD_ERROR_HANDLE: u32 = -12i32 as u32;
  const ENABLE_VIRTUAL_TERMINAL_PROCESSING: u32 = 0x0004;

  // SAFETY: plain Win32 console calls on this process's own std handle; `mode` outlives the call.
  unsafe {
    let handle = GetStdHandle(if stderr { STD_ERROR_HANDLE } else { STD_OUTPUT_HANDLE });
    let mut mode = 0;
    if GetConsoleMode(handle, &mut mode) == 0 {
      return true;
    }
    mode & ENABLE_VIRTUAL_TERMINAL_PROCESSING != 0
      || SetConsoleMode(handle, mode | ENABLE_VIRTUAL_TERMINAL_PROCESSING) != 0
  }
}

#[cfg(not(windows))]
fn enable_ansi(_stderr: bool) -> bool {
  true
}
