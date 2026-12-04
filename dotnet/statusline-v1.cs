/*
Build:
  dotnet publish dotnet/statusline-v1.cs -c Release -f net10.0 -r win-x64 -o .out
  (run from ~/.claude— output exe lands at .out\statusline.exe)
  -r win-x64 is REQUIRED. NativeAOT publish is RID-specific.
  Omit it, and it silently falls back to a framework-dependent build (no crash, wrong output).
  NativeAOT: no JIT/tiering, no CLR startup — process is a plain native PE.
  Confirmed via `file bin/statusline.exe` (no managed-assembly header).
  Requires win-x64 AOT toolchain, first publish pulls it via NuGet automatically.
  If AOT publish ever fails on this machine, drop PublishAot line below.
  Falls back to normal framework-dependent build.

Wire into settings.json (statusLine.command), replacing pwsh invocation:
  "statusLine": {
    "type": "command",
    "command": "C:\\Users\\<you>\\.claude\\bin\\statusline.exe",
    "refreshInterval": 1
  }

No caveman/others badge support — pure cost/token/model/expiry line only.
*/

#:property PublishAot=true
#:property EnablePreviewFeatures=true


using System.Globalization;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

// var sw = Stopwatch.StartNew();

byte[] inputBytes;
using(var stdin = Console.OpenStandardInput())
using(var ms = new MemoryStream()) {
  stdin.CopyTo(ms);
  inputBytes = ms.ToArray();
}
if(TranscriptReader.IsBlank(inputBytes)) return;

StatusInput? data;
try {
  var reader = new Utf8JsonReader(inputBytes);
  data = JsonSerializer.Deserialize(ref reader, AppJsonContext.Default.StatusInput);
} catch {
  Console.OpenStandardOutput().Write(inputBytes, 0, inputBytes.Length);
  return;
}
if(data is null) return;

var (mainLine, warn) = ContextString.Build(data);

if(!string.IsNullOrEmpty(mainLine)) {
  Console.WriteLine(mainLine);
  // sw.Stop();
  // Console.WriteLine($"Elapsed: {sw.Elapsed.TotalMilliseconds:F1}ms | {mainLine}");
}
if(!string.IsNullOrEmpty(warn)) Console.WriteLine(warn);

static class ContextString
{
  // Underscore-grouped digits, e.g. 52000 -> "52_000".
  public static string GroupedUnderscore(ulong value) {
    var digits = 1;
    for(var v = value; v >= 10; v /= 10) digits++;
    return string.Create(digits + (digits - 1) / 3, value, static (dest, v) => {
      for(int i = dest.Length - 1, n = 0; i >= 0; n++) {
        if(n == 3) { dest[i--] = '_'; n = 0; }
        (v, var r) = Math.DivRem(v, 10);
        dest[i--] = (char)('0' + r);
      }
    });
  }

  public static void AddPart(this List<string> parts, string label, long? value) {
    if(value is long v && v != 0) {
      var num = GroupedUnderscore((ulong)v);
      parts.Add($"{label}{":".LBlue()}{num.Olive()}");
    }
  }

  public static (string MainLine, string? Warn) Build(StatusInput data) {
    var sections = new List<string>();
    string? warn = null;

    if(data.Cost?.TotalCostUsd is double cost) {
      sections.Add($"${cost.ToString("N2", CultureInfo.InvariantCulture)}".Green());
    }

    var cw = data.ContextWindow;
    if(cw is not null) {
      ulong total = (ulong)(cw.TotalInputTokens ?? 0) + (ulong)(cw.TotalOutputTokens ?? 0);
      var pct = cw.UsedPercentage;

      string totalColored;
      var totalStr = GroupedUnderscore(total);
      if(pct is double p && p >= 80) totalColored = totalStr.LRed();
      else if(pct is double p2 && p2 >= 50) totalColored = totalStr.Orange();
      else totalColored = (data.Exceeds200kTokens == true) ? totalStr.Yellow() : totalStr.Green();

      var percent = pct is double p3 ? $" {p3.ToString(CultureInfo.InvariantCulture).Italic().Yellow()}{"%".DYellow()}" : "";
      sections.Add($"{"Tokens".Cyan()}:{totalColored}{percent}");

      var usage = cw.CurrentUsage;
      if(usage is not null) {
        var parts = new List<string>();
        parts.AddPart("read", usage.CacheReadInputTokens);
        parts.AddPart("write", usage.CacheCreationInputTokens);
        parts.AddPart("new", (usage.InputTokens ?? 0) + (usage.OutputTokens ?? 0));
        if(parts.Count > 0) sections.Add(string.Join("; ", parts).Blue().Italic());
      }
    }

    var modelParts = new List<string>();
    if(!string.IsNullOrEmpty(data.Model?.Id)) modelParts.Add(data.Model!.Id!);
    if(!string.IsNullOrEmpty(data.Effort?.Level)) modelParts.Add(data.Effort!.Level!);
    if(data.Thinking?.Enabled == true) modelParts.Add("thinking");
    if(data.FastMode == true) modelParts.Add("fast");
    if(modelParts.Count > 0) {
      sections.Add(string.Join(":".DWhite(), modelParts.Select(m => m.Purple())));
    }

    if(!string.IsNullOrEmpty(data.TranscriptPath)) {
      var info = TranscriptReader.GetLastUsageInfo(data.TranscriptPath!);
      if(info is { LastCall: long lastCall, Ttl: long ttl }) {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var elapsed = now - lastCall;
        var remaining = ttl - elapsed;
        string expiration;
        if(remaining <= 0) {
          warn = $"{"WARNING ".LRed()}{"EXPIRED:".Orange()}{"Next Prompt will reparse all tokens at full price!".LWhite().Italic()}";
          var mins = elapsed / 60;
          var secs = elapsed % 60;
          expiration = $"{"!!EXPIRED".LWhite()}{": ".Orange()}{mins.ToString().LRed()}{"m".Cyan()}{secs.ToString().LRed()}{"s".Cyan()}{"!!".LWhite()}";
        } else {
          var mins = remaining / 60;
          var secs = remaining % 60;
          expiration = $"{"Expires".Green()}{": ".LBlue()}{mins.ToString().Yellow()}{"m".Cyan()}{secs.ToString("D2").Yellow()}{"s".Cyan()}";
        }
        sections.Add(expiration);
      }
    }

    var formatted = string.Join("|".LPurple(), sections.Where(s => !string.IsNullOrEmpty(s)));
    var mainLine = $"{"[".LPurple()}{formatted}{"]".LPurple()}";
    return (mainLine, warn);
  }
}

static class TranscriptReader
{
  public static (long LastCall, long Ttl)? GetLastUsageInfo(string transcriptPath) {
    if(!File.Exists(transcriptPath)) return null;

    var result = ScanTail(transcriptPath, 3);
    if(result is not null) return result;
    return ScanTail(transcriptPath, 20);
  }

  static (long LastCall, long Ttl)? ScanTail(string transcriptPath, int lineCount) {
    var bytes = ReadLastLinesBytes(transcriptPath, lineCount, out var lineRanges);

    long? lastCall = null;
    long? ttl = null;

    for(var i = lineRanges.Count - 1; i >= 0; i--) {
      var span = bytes.AsSpan(lineRanges[i].Start, lineRanges[i].Length);
      if(IsBlank(span)) continue;

      TranscriptEntry? entry;
      try {
        var reader = new Utf8JsonReader(span);
        entry = JsonSerializer.Deserialize(ref reader, AppJsonContext.Default.TranscriptEntry);
      } catch {
        continue;
      }
      if(entry is null) continue;

      if(lastCall is null && entry.Timestamp is string ts) {
        if(DateTimeOffset.TryParse(ts, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed)) {
          lastCall = parsed.ToUnixTimeSeconds();
        }
      }

      if(ttl is null) {
        var creation = entry.Message?.Usage?.CacheCreation;
        if(creation?.Ephemeral1hInputTokens is long h && h > 0) ttl = 60 * 60;
        else if(creation?.Ephemeral5mInputTokens is long m && m > 0) ttl = 5 * 60;
      }

      if(lastCall is not null && ttl is not null) return (lastCall.Value, ttl.Value);
    }
    return null;
  }

  public static bool IsBlank(ReadOnlySpan<byte> bytes) {
    foreach(var b in bytes) {
      if(!char.IsWhiteSpace((char)b)) return false;
    }
    return true;
  }

  // Reads whole file into a byte buffer, records (start,length) spans for the
  // last `count` newline-delimited lines. Avoids per-line string allocation
  // and UTF8 encode/decode roundtrips — JSON is parsed straight off the byte span.
  static byte[] ReadLastLinesBytes(string path, int count, out List<(int Start, int Length)> lineRanges) {
    byte[] bytes = File.ReadAllBytes(path);
    var allRanges = new List<(int Start, int Length)>();

    int lineStart = 0;
    var span = bytes.AsSpan();
    for(var i = 0; i < span.Length; i++) {
      if(span[i] == (byte)'\n') {
        var len = i - lineStart;
        if(len > 0 && span[i - 1] == (byte)'\r') len--;
        allRanges.Add((lineStart, len));
        lineStart = i + 1;
      }
    }
    if(lineStart < span.Length) {
      allRanges.Add((lineStart, span.Length - lineStart));
    }

    lineRanges = allRanges.Count > count
      ? allRanges.GetRange(allRanges.Count - count, count)
      : allRanges;
    return bytes;
  }
}

static class AnsiExtensions
{
  const string Esc = "[";
  const string Reset = Esc + "0m";

  static string Wrap(this string s, string code) {
    // Single allocation: "\e[" + code + "m" + s + "\e[0m", built directly into
    // the destination buffer instead of interpolation's multiple intermediate strings.
    var totalLen = Esc.Length + code.Length + 1 + s.Length + Reset.Length;
    return string.Create(totalLen, (s, code), static (dest, state) => {
      var (str, c) = state;
      var pos = 0;
      Esc.AsSpan().CopyTo(dest[pos..]); pos += Esc.Length;
      c.AsSpan().CopyTo(dest[pos..]); pos += c.Length;
      dest[pos++] = 'm';
      str.AsSpan().CopyTo(dest[pos..]); pos += str.Length;
      Reset.AsSpan().CopyTo(dest[pos..]);
    });
  }

  public static string None(this string s) => s.Wrap("0");
  public static string Black(this string s) => s.Wrap("0;30");
  public static string LBlack(this string s) => s.Wrap("1;30");
  public static string DBlack(this string s) => s.Wrap("2;30");
  public static string Red(this string s) => s.Wrap("0;31");
  public static string LRed(this string s) => s.Wrap("1;31");
  public static string DRed(this string s) => s.Wrap("2;31");
  public static string Green(this string s) => s.Wrap("0;32");
  public static string LGreen(this string s) => s.Wrap("1;32");
  public static string DGreen(this string s) => s.Wrap("2;32");
  public static string Yellow(this string s) => s.Wrap("0;33");
  public static string LYellow(this string s) => s.Wrap("1;33");
  public static string DYellow(this string s) => s.Wrap("2;33");
  public static string Blue(this string s) => s.Wrap("0;34");
  public static string LBlue(this string s) => s.Wrap("1;34");
  public static string DBlue(this string s) => s.Wrap("2;34");
  public static string Purple(this string s) => s.Wrap("0;35");
  public static string LPurple(this string s) => s.Wrap("1;35");
  public static string DPurple(this string s) => s.Wrap("2;35");
  public static string Cyan(this string s) => s.Wrap("0;36");
  public static string LCyan(this string s) => s.Wrap("1;36");
  public static string DCyan(this string s) => s.Wrap("2;36");
  public static string White(this string s) => s.Wrap("0;37");
  public static string LWhite(this string s) => s.Wrap("1;37");
  public static string DWhite(this string s) => s.Wrap("2;37");
  public static string BYellow(this string s) => s.Wrap("93");
  public static string Olive(this string s) => s.Wrap("38;2;128;128;0");
  public static string Orange(this string s) => s.Wrap("38;5;172");
  public static string Italic(this string s) => s.Wrap("3");
  public static string NoItalic(this string s) => s.Wrap("23");
}

class StatusInput
{
  [JsonPropertyName("cost")] public CostInfo? Cost { get; set; }
  [JsonPropertyName("context_window")] public ContextWindowInfo? ContextWindow { get; set; }
  [JsonPropertyName("exceeds_200k_tokens")] public bool? Exceeds200kTokens { get; set; }
  [JsonPropertyName("model")] public ModelInfo? Model { get; set; }
  [JsonPropertyName("effort")] public EffortInfo? Effort { get; set; }
  [JsonPropertyName("thinking")] public ThinkingInfo? Thinking { get; set; }
  [JsonPropertyName("fast_mode")] public bool? FastMode { get; set; }
  [JsonPropertyName("transcript_path")] public string? TranscriptPath { get; set; }
}

class CostInfo
{
  [JsonPropertyName("total_cost_usd")] public double? TotalCostUsd { get; set; }
}

class ContextWindowInfo
{
  [JsonPropertyName("total_input_tokens")] public long? TotalInputTokens { get; set; }
  [JsonPropertyName("total_output_tokens")] public long? TotalOutputTokens { get; set; }
  [JsonPropertyName("used_percentage")] public double? UsedPercentage { get; set; }
  [JsonPropertyName("current_usage")] public CurrentUsageInfo? CurrentUsage { get; set; }
}

class CurrentUsageInfo
{
  [JsonPropertyName("cache_read_input_tokens")] public long? CacheReadInputTokens { get; set; }
  [JsonPropertyName("cache_creation_input_tokens")] public long? CacheCreationInputTokens { get; set; }
  [JsonPropertyName("input_tokens")] public long? InputTokens { get; set; }
  [JsonPropertyName("output_tokens")] public long? OutputTokens { get; set; }
}

class ModelInfo
{
  [JsonPropertyName("id")] public string? Id { get; set; }
}

class EffortInfo
{
  [JsonPropertyName("level")] public string? Level { get; set; }
}

class ThinkingInfo
{
  [JsonPropertyName("enabled")] public bool? Enabled { get; set; }
}

class TranscriptEntry
{
  [JsonPropertyName("timestamp")] public string? Timestamp { get; set; }
  [JsonPropertyName("message")] public TranscriptMessage? Message { get; set; }
}

class TranscriptMessage
{
  [JsonPropertyName("usage")] public TranscriptUsage? Usage { get; set; }
}

class TranscriptUsage
{
  [JsonPropertyName("cache_creation")] public TranscriptCacheCreation? CacheCreation { get; set; }
}

class TranscriptCacheCreation
{
  [JsonPropertyName("ephemeral_1h_input_tokens")] public long? Ephemeral1hInputTokens { get; set; }
  [JsonPropertyName("ephemeral_5m_input_tokens")] public long? Ephemeral5mInputTokens { get; set; }
}

[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(StatusInput))]
[JsonSerializable(typeof(TranscriptEntry))]
partial class AppJsonContext: JsonSerializerContext { }
