use super::*;

fn strip_ansi(bytes: &[u8]) -> String {
  let text = String::from_utf8_lossy(bytes);
  let mut out = String::new();
  let mut parts = text.split('\x1b');
  out.push_str(parts.next().unwrap_or(""));
  for part in parts {
    out.push_str(part.split_once('m').map_or("", |(_, t)| t));
  }
  out
}

fn transcript(name: &str, lines: &[String]) -> String {
  let path = std::env::temp_dir().join(format!("ccs-{name}-{}.jsonl", std::process::id()));
  std::fs::write(&path, lines.join("\n") + "\n").unwrap();
  path.to_string_lossy().into_owned()
}

fn assistant(ts: &str, h1: u64, m5: u64) -> String {
  format!(
    r#"{{"type":"assistant","timestamp":"{ts}","message":{{"usage":{{"cache_creation":{{"ephemeral_1h_input_tokens":{h1},"ephemeral_5m_input_tokens":{m5}}}}}}}}}"#
  )
}

#[test]
fn wrong_typed_fields_dont_blank_the_line() {
  let input = br#"{"model":"claude","cost":{"total_cost_usd":"1.2"},"effort":{"level":3},"thinking":true,
    "context_window":{"total_input_tokens":-5,"total_output_tokens":1.5,"used_percentage":41.6,
    "current_usage":{"cache_read_input_tokens":1000,"input_tokens":"x"}},"fast_mode":true}"#;
  let line = strip_ansi(&render_stdin(input.to_vec()));
  assert_eq!(line, "[Tokens:0 42%|cached:1_000|fast]\n");
}

#[test]
fn cost_rounds_up_to_whole_cent() {
  let cost = |c: &str| {
    let input = format!(r#"{{"cost":{{"total_cost_usd":{c}}}}}"#);
    strip_ansi(&render_stdin(input.into_bytes()))
  };
  assert_eq!(cost("1.23"), "[$1.23]\n");
  assert_eq!(cost("1.231"), "[$1.24]\n");
  assert_eq!(cost("1234.5"), "[$1,234.50]\n");
  assert_eq!(cost("0"), "[$0.00]\n");
}

#[test]
fn only_non_json_is_echoed() {
  assert_eq!(render_stdin(b"not json".to_vec()), b"not json");
  assert_eq!(strip_ansi(&render_stdin(b"[1,2]".to_vec())), "[]\n");
}

#[test]
fn last_call_comes_from_usage_entry() {
  let user = r#"{"type":"user","timestamp":"2026-01-01T00:10:00Z","message":{"role":"user","content":"hi"}}"#;
  let lines = [assistant("2026-01-01T00:00:00Z", 0, 5), user.to_owned()];
  let path = transcript("last-call", &lines);
  let timer = read_last_usage(&path).unwrap();
  let _ = std::fs::remove_file(&path);
  assert_eq!(timer.last_call, parse_iso_seconds("2026-01-01T00:00:00Z").unwrap());
  assert_eq!(timer.ttl, 300);
}

#[test]
fn ttl_found_beyond_newest_lines() {
  let mut lines = vec![assistant("2026-01-01T00:00:00Z", 7, 0)];
  lines.extend((0..50).map(|_| assistant("2026-01-01T00:05:00Z", 0, 0)));
  let path = transcript("ttl-far", &lines);
  let timer = read_last_usage(&path).unwrap();
  let _ = std::fs::remove_file(&path);
  assert_eq!(timer.last_call, parse_iso_seconds("2026-01-01T00:05:00Z").unwrap());
  assert_eq!(timer.ttl, 3600);
}

#[test]
fn iso_timestamps() {
  assert_eq!(parse_iso_seconds("1970-01-01T00:00:00Z"), Some(0));
  assert_eq!(parse_iso_seconds("2000-01-01T00:00:00.000Z"), Some(946_684_800));
  assert_eq!(parse_iso_seconds("2024-02-29T12:00:00.123Z"), Some(1_709_208_000));
  assert_eq!(parse_iso_seconds("2026-12-31T23:59:59Z"), Some(1_798_761_599));
  for bad in [
    "",
    "2026-12-31",
    "2026-12-31 23:59:59Z",
    "2026-13-01T00:00:00Z",
    "2026-1x-01T00:00:00Z",
    "汉字",
  ] {
    assert_eq!(parse_iso_seconds(bad), None, "{bad:?}");
  }
}
