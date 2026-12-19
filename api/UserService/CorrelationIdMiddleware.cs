using System.Diagnostics;

/// <summary>
/// Stamps every request with a correlation id and pushes it into the Serilog
/// LogContext, so all log events produced while handling one request - auth
/// failures, EF queries, Hermes calls - share an id that can be searched for
/// in the log files and in the Logs page.
///
/// If the caller already sent X-Correlation-Id (for example the Angular client or
/// another service), that value is reused so a single user action can be traced
/// across components. Values are sanitised to keep the log line parseable.
/// </summary>
public class CorrelationIdMiddleware
{
    public const string HeaderName = "X-Correlation-Id";

    private readonly RequestDelegate _next;
    public CorrelationIdMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context)
    {
        var incoming = context.Request.Headers[HeaderName].ToString();
        var correlationId = string.IsNullOrWhiteSpace(incoming)
            ? Guid.NewGuid().ToString("N")[..12]
            : Sanitize(incoming);

        // Echo it back so clients can quote the id when reporting a problem.
        context.Response.Headers[HeaderName] = correlationId;

        // Also stash it on HttpContext.Items: the audit trail records it per row so an
        // audit entry links directly to that request's lines on the Logs page. Reading it
        // from Items is more reliable than re-parsing the Serilog LogContext.
        context.Items["CorrelationId"] = correlationId;

        using (Serilog.Context.LogContext.PushProperty("CorrelationId", correlationId))
        {
            await _next(context);
        }
    }

    private static string Sanitize(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length > 64) trimmed = trimmed[..64];
        Span<char> buffer = stackalloc char[trimmed.Length];
        var written = 0;
        foreach (var c in trimmed)
        {
            // Only allow characters that cannot break a single-line log format.
            buffer[written++] = char.IsLetterOrDigit(c) || c is '-' or '_' or ':' ? c : '_';
        }
        return new string(buffer[..written]);
    }
}
