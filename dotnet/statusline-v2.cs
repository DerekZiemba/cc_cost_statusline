/*
Build:
  Windows:   dotnet publish dotnet/statusline-v2.cs -c Release -f net10.0 -r win-x64 -o   target/dotnet  -> target/dotnet/statusline.exe
  Linux/WSL: dotnet publish dotnet/statusline-v2.cs -c Release -f net10.0 -r linux-x64 -o target/dotnet  -> target/dotnet/statusline
  Linux AOT needs clang + zlib: `sudo apt install clang zlib1g-dev`. AOT cannot cross-compile OS, build on each.
  WSL may also call bin/statusline.exe via interop: /mnt/<drive>/ and \\wsl.localhost\<distro>\ transcript paths are mapped.

  -r <rid> is REQUIRED. NativeAOT publish is RID-specific.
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
Size: no JsonSerializer, Console, or DateTime parsing; raw Utf8JsonReader walk, UTF-8 bytes via Console streams.
*/

/*
No true GC-off switch exists for managed code, even under AOT.
Workstation, non-concurrent GC below is leanest config for single-threaded,
short-lived process — skips background GC thread that concurrent/server GC spin up.
*/
#:property PublishAot=true
#:property InvariantGlobalization=true
#:property UseSystemResourceKeys=true
#:property EnablePreviewFeatures=true
#:property AllowUnsafeBlocks=true

using System.Runtime.CompilerServices;
using System.Text.Json;

[module: SkipLocalsInit]

Span<byte> inputBuffer = stackalloc byte[1 << 12];
var input = StdIo.ReadAll(inputBuffer);
if(input.IndexOfAnyExcept(" \t\r\n"u8) < 0) return;

Span<byte> outputBuffer = stackalloc byte[4096];
var output = new AnsiWriter(outputBuffer);
try {
  scoped ReadOnlySpan<byte> costText = default, percentText = default, modelId = default, effortLevel = default;
  ulong totalIn = 0, totalOut = 0, cacheRead = 0, cacheWrite = 0, usageIn = 0, usageOut = 0;
  bool hasWindow = false, hasUsage = false, exceeds200k = false, thinking = false, fastMode = false;
  string? transcriptPath = null;

  var json = new JsonWalk(input);
  while(json.Next()) {
    var depth = json.Depth;
    var name = json.Name;
    var type = json.Type;
    if(type == JsonTokenType.StartObject) {
      if(depth == 1 && json.ContainerAt(1) == Container.ContextWindow) hasWindow = true;
      else if(depth == 2 && json.ContainerAt(2) == Container.CurrentUsage && json.ContainerAt(1) == Container.ContextWindow) hasUsage = true;
      continue;
    }
    var isNumber = type == JsonTokenType.Number;
    var isString = type == JsonTokenType.String;
    if(depth == 1) {
      if(name.SequenceEqual("exceeds_200k_tokens"u8)) exceeds200k = type == JsonTokenType.True;
      else if(name.SequenceEqual("fast_mode"u8)) fastMode = type == JsonTokenType.True;
      else if(isString && name.SequenceEqual("transcript_path"u8)) transcriptPath = json.GetString();
    } else if(depth == 2) {
      switch(json.ContainerAt(1)) {
        case Container.Cost:
          if(isNumber && name.SequenceEqual("total_cost_usd"u8)) costText = json.Value;
          break;
        case Container.ContextWindow:
          if(name.SequenceEqual("total_input_tokens"u8)) totalIn = Digits.Leading(json.Value);
          else if(name.SequenceEqual("total_output_tokens"u8)) totalOut = Digits.Leading(json.Value);
          else if(isNumber && name.SequenceEqual("used_percentage"u8)) percentText = json.Value;
          break;
        case Container.Model:
          if(isString && name.SequenceEqual("id"u8)) modelId = json.Value;
          break;
        case Container.Effort:
          if(isString && name.SequenceEqual("level"u8)) effortLevel = json.Value;
          break;
        case Container.Thinking:
          if(name.SequenceEqual("enabled"u8)) thinking = type == JsonTokenType.True;
          break;
      }
    } else if(depth == 3 && json.ContainerAt(2) == Container.CurrentUsage && json.ContainerAt(1) == Container.ContextWindow) {
      if(name.SequenceEqual("cache_read_input_tokens"u8)) cacheRead = Digits.Leading(json.Value);
      else if(name.SequenceEqual("cache_creation_input_tokens"u8)) cacheWrite = Digits.Leading(json.Value);
      else if(name.SequenceEqual("input_tokens"u8)) usageIn = Digits.Leading(json.Value);
      else if(name.SequenceEqual("output_tokens"u8)) usageOut = Digits.Leading(json.Value);
    }
  }

  output.Color(Ansi.LPurple, "["u8);

  if(!costText.IsEmpty) {
    ulong cents = 0;
    if(costText.IndexOfAny("eE-"u8) < 0) {
      Span<byte> fraction = [(byte)'0', (byte)'0', (byte)'0'];
      var dot = costText.IndexOf((byte)'.');
      if(dot >= 0) {
        var afterDot = costText[(dot + 1)..];
        afterDot[..Math.Min(3, afterDot.Length)].CopyTo(fraction);
      }
      cents = Digits.Leading(costText) * 100 + (Digits.Leading(fraction) + 5) / 10;
    }
    output.Section();
    output.Open(Ansi.Green);
    output.Write("$"u8);
    output.Number(cents / 100, (byte)',');
    output.Write("."u8);
    output.Number(cents % 100, 0, 2);
    output.Reset();
  }

  if(hasWindow) {
    var percent = Digits.Leading(percentText);
    output.Section();
    output.Color(Ansi.Cyan, "Tokens"u8);
    output.Write(":"u8);
    var totalColor = percent >= 80 ? Ansi.LRed : percent >= 50 ? Ansi.Orange : exceeds200k ? Ansi.Yellow : Ansi.Green;
    output.Color(totalColor, totalIn + totalOut, (byte)'_');
    if(!percentText.IsEmpty) {
      output.Write(" "u8);
      output.Open(Ansi.Yellow);
      output.Color(Ansi.Italic, percentText);
      output.Reset();
      output.Color(Ansi.DYellow, "%"u8);
    }
    var fresh = usageIn + usageOut;
    if(hasUsage && (cacheRead | cacheWrite | fresh) != 0) {
      var any = false;
      output.Section();
      output.UsagePart("read"u8, cacheRead, ref any);
      output.UsagePart("write"u8, cacheWrite, ref any);
      output.UsagePart("new"u8, fresh, ref any);
    }
  }

  if(!modelId.IsEmpty || !effortLevel.IsEmpty || thinking || fastMode) {
    var any = false;
    output.Section();
    output.ModelPart(modelId, ref any);
    output.ModelPart(effortLevel, ref any);
    if(thinking) output.ModelPart("thinking"u8, ref any);
    if(fastMode) output.ModelPart("fast"u8, ref any);
  }

  var expired = false;
  if(!string.IsNullOrEmpty(transcriptPath) && Transcript.LastUsage(transcriptPath) is (long lastCall, long ttl)) {
    var elapsed = Transcript.UnixSeconds(DateTime.UtcNow.Ticks) - lastCall;
    var remaining = ttl - elapsed;
    output.Section();
    if(remaining <= 0) {
      expired = true;
      output.Color(Ansi.LWhite, "!!EXPIRED"u8);
      output.Color(Ansi.Orange, ": "u8);
      var overdue = (ulong)-remaining;
      output.Color(Ansi.LRed, overdue / 60);
      output.Color(Ansi.Cyan, "m"u8);
      output.Color(Ansi.LRed, overdue % 60);
      output.Color(Ansi.Cyan, "s"u8);
      output.Color(Ansi.LWhite, "!!"u8);
    } else {
      output.Write("Expires"u8);
      output.Color(Ansi.LBlue, ": "u8);
      output.Color(Ansi.Yellow, (ulong)(remaining / 60));
      output.Color(Ansi.Cyan, "m"u8);
      output.Color(Ansi.Yellow, (ulong)(remaining % 60), 0, 2);
      output.Color(Ansi.Cyan, "s"u8);
    }
  }

  output.Color(Ansi.LPurple, "]"u8);
  output.Write("\n"u8);
  if(expired) {
    output.Color(Ansi.LRed, "WARNING "u8);
    output.Color(Ansi.Orange, "EXPIRED:"u8);
    output.Open(Ansi.Italic);
    output.Color(Ansi.LWhite, "Next Prompt will reparse all tokens at full price!"u8);
    output.Reset();
    output.Write("\n"u8);
  }
} catch {
  StdIo.Write(input);
  return;
}
StdIo.Write(output.Written);

static class Transcript
{
  public static long UnixSeconds(long ticks) => (ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond;

  // Scans last 20 non-blank lines, newest first. Reads tail only, growing 8x until a full line window fits.
  public static (long LastCall, long Ttl)? LastUsage(string path) {
    try {
      // WSL interop runs the Windows exe with a Linux transcript_path.
      if(OperatingSystem.IsWindows() && path.StartsWith('/')) {
        if(path.Length > 6 && path.StartsWith("/mnt/", StringComparison.Ordinal) && char.IsAsciiLetter(path[5]) && path[6] == '/') {
          path = string.Concat(path.AsSpan(5, 1), ":", path.AsSpan(6));
        } else {
          var distro = Environment.GetEnvironmentVariable("WSL_DISTRO_NAME");
          if(!string.IsNullOrEmpty(distro)) {
            path = @"\\wsl.localhost\" + distro + path;
          } else {
            foreach(var root in Directory.EnumerateDirectories(@"\\wsl.localhost\")) {
              if(File.Exists(root + path)) {
                path = root + path;
                break;
              }
            }
          }
        }
      }
      using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      var fileLength = RandomAccess.GetLength(file);
      for(long windowSize = 1 << 16; ; windowSize <<= 3) {
        var take = (int)Math.Min(fileLength, windowSize);
        var buffer = GC.AllocateUninitializedArray<byte>(take);
        var tail = buffer.AsSpan(0, RandomAccess.Read(file, buffer, fileLength - take));
        var isWholeFile = take == fileLength;
        long lastCall = 0, ttl = 0;
        var lineCount = 0;
        for(var lineEnd = tail.Length; lineCount < 20;) {
          var newline = tail[..lineEnd].LastIndexOf((byte)'\n');
          if(newline < 0 && !isWholeFile) break;
          var line = tail[(newline + 1)..lineEnd];
          lineEnd = newline;
          if(line.IndexOfAnyExcept(" \t\r\n"u8) >= 0) {
            lineCount++;
            try {
              long timestamp = 0;
              ulong oneHourTokens = 0, fiveMinTokens = 0;
              var json = new JsonWalk(line);
              while(json.Next()) {
                if(json.Depth == 1) {
                  if(lastCall == 0 && json.Type == JsonTokenType.String && json.Name.SequenceEqual("timestamp"u8)) {
                    // ISO-8601: yyyy-MM-ddTHH:mm:ss[.fff][Z|+hh:mm|-hh:mm]
                    var iso = json.Value;
                    var utc = new DateTime(Digits.Fixed(iso, 0, 4), Digits.Fixed(iso, 5, 2), Digits.Fixed(iso, 8, 2),
                      Digits.Fixed(iso, 11, 2), Digits.Fixed(iso, 14, 2), Digits.Fixed(iso, 17, 2), DateTimeKind.Utc);
                    var signAt = iso[19..].IndexOfAny("+-"u8);
                    var offsetSeconds = signAt < 0 ? 0
                      : (Digits.Fixed(iso, 20 + signAt, 2) * 60 + Digits.Fixed(iso, 23 + signAt, 2)) * (iso[19 + signAt] == '-' ? -60 : 60);
                    timestamp = UnixSeconds(utc.Ticks) - offsetSeconds;
                  }
                } else if(json.Depth == 4 && json.ContainerAt(3) == Container.CacheCreation
                    && json.ContainerAt(2) == Container.Usage && json.ContainerAt(1) == Container.Message) {
                  if(json.Name.SequenceEqual("ephemeral_1h_input_tokens"u8)) oneHourTokens = Digits.Leading(json.Value);
                  else if(json.Name.SequenceEqual("ephemeral_5m_input_tokens"u8)) fiveMinTokens = Digits.Leading(json.Value);
                }
              }
              if(lastCall == 0) lastCall = timestamp;
              if(ttl == 0) ttl = oneHourTokens > 0 ? 3600 : fiveMinTokens > 0 ? 300 : 0;
            } catch { }
            if(lastCall != 0 && ttl != 0) return (lastCall, ttl);
          }
          if(newline < 0) return null;
        }
        if(lineCount >= 20) return null;
      }
    } catch {
      return null;
    }
  }
}

[InlineArray(8)]
struct ContainerStack { byte _; }

/// <summary>Yields every object property; <see cref="ContainerAt"/> gives the <see cref="Container"/> id per depth, 0 for unknown or array.</summary>
ref struct JsonWalk(ReadOnlySpan<byte> json)
{
  Utf8JsonReader reader = new(json);
  ContainerStack containers;
  public int Depth;
  public ReadOnlySpan<byte> Name;
  public JsonTokenType Type => reader.TokenType;
  public ReadOnlySpan<byte> Value => reader.ValueSpan;
  public string? GetString() => reader.GetString();
  public byte ContainerAt(int depth) => containers[depth];

  public bool Next() {
    while(reader.Read()) {
      var depth = reader.CurrentDepth;
      if(depth >= 8) continue;
      switch(reader.TokenType) {
        case JsonTokenType.StartObject:
        case JsonTokenType.StartArray:
          containers[depth] = 0;
          break;
        case JsonTokenType.PropertyName:
          Depth = depth;
          Name = reader.ValueSpan;
          reader.Read();
          if(reader.TokenType == JsonTokenType.StartArray) {
            containers[depth] = 0;
            break;
          }
          if(reader.TokenType == JsonTokenType.StartObject) containers[depth] = Container.Of(Name);
          return true;
      }
    }
    return false;
  }
}

/// <summary>Ids for the JSON object names the walker tracks.</summary>
static class Container
{
  public const byte Cost = 1, ContextWindow = 2, CurrentUsage = 3, Model = 4, Effort = 5, Thinking = 6, Message = 7, Usage = 8, CacheCreation = 9;

  public static byte Of(ReadOnlySpan<byte> name) =>
    name.SequenceEqual("cost"u8) ? Cost :
    name.SequenceEqual("context_window"u8) ? ContextWindow :
    name.SequenceEqual("current_usage"u8) ? CurrentUsage :
    name.SequenceEqual("model"u8) ? Model :
    name.SequenceEqual("effort"u8) ? Effort :
    name.SequenceEqual("thinking"u8) ? Thinking :
    name.SequenceEqual("message"u8) ? Message :
    name.SequenceEqual("usage"u8) ? Usage :
    name.SequenceEqual("cache_creation"u8) ? CacheCreation : (byte)0;
}

static class Digits
{
  // "12.5" -> 12, "null"/"-3" -> 0.
  public static ulong Leading(ReadOnlySpan<byte> text) {
    ulong value = 0;
    foreach(var c in text) {
      var digit = (uint)(c - '0');
      if(digit > 9) break;
      value = value * 10 + digit;
    }
    return value;
  }

  // Exactly `count` digits at `start`, throws on non-digit.
  public static int Fixed(ReadOnlySpan<byte> text, int start, int count) {
    var value = 0;
    for(var i = start; i < start + count; i++) {
      var digit = (uint)(text[i] - '0');
      if(digit > 9) throw new FormatException();
      value = value * 10 + (int)digit;
    }
    return value;
  }
}

ref struct AnsiWriter(Span<byte> buffer)
{
  readonly Span<byte> buffer = buffer;
  int pos;
  int sectionCount;

  public ReadOnlySpan<byte> Written => buffer[..pos];

  public void Write(scoped ReadOnlySpan<byte> bytes) {
    bytes.CopyTo(buffer[pos..]);
    pos += bytes.Length;
  }

  public void Open(ReadOnlySpan<byte> code) {
    Write("\e["u8);
    Write(code);
    buffer[pos++] = (byte)'m';
  }

  public void Reset() => Write("\e[0m"u8);

  public void Color(ReadOnlySpan<byte> code, scoped ReadOnlySpan<byte> text) {
    Open(code);
    Write(text);
    Reset();
  }

  public void Color(ReadOnlySpan<byte> code, ulong value, byte separator = 0, int minDigits = 1) {
    Open(code);
    Number(value, separator, minDigits);
    Reset();
  }

  public void Section() {
    if(sectionCount++ > 0) Color(Ansi.LPurple, "|"u8);
  }

  public void UsagePart(ReadOnlySpan<byte> label, ulong value, ref bool any) {
    if(value == 0) return;
    if(any) Write("; "u8);
    any = true;
    Color(Ansi.ItalicBlue, label);
    Color(Ansi.LBlue, ":"u8);
    Color(Ansi.Olive, value, (byte)'_');
  }

  public void ModelPart(scoped ReadOnlySpan<byte> text, ref bool any) {
    if(text.IsEmpty) return;
    if(any) Color(Ansi.DWhite, ":"u8);
    any = true;
    Color(Ansi.Purple, text);
  }

  // Right-to-left into exact-length slot; separator != 0 groups by 3, minDigits pads with '0'.
  public void Number(ulong value, byte separator = 0, int minDigits = 1) {
    var digitCount = 1;
    for(var rest = value; rest >= 10; rest /= 10) digitCount++;
    if(digitCount < minDigits) digitCount = minDigits;
    var start = pos;
    pos += separator == 0 ? digitCount : digitCount + (digitCount - 1) / 3;
    for(int i = pos - 1, inGroup = 0; i >= start; inGroup++) {
      if(inGroup == 3 && separator != 0) {
        buffer[i--] = separator;
        inGroup = 0;
      }
      (value, var digit) = Math.DivRem(value, 10);
      buffer[i--] = (byte)('0' + digit);
    }
  }
}

static class Ansi
{
  public static ReadOnlySpan<byte> Green => "0;32"u8;
  public static ReadOnlySpan<byte> Yellow => "0;33"u8;
  public static ReadOnlySpan<byte> DYellow => "2;33"u8;
  public static ReadOnlySpan<byte> ItalicBlue => "0;3;34"u8;
  public static ReadOnlySpan<byte> LBlue => "1;34"u8;
  public static ReadOnlySpan<byte> Purple => "0;35"u8;
  public static ReadOnlySpan<byte> LPurple => "1;35"u8;
  public static ReadOnlySpan<byte> Cyan => "0;36"u8;
  public static ReadOnlySpan<byte> LRed => "1;31"u8;
  public static ReadOnlySpan<byte> LWhite => "1;37"u8;
  public static ReadOnlySpan<byte> DWhite => "2;37"u8;
  public static ReadOnlySpan<byte> Olive => "38;2;128;128;0"u8;
  public static ReadOnlySpan<byte> Orange => "38;5;172"u8;
  public static ReadOnlySpan<byte> Italic => "3"u8;
}

static class StdIo
{
  // Fills `buffer`, moves to a 2x heap array only if stdin outgrows it.
  public static Span<byte> ReadAll(Span<byte> buffer) {
    using var stdin = Console.OpenStandardInput();
    var length = 0;
    while(true) {
      if(length == buffer.Length) {
        var bigger = GC.AllocateUninitializedArray<byte>(length * 2);
        buffer.CopyTo(bigger);
        buffer = bigger;
      }
      var read = stdin.Read(buffer[length..]);
      if(read == 0) break;
      length += read;
    }
    return buffer[..length];
  }

  public static void Write(ReadOnlySpan<byte> bytes) {
    using var stdout = Console.OpenStandardOutput();
    stdout.Write(bytes);
  }
}
