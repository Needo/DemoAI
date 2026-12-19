using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.RegularExpressions;

/// <summary>
/// Serves the live log stream to the Angular Logs page. Reads the current Serilog
/// rolling file (logs/demoai-YYYYMMDD.log) rather than the three separate diag files
/// it replaced, so one request's whole story - auth, EF, Hermes - arrives in order
/// and shares a correlation id.
///
/// The sink is opened with shared:true, so FileShare.ReadWrite here is required;
/// reading without it throws IOException while the API is actively writing.
/// </summary>
[Authorize]
[ApiController]
[Route("api/logs")]
public class LogsController : ControllerBase
{
    private const string LogDirName = "logs";
    private const string FilePrefix = "demoai-";
    private const int DefaultHistoryLines = 500;
    private static readonly Regex LevelToken = new(@"\[(\d{2}:\d{2}:\d{2}) (\w{3})\]", RegexOptions.Compiled);
    // Marks the first physical line of a Serilog event; continuation lines (exception
    // stack traces, multi-line SQL) do not match, which is how whole events are detected.
    private static readonly Regex HeaderToken = new(@"^\[\d{2}:\d{2}:\d{2} \w{3}\]", RegexOptions.Compiled);

    private readonly IConfiguration _configuration;
    private readonly IWebHostEnvironment _env;

    public LogsController(IWebHostEnvironment env, IConfiguration configuration)
    {
        _env = env;
        _configuration = configuration;
    }

    private string LogDirectory => Path.GetFullPath(Path.Combine(
        _env.ContentRootPath, _configuration["Serilog:FileDirectory"] ?? LogDirName));

    /// <summary>Lists available log files, newest first, so the UI can offer a picker.</summary>
    [HttpGet]
    public IActionResult List()
    {
        var dir = LogDirectory;
        if (!Directory.Exists(dir)) return Ok(Array.Empty<object>());
        var files = Directory.EnumerateFiles(dir, FilePrefix + "*.log")
            .Select(Path.GetFileName!)
            .OrderByDescending(n => n, StringComparer.OrdinalIgnoreCase)
            .Select(name => new { name })
            .ToList();
        return Ok(files);
    }

    /// <summary>
    /// Streams log lines as Server-Sent Events. Optional query filters:
    ///   level=trace|debug|info|warn|error  (minimum severity)
    ///   q=text                             (case-insensitive substring, e.g. a correlation id)
    ///   tail=N                             (lines of existing history to replay; default 500,
    ///                                       0 or "all" replays the whole file)
    /// </summary>
    [HttpGet("stream")]
    public async Task Stream(
        [FromQuery] string? file = null,
        [FromQuery] string? level = null,
        [FromQuery] string? q = null,
        [FromQuery] string? tail = null,
        CancellationToken cancellationToken = default)
    {
        var path = ResolvePath(file);
        if (path == null) { Response.StatusCode = 404; return; }

        var minLevel = ParseLevel(level);
        var filter = string.IsNullOrWhiteSpace(q) ? null : q.Trim().ToLowerInvariant();

        Response.Headers.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        // Replay the tail of existing history first so the page shows what already
        // happened - a failure that occurred before it was opened is otherwise invisible.
        // Starting at end-of-file meant exactly that: an edit failed, the log recorded it,
        // and the Logs page stayed blank because it only ever looked at new bytes.
        long position = 0;
        if (System.IO.File.Exists(path))
        {
            var history = ReadHistoryTail(path, ParseTailCount(tail));
            foreach (var line in history)
            {
                if (!Matches(line, minLevel, filter)) continue;
                await WriteEventAsync(line, cancellationToken);
            }
            position = new FileInfo(path).Length;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            // Re-resolve each pass: the sink rolls over at midnight or on the size
            // limit, and the newest file may change while this stream is open.
            var current = ResolvePath(file) ?? path;
            if (System.IO.File.Exists(current))
            {
                try
                {
                    await using var fs = new FileStream(current, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    if (fs.Length < position) position = 0;   // file truncated/rotated
                    fs.Position = position;
                    using var reader = new StreamReader(fs);
                    string? line;
                    while ((line = await reader.ReadLineAsync(cancellationToken)) != null)
                    {
                        position = fs.Position;
                        if (!Matches(line, minLevel, filter)) continue;
                        await WriteEventAsync(line, cancellationToken);
                    }
                }
                catch (IOException ex)
                {
                    // A rollover race can briefly make the file unavailable. Log and keep
                    // the stream alive rather than killing the connection.
                    HttpContext.RequestServices
                        .GetRequiredService<ILogger<LogsController>>()
                        .LogDebug(ex, "Log tail temporarily unavailable for {File}", current);
                }
            }

            try { await Task.Delay(500, cancellationToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task WriteEventAsync(string line, CancellationToken cancellationToken)
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(
            new { line, level = ExtractLevel(line), time = ExtractTime(line) });
        await Response.WriteAsync($"data: {payload}\n\n", cancellationToken);
        await Response.Body.FlushAsync(cancellationToken);
    }

    private static int ParseTailCount(string? tail)
    {
        if (string.IsNullOrWhiteSpace(tail)) return DefaultHistoryLines;
        if (tail.Equals("all", StringComparison.OrdinalIgnoreCase)) return int.MaxValue;
        return int.TryParse(tail, out var n) && n >= 0 ? n : DefaultHistoryLines;
    }

    /// <summary>
    /// Returns the last <paramref name="maxLines"/> lines of a multi-line log file.
    /// Serilog writes exceptions as many physical lines per event, so history is read
    /// in fixed-size blocks from the end and only complete events are kept: a block is
    /// accepted once it starts on an output-template header line ("[HH:mm:ss LVL]").
    /// </summary>
    private static List<string> ReadHistoryTail(string path, int maxLines)
    {
        var result = new List<string>();
        if (maxLines == 0 || !System.IO.File.Exists(path)) return result;

        // Read backwards in growing blocks until the whole file is covered.
        const int BlockSize = 64 * 1024;
        long length = new FileInfo(path).Length;

        for (long offset = length; offset > 0;)
        {
            var take = (int)Math.Min(BlockSize, offset);
            offset -= take;

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            fs.Position = offset;
            using var reader = new StreamReader(fs);
            var chunk = reader.ReadToEnd();

            var lines = chunk.Replace("\r\n", "\n").Split('\n');
            // The byte offset may have landed mid-line; drop that partial first line.
            if (offset > 0 && lines.Length > 1) lines = lines[1..];

            result.AddRange(lines.Reverse());
            if (result.Count >= maxLines) break;

            // Keep only whole events: a complete tail must begin on a header line, so
            // an exception's continuation lines are not cut off from their parent event.
            if (offset == 0 || HeaderToken.IsMatch(lines[0])) break;
        }

        result.Reverse();
        var kept = result.Skip(Math.Max(0, result.Count - maxLines)).ToList();
        while (kept.Count > 0 && !HeaderToken.IsMatch(kept[0])) kept.RemoveAt(0);
        return kept;
    }

    private string? ResolvePath(string? file)
    {
        var dir = LogDirectory;
        if (!Directory.Exists(dir)) return null;

        if (!string.IsNullOrWhiteSpace(file))
        {
            // Reject anything that could escape the log directory.
            var name = Path.GetFileName(file);
            if (!name.StartsWith(FilePrefix, StringComparison.OrdinalIgnoreCase)
                || !name.EndsWith(".log", StringComparison.OrdinalIgnoreCase))
                return null;
            var candidate = Path.GetFullPath(Path.Combine(dir, name));
            if (!candidate.StartsWith(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase)) return null;
            return candidate;
        }

        // Default: the newest log file.
        return Directory.EnumerateFiles(dir, FilePrefix + "*.log")
            .OrderByDescending(f => f, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static string? ExtractLevel(string line)
    {
        var m = LevelToken.Match(line);
        return m.Success ? m.Groups[2].Value : null;
    }

    private static string? ExtractTime(string line)
    {
        var m = LevelToken.Match(line);
        return m.Success ? m.Groups[1].Value : null;
    }

    private static LogLevel? ParseLevel(string? level) => level?.ToLowerInvariant() switch
    {
        "trace" => Microsoft.Extensions.Logging.LogLevel.Trace,
        "debug" or "dbug" => Microsoft.Extensions.Logging.LogLevel.Debug,
        "info" => Microsoft.Extensions.Logging.LogLevel.Information,
        "warn" => Microsoft.Extensions.Logging.LogLevel.Warning,
        "error" or "err" => Microsoft.Extensions.Logging.LogLevel.Error,
        "fatal" or "crit" => Microsoft.Extensions.Logging.LogLevel.Critical,
        _ => null
    };

    private static bool Matches(string line, LogLevel? minLevel, string? filter)
    {
        if (minLevel != null)
        {
            var actual = ParseLevel(ExtractLevel(line));
            // Lines with no recognisable level pass through rather than disappearing.
            if (actual != null && actual < minLevel) return false;
        }
        if (filter != null && !line.ToLowerInvariant().Contains(filter)) return false;
        return true;
    }
}
