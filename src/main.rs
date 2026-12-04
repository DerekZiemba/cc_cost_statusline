//! Claude Code statusline: cost, tokens, model, prompt-cache expiry. See README.md.

mod setup;
mod statusline;
mod style;

use std::io::IsTerminal;
use std::process::ExitCode;

fn main() -> ExitCode {
  // args_os: `args()` panics on non-UTF-8 argv; lossy is enough to match flags and echo unknown ones.
  let arg = std::env::args_os().nth(1);
  match arg.as_deref().map(|a| a.to_string_lossy()).as_deref() {
    // Claude Code pipes JSON on stdin; a person running it bare in a terminal gets help instead of a hang.
    None if std::io::stdin().is_terminal() => setup::print_help(),
    None => statusline::run(),
    Some("--setup") => {
      if !setup::run() {
        return ExitCode::FAILURE;
      }
    }
    Some("--version" | "-V") => println!("cc_cost_statusline {}", env!("CARGO_PKG_VERSION")),
    Some("--help" | "-h") => setup::print_help(),
    Some(other) => {
      eprintln!("unknown argument: {other}\nRun `cc_cost_statusline --help` for usage.");
      return ExitCode::from(2);
    }
  }
  ExitCode::SUCCESS
}
