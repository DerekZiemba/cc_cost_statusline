/**statusline-v3

Build:
  Windows:   dotnet publish dotnet/statusline.cs -c Release -f net11.0 -r win-x64 -o   target/dotnet  -> target/dotnet/statusline.exe
  Linux/WSL: dotnet publish dotnet/statusline.cs -c Release -f net11.0 -r linux-x64 -o target/dotnet  -> target/dotnet/statusline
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
#:property StripSymbols=true
#:property ServerGarbageCollection=false
#:property ConcurrentGarbageCollection=false
#:property TieredCompilation=false
#:property EventSourceSupport=false
#:property UseSystemResourceKeys=true
#:property HttpActivityPropagationSupport=false
#:property AutoreleasePoolSupport=false
#:property EnableUnsafeUTF7Encoding=false
#:property EnableUnsafeBinaryFormatterSerialization=false
#:property MetadataUpdaterSupport=false
#:property EnablePreviewFeatures=true
#:property UseRuntimeAsync=true
#:property Features=runtime-async=on
#:property AllowUnsafeBlocks=true
#:property StackTraceSupport=false
#:property IlcFoldIdenticalMethodBodies=true

using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

using UTF8 = System.Span<byte>;
using UTF8Str = System.ReadOnlySpan<byte>;

[module: SkipLocalsInit]

return Run();

static int Run() {
  const int OutputSize = 4096;
  UTF8    buffer = stackalloc byte[1 << 16];
  UTF8Str input  = ReadAllStdIn(buffer);
  if (input.IndexOfAnyExcept(" \t\r\n"u8) < 0) return 0;

  // Output reuses the stack buffer's unused tail. Input that outgrew the buffer lives on the heap.
  UTF8 outputBuffer = buffer.Length - input.Length >= OutputSize ? buffer[input.Length..] : new byte[OutputSize];
  Write(TryRender(input, outputBuffer));
  return 0;
}

/** Fills `buffer`, moves to a 2x heap array only if stdin outgrows it. */
static UTF8 ReadAllStdIn(UTF8 buffer) {
  using Stream stdin = Console.OpenStandardInput();
  int length = 0;
  while (true) {
    if (length == buffer.Length) {
      UTF8 bigger = GC.AllocateUninitializedArray<byte>(length * 2);
      buffer.CopyTo(bigger);
      buffer = bigger;
    }
    int read = stdin.Read(buffer[length..]);
    if (read == 0) return buffer[..length];

    length += read;
  }
}

static void Write(UTF8Str bytes) {
  using Stream stdout = Console.OpenStandardOutput();
  stdout.Write(bytes);
}

/** Rendered statusline, or the raw input when it can't be parsed or rendered. */
static UTF8Str TryRender(UTF8Str input, UTF8 outputBuffer) {
  try {
    Input      parsed = new(input);
    AnsiWriter output = new(outputBuffer);
    Render(in parsed, ref output);
    return output.Written;
  } catch {
    return input;
  }
}

static void Render(in Input input, ref AnsiWriter output) {
  output.Color(Ansi.LPurple, "["u8);

  if (!input.CostText.IsEmpty) {
    ulong cents = Cents(input.CostText);
    output.Section();
    output.Open(Ansi.Green);
    output.Write("$"u8);
    output.Number(cents / 100, (byte)',');
    output.Write("."u8);
    output.Number(cents % 100, 0, 2);
    output.Reset();
  }

  if (input.HasWindow) {
    ulong   percent    = Digits.Leading(input.PercentText);
    UTF8Str totalColor = percent >= 80 ? Ansi.LRed : percent >= 50 ? Ansi.Orange : input.Exceeds200k ? Ansi.Yellow : Ansi.Green;
    output.Section();
    output.Color(Ansi.Cyan, "Tokens"u8);
    output.Write(":"u8);
    output.Color(totalColor, input.TotalIn + input.TotalOut, (byte)'_');
    if (!input.PercentText.IsEmpty) {
      output.Write(" "u8);
      output.Open(Ansi.Yellow);
      output.Color(Ansi.Italic, input.PercentText);
      output.Reset();
      output.Color(Ansi.DYellow, "%"u8);
    }
    ulong fresh = input.UsageIn + input.UsageOut;
    // OR of the counts is nonzero iff any count is nonzero.
    if (input.HasUsage && (input.CacheRead | input.CacheWrite | fresh) != 0) {
      bool any = false;
      output.Section();
      output.UsagePart("read"u8, input.CacheRead, ref any);
      output.UsagePart("write"u8, input.CacheWrite, ref any);
      output.UsagePart("new"u8, fresh, ref any);
    }
  }

  if (!input.ModelId.IsEmpty || !input.EffortLevel.IsEmpty || input.Thinking || input.FastMode) {
    bool any = false;
    output.Section();
    output.ModelPart(input.ModelId, ref any);
    output.ModelPart(input.EffortLevel, ref any);
    if (input.Thinking) output.ModelPart("thinking"u8, ref any);
    if (input.FastMode) output.ModelPart("fast"u8, ref any);
  }

  bool expired = false;
  if (!string.IsNullOrEmpty(input.TranscriptPath) && LastUsage(input.TranscriptPath) is CacheTimer timer) {
    long remaining = timer.Ttl - (UnixSeconds(DateTime.UtcNow.Ticks) - timer.LastCall);
    output.Section();
    if (remaining <= 0) {
      ulong overdue = (ulong)-remaining;
      expired = true;
      output.Color(Ansi.LWhite, "!!EXPIRED"u8);
      output.Color(Ansi.Orange, ": "u8);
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
  if (expired) {
    output.Color(Ansi.LRed, "WARNING "u8);
    output.Color(Ansi.Orange, "EXPIRED:"u8);
    output.Open(Ansi.Italic);
    output.Color(Ansi.LWhite, "Next Prompt will reparse all tokens at full price!"u8);
    output.Reset();
    output.Write("\n"u8);
  }
}

/** "12.345" -> 1235, rounded half up. Exponent or negative forms -> 0. */
static ulong Cents(UTF8Str costText) {
  if (costText.IndexOfAny("eE-"u8) >= 0) return 0;

  UTF8 fraction = [(byte)'0', (byte)'0', (byte)'0'];
  int  dot      = costText.IndexOf((byte)'.');
  if (dot >= 0) {
    UTF8Str afterDot = costText[(dot + 1)..];
    afterDot[..Math.Min(3, afterDot.Length)].CopyTo(fraction);
  }
  return Digits.Leading(costText) * 100 + (Digits.Leading(fraction) + 5) / 10;
}

static long UnixSeconds(long ticks) => (ticks - DateTime.UnixEpoch.Ticks) / TimeSpan.TicksPerSecond;

/** Prompt-cache timer from the newest transcript entries, or null when unknown or unreadable. */
static CacheTimer? LastUsage(string path) {
  try {
    return ReadLastUsage(ToLocalPath(path));
  } catch {
    return null;
  }
}

/** WSL interop runs the Windows exe with a Linux transcript_path. */
static string ToLocalPath(string path) {
  if (!OperatingSystem.IsWindows() || !path.StartsWith('/')) return path;

  if (path.Length > 6 && path.StartsWith("/mnt/", StringComparison.Ordinal) && char.IsAsciiLetter(path[5]) && path[6] == '/') {
    return string.Concat(path.AsSpan(5, 1), ":", path.AsSpan(6));
  }
  string? distro = Environment.GetEnvironmentVariable("WSL_DISTRO_NAME");
  if (!string.IsNullOrEmpty(distro)) return @"\\wsl.localhost\" + distro + path;

  foreach (string root in Directory.EnumerateDirectories(@"\\wsl.localhost\")) {
    if (File.Exists(root + path)) return root + path;
  }
  return path;
}

/** Scans last 20 non-blank lines, newest first. Reads tail only, growing 8x until a full line window fits. */
static CacheTimer? ReadLastUsage(string path) {
  const int MaxLines = 20;
  using SafeFileHandle file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
  long fileLength = RandomAccess.GetLength(file);
  // Window grows 8x per pass.
  for (long windowSize = 1 << 16; ; windowSize <<= 3) {
    int     take        = (int)Math.Min(fileLength, windowSize);
    byte[]  buffer      = GC.AllocateUninitializedArray<byte>(take);
    UTF8Str tail        = buffer.AsSpan(0, RandomAccess.Read(file, buffer, fileLength - take));
    bool    isWholeFile = take == fileLength;
    long    lastCall    = 0, ttl = 0;
    int     lineCount   = 0;
    for (int lineEnd = tail.Length; lineCount < MaxLines;) {
      int newline = tail[..lineEnd].LastIndexOf((byte)'\n');
      // Window start may cut this line off: grow the window instead.
      if (newline < 0 && !isWholeFile) break;

      UTF8Str line = tail[(newline + 1)..lineEnd];
      lineEnd = newline;
      if (line.IndexOfAnyExcept(" \t\r\n"u8) >= 0) {
        lineCount++;
        ReadEntry(line, ref lastCall, ref ttl);
        if (lastCall != 0 && ttl != 0) return new CacheTimer(lastCall, ttl);
      }
      if (newline < 0) return null;
    }
    if (lineCount >= MaxLines) return null;
  }
}

/** Fills whichever of `lastCall` / `ttl` is still 0 from one transcript line. Malformed lines are skipped. */
static void ReadEntry(UTF8Str line, ref long lastCall, ref long ttl) {
  try {
    long     timestamp     = 0;
    ulong    oneHourTokens = 0, fiveMinTokens = 0;
    JsonWalk json          = new(line);
    while (json.Next()) {
      if (json.Depth == 1) {
        if (lastCall == 0 && json.Type == JsonTokenType.String && json.Name.SequenceEqual("timestamp"u8)) {
          timestamp = ParseIsoSeconds(json.Value);
        }
      } else if (json.Depth == 4 && json.ContainerAt(3) == JsonID.CacheCreation
          && json.ContainerAt(2) == JsonID.Usage && json.ContainerAt(1) == JsonID.Message) {
        if (json.Name.SequenceEqual("ephemeral_1h_input_tokens"u8)) oneHourTokens = Digits.Leading(json.Value);
        else if (json.Name.SequenceEqual("ephemeral_5m_input_tokens"u8)) fiveMinTokens = Digits.Leading(json.Value);
      }
    }
    if (lastCall == 0) lastCall = timestamp;
    if (ttl == 0) ttl = oneHourTokens > 0 ? 3600 : fiveMinTokens > 0 ? 300 : 0;
  } catch { }
}

/** ISO-8601 `yyyy-MM-ddTHH:mm:ss[.fff][Z|+hh:mm|-hh:mm]` -> Unix seconds. Throws on malformed input. */
static long ParseIsoSeconds(UTF8Str iso) {
  DateTime utc = new(Digits.Fixed(iso, 0, 4), Digits.Fixed(iso, 5, 2), Digits.Fixed(iso, 8, 2),
    Digits.Fixed(iso, 11, 2), Digits.Fixed(iso, 14, 2), Digits.Fixed(iso, 17, 2), DateTimeKind.Utc);
  int signAt = iso[19..].IndexOfAny("+-"u8);
  if (signAt < 0) return UnixSeconds(utc.Ticks);

  signAt += 19;
  int offsetSeconds = (Digits.Fixed(iso, signAt + 1, 2) * 60 + Digits.Fixed(iso, signAt + 4, 2)) * (iso[signAt] == '-' ? -60 : 60);
  return UnixSeconds(utc.Ticks) - offsetSeconds;
}

record struct CacheTimer(long LastCall, long Ttl);

/** JSON object names <see cref="JsonWalk"/> tracks per depth. */
enum JsonID : byte {
  Unknown, Cost, ContextWindow, CurrentUsage, Model, Effort, Thinking, Message, Usage, CacheCreation
}

/** Statusline stdin fields. Text fields are slices of the input JSON, so the input must outlive this. */
ref struct Input {
  public UTF8Str CostText, PercentText, ModelId, EffortLevel;
  public ulong   TotalIn, TotalOut, CacheRead, CacheWrite, UsageIn, UsageOut;
  public bool    HasWindow, HasUsage, Exceeds200k, Thinking, FastMode;
  public string? TranscriptPath;

  public Input(UTF8Str json) {
    JsonWalk walk = new(json);
    while (walk.Next()) {
      int           depth   = walk.Depth;
      UTF8Str       name    = walk.Name;
      JsonTokenType type    = walk.Type;
      bool          inUsage = depth >= 2 && walk.ContainerAt(2) == JsonID.CurrentUsage && walk.ContainerAt(1) == JsonID.ContextWindow;
      if (type == JsonTokenType.StartObject) {
        if (depth == 1 && walk.ContainerAt(1) == JsonID.ContextWindow) HasWindow = true;
        else if (depth == 2 && inUsage) HasUsage = true;
        continue;
      }

      bool isNumber = type == JsonTokenType.Number;
      bool isString = type == JsonTokenType.String;
      if (depth == 1) {
        if (name.SequenceEqual("exceeds_200k_tokens"u8)) Exceeds200k = type == JsonTokenType.True;
        else if (name.SequenceEqual("fast_mode"u8)) FastMode = type == JsonTokenType.True;
        else if (isString && name.SequenceEqual("transcript_path"u8)) TranscriptPath = walk.GetString();
      } else if (depth == 2) {
        switch (walk.ContainerAt(1)) {
          case JsonID.Cost:
            if (isNumber && name.SequenceEqual("total_cost_usd"u8)) CostText = walk.Value;
            break;

          case JsonID.ContextWindow:
            if (name.SequenceEqual("total_input_tokens"u8)) TotalIn = Digits.Leading(walk.Value);
            else if (name.SequenceEqual("total_output_tokens"u8)) TotalOut = Digits.Leading(walk.Value);
            else if (isNumber && name.SequenceEqual("used_percentage"u8)) PercentText = walk.Value;
            break;

          case JsonID.Model:
            if (isString && name.SequenceEqual("id"u8)) ModelId = walk.Value;
            break;

          case JsonID.Effort:
            if (isString && name.SequenceEqual("level"u8)) EffortLevel = walk.Value;
            break;

          case JsonID.Thinking:
            if (name.SequenceEqual("enabled"u8)) Thinking = type == JsonTokenType.True;
            break;
        }
      } else if (depth == 3 && inUsage) {
        if (name.SequenceEqual("cache_read_input_tokens"u8)) CacheRead = Digits.Leading(walk.Value);
        else if (name.SequenceEqual("cache_creation_input_tokens"u8)) CacheWrite = Digits.Leading(walk.Value);
        else if (name.SequenceEqual("input_tokens"u8)) UsageIn = Digits.Leading(walk.Value);
        else if (name.SequenceEqual("output_tokens"u8)) UsageOut = Digits.Leading(walk.Value);
      }
    }
  }
}

[InlineArray(JsonWalk.MaxDepth)]
struct ContainerStack { JsonID _; }

/** Yields every object property. <see cref="ContainerAt"/> gives the <see cref="JsonID"/> per depth, Unknown for arrays. */
ref struct JsonWalk(UTF8Str json) {
  public const int MaxDepth = 8;

  Utf8JsonReader reader = new(json);
  ContainerStack containers;
  public int     Depth;
  public UTF8Str Name;

  public readonly JsonTokenType Type  => reader.TokenType;
  public readonly UTF8Str       Value => reader.ValueSpan;

  public string? GetString() => reader.GetString();
  public readonly JsonID ContainerAt(int depth) => containers[depth];

  public bool Next() {
    while (reader.Read()) {
      int depth = reader.CurrentDepth;
      if (depth >= MaxDepth) continue;

      switch (reader.TokenType) {
        case JsonTokenType.StartObject:
        case JsonTokenType.StartArray:
          containers[depth] = JsonID.Unknown;
          break;

        case JsonTokenType.PropertyName:
          Depth = depth;
          Name  = reader.ValueSpan;
          reader.Read();
          containers[depth] = reader.TokenType == JsonTokenType.StartObject ? IdOf(Name) : JsonID.Unknown;
          return true;
      }
    }
    return false;
  }

  static JsonID IdOf(UTF8Str name) =>
    name.SequenceEqual("cost"u8) ? JsonID.Cost
    : name.SequenceEqual("context_window"u8) ? JsonID.ContextWindow
    : name.SequenceEqual("current_usage"u8) ? JsonID.CurrentUsage
    : name.SequenceEqual("model"u8) ? JsonID.Model
    : name.SequenceEqual("effort"u8) ? JsonID.Effort
    : name.SequenceEqual("thinking"u8) ? JsonID.Thinking
    : name.SequenceEqual("message"u8) ? JsonID.Message
    : name.SequenceEqual("usage"u8) ? JsonID.Usage
    : name.SequenceEqual("cache_creation"u8) ? JsonID.CacheCreation
    : JsonID.Unknown;
}

static class Digits {
  /** "12.5" -> 12, "null"/"-3" -> 0. */
  public static ulong Leading(UTF8Str text) {
    ulong value = 0;
    foreach (byte c in text) {
      uint digit = (uint)(c - '0');
      if (digit > 9) break;

      value = value * 10 + digit;
    }
    return value;
  }

  /** Exactly `count` digits at `start`, throws on non-digit. */
  public static int Fixed(UTF8Str text, int start, int count) {
    int value = 0;
    for (int i = start; i < start + count; i++) {
      uint digit = (uint)(text[i] - '0');
      if (digit > 9) throw new FormatException();

      value = value * 10 + (int)digit;
    }
    return value;
  }
}

ref struct AnsiWriter(UTF8 buffer) {
  readonly UTF8 buffer = buffer;
  int pos;
  int sectionCount;

  public readonly UTF8Str Written => buffer[..pos];

  public void Write(scoped UTF8Str bytes) {
    bytes.CopyTo(buffer[pos..]);
    pos += bytes.Length;
  }

  public void Open(scoped UTF8Str code) {
    Write("\e["u8);
    Write(code);
    buffer[pos++] = (byte)'m';
  }

  public void Reset() => Write("\e[0m"u8);

  public void Color(scoped UTF8Str code, scoped UTF8Str text) {
    Open(code);
    Write(text);
    Reset();
  }

  public void Color(scoped UTF8Str code, ulong value, byte separator = 0, int minDigits = 1) {
    Open(code);
    Number(value, separator, minDigits);
    Reset();
  }

  public void Section() {
    if (sectionCount++ > 0) Color(Ansi.LPurple, "|"u8);
  }

  public void UsagePart(scoped UTF8Str label, ulong value, ref bool any) {
    if (value == 0) return;

    if (any) Write("; "u8);
    any = true;
    Color(Ansi.ItalicBlue, label);
    Color(Ansi.LBlue, ":"u8);
    Color(Ansi.Olive, value, (byte)'_');
  }

  public void ModelPart(scoped UTF8Str text, ref bool any) {
    if (text.IsEmpty) return;

    if (any) Color(Ansi.DWhite, ":"u8);
    any = true;
    Color(Ansi.Purple, text);
  }

  /** Right-to-left into exact-length slot. `separator` != 0 groups by 3, `minDigits` pads with '0'. */
  public void Number(ulong value, byte separator = 0, int minDigits = 1) {
    int digitCount = 1;
    for (ulong rest = value; rest >= 10; rest /= 10) {
      digitCount++;
    }
    if (digitCount < minDigits) digitCount = minDigits;
    int start = pos;
    pos += separator == 0 ? digitCount : digitCount + (digitCount - 1) / 3;
    for (int i = pos - 1, inGroup = 0; i >= start; inGroup++) {
      if (inGroup == 3 && separator != 0) {
        buffer[i--] = separator;
        inGroup     = 0;
      }
      (value, ulong digit) = Math.DivRem(value, 10);
      buffer[i--] = (byte)('0' + digit);
    }
  }
}

static class Ansi {
  public static UTF8Str Green      => "0;32"u8;
  public static UTF8Str Yellow     => "0;33"u8;
  public static UTF8Str DYellow    => "2;33"u8;
  public static UTF8Str ItalicBlue => "0;3;34"u8;
  public static UTF8Str LBlue      => "1;34"u8;
  public static UTF8Str Purple     => "0;35"u8;
  public static UTF8Str LPurple    => "1;35"u8;
  public static UTF8Str Cyan       => "0;36"u8;
  public static UTF8Str LRed       => "1;31"u8;
  public static UTF8Str LWhite     => "1;37"u8;
  public static UTF8Str DWhite     => "2;37"u8;
  public static UTF8Str Olive      => "38;2;128;128;0"u8;
  public static UTF8Str Orange     => "38;5;172"u8;
  public static UTF8Str Italic     => "3"u8;
}
