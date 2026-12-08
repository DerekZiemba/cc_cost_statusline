//! Renders the statusline from Claude Code's stdin JSON plus the tail of the session transcript.

use serde::de::{DeserializeOwned, IgnoredAny};
use serde::{Deserialize, Deserializer};
use serde_json::value::RawValue;
use std::fmt::{Display, Write as _};
use std::fs::File;
use std::io::{Read, Seek, SeekFrom, Write};
use std::time::{SystemTime, UNIX_EPOCH};

const GREEN: &str = "0;32";
const YELLOW: &str = "0;33";
const D_YELLOW: &str = "2;33";
const ITALIC_BLUE: &str = "0;3;34";
const L_BLUE: &str = "1;34";
const PURPLE: &str = "0;35";
const L_PURPLE: &str = "1;35";
const CYAN: &str = "0;36";
const L_RED: &str = "1;31";
const L_WHITE: &str = "1;37";
const D_WHITE: &str = "2;37";
const OLIVE: &str = "38;2;128;128;0";
const ORANGE: &str = "38;5;172";
const ITALIC: &str = "3";

/**
 * Statusline stdin. Every field optional: a missing or null section is just not rendered.
 * Every field is `lenient`: a wrong-typed one reads as None instead of failing the whole line.
 */
#[derive(Deserialize, Default)]
#[serde(default)]
struct Input {
  #[serde(deserialize_with = "lenient")]
  cost: Option<Cost>,
  #[serde(deserialize_with = "lenient")]
  context_window: Option<ContextWindow>,
  #[serde(deserialize_with = "lenient")]
  model: Option<Named>,
  #[serde(deserialize_with = "lenient")]
  effort: Option<Effort>,
  #[serde(deserialize_with = "lenient")]
  thinking: Option<Thinking>,
  #[serde(deserialize_with = "lenient")]
  fast_mode: Option<bool>,
  #[serde(deserialize_with = "lenient")]
  exceeds_200k_tokens: Option<bool>,
  #[serde(deserialize_with = "lenient")]
  transcript_path: Option<String>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Cost {
  #[serde(deserialize_with = "lenient")]
  total_cost_usd: Option<f64>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct ContextWindow {
  #[serde(deserialize_with = "lenient")]
  total_input_tokens: Option<u64>,
  #[serde(deserialize_with = "lenient")]
  total_output_tokens: Option<u64>,
  #[serde(deserialize_with = "lenient")]
  used_percentage: Option<f64>,
  #[serde(deserialize_with = "lenient")]
  current_usage: Option<CurrentUsage>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct CurrentUsage {
  #[serde(deserialize_with = "lenient")]
  cache_read_input_tokens: Option<u64>,
  #[serde(deserialize_with = "lenient")]
  cache_creation_input_tokens: Option<u64>,
  #[serde(deserialize_with = "lenient")]
  input_tokens: Option<u64>,
  #[serde(deserialize_with = "lenient")]
  output_tokens: Option<u64>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Named {
  #[serde(deserialize_with = "lenient")]
  id: Option<String>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Effort {
  #[serde(deserialize_with = "lenient")]
  level: Option<String>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Thinking {
  #[serde(deserialize_with = "lenient")]
  enabled: Option<bool>,
}

/** Reads any JSON value, then `T` from it; a type mismatch (string for a number, -1 for a u64) is `T::default()`. */
fn lenient<'de, D: Deserializer<'de>, T: DeserializeOwned + Default>(d: D) -> Result<T, D::Error> {
  let value = serde_json::Value::deserialize(d)?;
  Ok(T::deserialize(value).unwrap_or_default())
}

/** One transcript line. `message` stays raw: some entry types carry a non-object there. */
#[derive(Deserialize, Default)]
#[serde(default)]
struct Entry<'a> {
  timestamp: Option<&'a str>,
  #[serde(borrow)]
  message: Option<&'a RawValue>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Message {
  usage: Option<Usage>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Usage {
  cache_creation: Option<CacheCreation>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct CacheCreation {
  ephemeral_1h_input_tokens: Option<u64>,
  ephemeral_5m_input_tokens: Option<u64>,
}

/** Unix seconds of the newest transcript entry, and the prompt-cache TTL in force. */
struct CacheTimer {
  last_call: i64,
  ttl: i64,
}

/** ANSI-colored line builder; `section` inserts the `|` divider between sections. */
#[derive(Default)]
struct Line {
  out: String,
  sections: u32,
}

impl Line {
  fn open(&mut self, code: &str) {
    let _ = write!(self.out, "\x1b[{code}m");
  }

  fn reset(&mut self) {
    self.out.push_str("\x1b[0m");
  }

  fn plain(&mut self, text: &str) {
    self.out.push_str(text);
  }

  fn color(&mut self, code: &str, text: impl Display) {
    let _ = write!(self.out, "\x1b[{code}m{text}\x1b[0m");
  }

  fn section(&mut self) {
    if self.sections > 0 {
      self.color(L_PURPLE, "|");
    }
    self.sections += 1;
  }
}

/** Reads stdin, writes the statusline. Input that isn't JSON is echoed back so Claude Code shows something. */
pub fn run() {
  let mut input = Vec::new();
  if std::io::stdin().read_to_end(&mut input).is_err() || input.trim_ascii().is_empty() {
    return;
  }

  let _ = std::io::stdout().write_all(&render_stdin(input));
}

fn render_stdin(input: Vec<u8>) -> Vec<u8> {
  match serde_json::from_slice::<Input>(&input) {
    Ok(parsed) => render(&parsed).into_bytes(),
    // JSON that isn't an object: nothing to show, but not garbage to echo either.
    Err(_) if serde_json::from_slice::<IgnoredAny>(&input).is_ok() => render(&Input::default()).into_bytes(),
    Err(_) => input,
  }
}

fn render(input: &Input) -> String {
  let mut line = Line::default();
  line.color(L_PURPLE, "[");

  if let Some(cost) = input.cost.as_ref().and_then(|c| c.total_cost_usd) {
    // Round to tenths of a cent first to absorb float noise (1.23 * 100 = 123.00000000000001), then up to a whole cent.
    let mills = (cost * 1000.0).round() as u64;
    let cents = mills.div_ceil(10);
    line.section();
    line.color(
      GREEN,
      format_args!("${}.{:02}", grouped(cents / 100, ','), cents % 100),
    );
  }

  if let Some(window) = &input.context_window {
    let total = window.total_input_tokens.unwrap_or(0) + window.total_output_tokens.unwrap_or(0);
    let percent = window.used_percentage.unwrap_or(0.0);
    let total_color = match percent {
      p if p >= 80.0 => L_RED,
      p if p >= 50.0 => ORANGE,
      _ if input.exceeds_200k_tokens == Some(true) => YELLOW,
      _ => GREEN,
    };
    line.section();
    line.color(CYAN, "Tokens");
    line.plain(":");
    line.color(total_color, grouped(total, '_'));
    if let Some(percent) = window.used_percentage {
      line.plain(" ");
      line.open(YELLOW);
      line.color(ITALIC, format_args!("{percent:.0}"));
      line.reset();
      line.color(D_YELLOW, "%");
    }
    if let Some(usage) = &window.current_usage {
      render_usage(&mut line, usage);
    }
  }

  render_model(&mut line, input);

  let timer = input
    .transcript_path
    .as_deref()
    .filter(|p| !p.is_empty())
    .and_then(|p| read_last_usage(&to_local_path(p)));

  let mut expired = false;
  if let Some(timer) = timer {
    let now = SystemTime::now()
      .duration_since(UNIX_EPOCH)
      .map_or(0, |d| d.as_secs() as i64);
    let remaining = timer.ttl - (now - timer.last_call);
    line.section();
    if remaining <= 0 {
      let overdue = -remaining;
      expired = true;
      line.color(L_WHITE, "!!EXPIRED");
      line.color(ORANGE, ": ");
      line.color(L_RED, overdue / 60);
      line.color(CYAN, "m");
      line.color(L_RED, format_args!("{:02}", overdue % 60));
      line.color(CYAN, "s");
      line.color(L_WHITE, "!!");
    } else {
      line.plain("Expires");
      line.color(L_BLUE, ": ");
      line.color(YELLOW, remaining / 60);
      line.color(CYAN, "m");
      line.color(YELLOW, format_args!("{:02}", remaining % 60));
      line.color(CYAN, "s");
    }
  }

  line.color(L_PURPLE, "]");
  line.plain("\n");
  if expired {
    line.color(L_RED, "WARNING ");
    line.color(ORANGE, "EXPIRED:");
    line.open(ITALIC);
    line.color(L_WHITE, "Next Prompt will reparse all tokens at full price!");
    line.reset();
    line.plain("\n");
  }
  line.out
}

/** `cached:N; new:N`, zero counts dropped. Cache writes count as new: they're billed as fresh input. */
fn render_usage(line: &mut Line, usage: &CurrentUsage) {
  let fresh =
    usage.cache_creation_input_tokens.unwrap_or(0) + usage.input_tokens.unwrap_or(0) + usage.output_tokens.unwrap_or(0);
  let parts = [("cached", usage.cache_read_input_tokens.unwrap_or(0)), ("new", fresh)];
  let mut parts = parts.into_iter().filter(|&(_, n)| n != 0).peekable();
  if parts.peek().is_none() {
    return;
  }

  line.section();
  for (i, (label, n)) in parts.enumerate() {
    if i > 0 {
      line.plain("; ");
    }
    line.color(ITALIC_BLUE, label);
    line.color(L_BLUE, ":");
    line.color(OLIVE, grouped(n, '_'));
  }
}

/** `model:effort:thinking:fast`, absent parts dropped. */
fn render_model(line: &mut Line, input: &Input) {
  let thinking = input.thinking.as_ref().and_then(|t| t.enabled) == Some(true);
  let parts = [
    input.model.as_ref().and_then(|m| m.id.as_deref()),
    input.effort.as_ref().and_then(|e| e.level.as_deref()),
    thinking.then_some("thinking"),
    (input.fast_mode == Some(true)).then_some("fast"),
  ];
  let mut parts = parts.into_iter().flatten().filter(|p| !p.is_empty()).peekable();
  if parts.peek().is_none() {
    return;
  }

  line.section();
  for (i, part) in parts.enumerate() {
    if i > 0 {
      line.color(D_WHITE, ":");
    }
    line.color(PURPLE, part);
  }
}

/** 1234567 -> "1_234_567" with `sep`. */
fn grouped(n: u64, sep: char) -> String {
  let digits = n.to_string();
  let mut out = String::with_capacity(digits.len() * 4 / 3);
  for (i, c) in digits.chars().enumerate() {
    if i > 0 && (digits.len() - i).is_multiple_of(3) {
      out.push(sep);
    }
    out.push(c);
  }
  out
}

/** WSL interop runs the Windows exe with a Linux transcript_path. */
fn to_local_path(path: &str) -> String {
  if !cfg!(windows) || !path.starts_with('/') {
    return path.to_owned();
  }

  let b = path.as_bytes();
  if b.len() > 6 && path.starts_with("/mnt/") && b[5].is_ascii_alphabetic() && b[6] == b'/' {
    return format!("{}:{}", b[5] as char, &path[6..]);
  }
  if std::path::Path::new(path).exists() {
    return path.to_owned();
  }

  // WSL_DISTRO_NAME only reaches the Windows exe when WSLENV forwards it; the registry list always works.
  let named = std::env::var("WSL_DISTRO_NAME").ok().filter(|d| !d.is_empty());
  named
    .into_iter()
    .chain(std::iter::once_with(wsl_distros).flatten())
    .map(|distro| format!(r"\\wsl.localhost\{distro}{path}"))
    .find(|candidate| std::path::Path::new(candidate).exists())
    .unwrap_or_else(|| path.to_owned())
}

/** Installed WSL distro names from `HKCU\...\Lxss`, the default distro first. */
#[cfg(windows)]
fn wsl_distros() -> Vec<String> {
  use winreg::{RegKey, enums::HKEY_CURRENT_USER};
  let Ok(lxss) = RegKey::predef(HKEY_CURRENT_USER).open_subkey(r"Software\Microsoft\Windows\CurrentVersion\Lxss")
  else {
    return Vec::new();
  };

  let mut guids: Vec<String> = lxss.enum_keys().flatten().collect();
  let default: Option<String> = lxss.get_value("DefaultDistribution").ok();
  if let Some(i) = default.and_then(|d| guids.iter().position(|g| g.eq_ignore_ascii_case(&d))) {
    guids[..=i].rotate_right(1);
  }
  guids
    .iter()
    .filter_map(|guid| {
      lxss
        .open_subkey(guid)
        .ok()?
        .get_value::<String, _>("DistributionName")
        .ok()
    })
    .filter(|name| !name.is_empty())
    .collect()
}

#[cfg(not(windows))]
fn wsl_distros() -> Vec<String> {
  Vec::new()
}

/**
 * Prompt-cache timer from the transcript tail, or None when unknown or unreadable.
 * `last_call`: timestamp of the newest entry with `message.usage` (an API call) among the newest 20 non-blank lines.
 * `ttl`: from the newest entry that wrote cache, since a pure cache-hit turn reports both ephemeral buckets as 0
 * and the TTL is session-wide; searched further back, up to the last 4 MiB.
 * Reads only the file tail, growing the window 8x as needed.
 */
fn read_last_usage(path: &str) -> Option<CacheTimer> {
  const MAX_LINES: usize = 20;
  const MAX_BYTES: u64 = 4 << 20;
  // std opens with FILE_SHARE_READ | WRITE | DELETE on Windows, so Claude Code can keep appending.
  let mut file = File::open(path).ok()?;
  let file_len = file.metadata().ok()?.len();
  let mut window: u64 = 1 << 16;
  loop {
    let take = window.min(file_len);
    let whole_file = take == file_len;
    let mut tail = vec![0; take as usize];
    file.seek(SeekFrom::Start(file_len - take)).ok()?;
    file.read_exact(&mut tail).ok()?;

    let mut lines = tail.split(|&b| b == b'\n');
    // The window start may cut the oldest line in half.
    if !whole_file {
      lines.next();
    }
    let (mut last_call, mut ttl, mut count) = (None, None, 0);
    for line in lines.rev().filter(|l| !l.trim_ascii().is_empty()) {
      count += 1;
      let (call, cache_ttl) = read_entry(line, last_call.is_none(), ttl.is_none());
      last_call = last_call.or(call);
      ttl = ttl.or(cache_ttl);
      if let (Some(last_call), Some(ttl)) = (last_call, ttl) {
        return Some(CacheTimer { last_call, ttl });
      }
      if count == MAX_LINES && last_call.is_none() {
        return None;
      }
    }
    if whole_file || take >= MAX_BYTES {
      return None;
    }

    window <<= 3;
  }
}

/**
 * One transcript line -> (timestamp if it's an API call with usage, TTL if it wrote cache).
 * Each part is only computed when `want_*`; malformed lines give (None, None).
 */
fn read_entry(line: &[u8], want_call: bool, want_ttl: bool) -> (Option<i64>, Option<i64>) {
  let Some((timestamp, usage)) = serde_json::from_slice::<Entry>(line).ok().and_then(|entry| {
    let message = serde_json::from_str::<Message>(entry.message?.get()).ok()?;
    Some((entry.timestamp, message.usage?))
  }) else {
    return (None, None);
  };

  let call = timestamp.filter(|_| want_call).and_then(parse_iso_seconds);
  let ttl = usage.cache_creation.filter(|_| want_ttl).and_then(|c| {
    match (c.ephemeral_1h_input_tokens, c.ephemeral_5m_input_tokens) {
      (Some(h), _) if h > 0 => Some(3600),
      (_, Some(m)) if m > 0 => Some(300),
      _ => None,
    }
  });
  (call, ttl)
}

/** UTC ISO-8601 `yyyy-MM-ddTHH:mm:ss[.fff]Z`, as Claude Code writes it, -> Unix seconds; None when malformed. */
fn parse_iso_seconds(iso: &str) -> Option<i64> {
  let b = iso.as_bytes();
  let num = |start: usize, len: usize| -> Option<i64> {
    let digits = b.get(start..start + len)?;
    digits
      .iter()
      .try_fold(0, |acc, &c| c.is_ascii_digit().then(|| acc * 10 + i64::from(c - b'0')))
  };
  let separators = [(4, b'-'), (7, b'-'), (10, b'T'), (13, b':'), (16, b':')];
  if !separators.iter().all(|&(at, c)| b.get(at) == Some(&c)) {
    return None;
  }

  let (year, month, day) = (num(0, 4)?, num(5, 2)?, num(8, 2)?);
  let (hour, minute, second) = (num(11, 2)?, num(14, 2)?, num(17, 2)?);
  // 60 = leap second.
  if !(1..=12).contains(&month) || !(1..=31).contains(&day) || hour > 23 || minute > 59 || second > 60 {
    return None;
  }

  Some(days_from_civil(year, month, day) * 86_400 + hour * 3600 + minute * 60 + second)
}

/** Days since 1970-01-01 for a proleptic Gregorian date (Howard Hinnant's algorithm). */
fn days_from_civil(year: i64, month: i64, day: i64) -> i64 {
  // Years start in March so the leap day falls at the end.
  let year = if month <= 2 { year - 1 } else { year };
  let era = year.div_euclid(400);
  let year_of_era = year - era * 400;
  let day_of_year = (153 * ((month + 9) % 12) + 2) / 5 + day - 1;
  let day_of_era = year_of_era * 365 + year_of_era / 4 - year_of_era / 100 + day_of_year;
  era * 146_097 + day_of_era - 719_468
}

#[cfg(test)]
#[path = "statusline.test.rs"]
mod tests;
