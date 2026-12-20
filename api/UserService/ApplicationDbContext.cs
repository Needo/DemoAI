using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

// Audit trail: who did what, when. Deliberately a separate table from the Serilog file -
// logs are for diagnosing faults and roll away after 31 days, whereas the audit is a
// queryable record of user actions that must survive restarts and be searchable by date
// and entity. Chat CONTENT is not stored here either: since the chat-history feature it
// lives in ChatSessions/ChatMessages below, and the audit only records that a turn
// happened (and whether it succeeded).
public class AuditEntry
{
    public long Id { get; set; }

    // UTC. Everything else in this app timestamps in UTC (JWT expiry, Serilog), and a
    // date-range search across mixed local/UTC values silently returns the wrong rows.
    public DateTime TimestampUtc { get; set; }

    // Coarse grouping used by the UI's entity filter: auth, users, chat, settings...
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.StringLength(50)]
    public string Category { get; set; } = string.Empty;

    // The specific action within that category: login, login-failed, update, delete...
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.StringLength(100)]
    public string Action { get; set; } = string.Empty;

    // Who performed the action. Nullable because a failed login has no authenticated user,
    // and an anonymous attempt is exactly what an audit trail needs to capture.
    [System.ComponentModel.DataAnnotations.StringLength(450)]
    public string? ActorUserId { get; set; }

    [System.ComponentModel.DataAnnotations.StringLength(256)]
    public string? ActorName { get; set; }

    // What the action targeted - usually a user id, sometimes a session id. Kept separate
    // from the actor so "admin deleted user X" is distinguishable from "user X self-edited".
    [System.ComponentModel.DataAnnotations.StringLength(450)]
    public string? TargetId { get; set; }

    // Free-form detail (field changes, failure reason). Capped rather than nvarchar(max):
    // audit rows are read in lists and an unbounded payload makes the table unreadable.
    [System.ComponentModel.DataAnnotations.StringLength(2000)]
    public string? Details { get; set; }

    // Shares the X-Correlation-Id of the request, so an audit row links straight to the
    // matching Serilog lines for that same request on the Logs page.
    [System.ComponentModel.DataAnnotations.StringLength(64)]
    public string? CorrelationId { get; set; }

    [System.ComponentModel.DataAnnotations.StringLength(64)]
    public string? IpAddress { get; set; }
}

// One conversation in the chat view's left-hand history panel. Sessions are per-user and
// only ever read back through ChatController's ownership checks, so UserId is a plain
// nvarchar link to AspNetUsers (no FK, matching how AuditEntry links to actors).
public class ChatSession
{
    // Guid, not IDENTITY: the id is generated in the app and returned to the client inside
    // the SSE stream, so a brand-new session can be addressed before its first reply lands.
    public Guid Id { get; set; }

    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.StringLength(450)]
    public string UserId { get; set; } = string.Empty;

    // Derived from the first message ("Show chats..." truncated); capped so the panel stays
    // readable. nvarchar(200) matches db/03_chat_schema.sql.
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.StringLength(200)]
    public string Title { get; set; } = "New chat";

    public DateTime CreatedUtc { get; set; }

    // Bumped on every turn; the panel sorts by this so active chats float to the top.
    public DateTime UpdatedUtc { get; set; }
}

public class ChatMessage
{
    public long Id { get; set; }

    public Guid SessionId { get; set; }

    // 'user' | 'assistant'. Role rather than two columns because the client renders the
    // transcript in order and alignment falls straight out of this field.
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.StringLength(20)]
    public string Role { get; set; } = string.Empty;

    // Unbounded text - this is the stored conversation, deliberately the one place in the
    // database where message content lives (never AuditEntries).
    [System.ComponentModel.DataAnnotations.Required]
    public string Content { get; set; } = string.Empty;

    public DateTime CreatedUtc { get; set; }
}

public class ApplicationDbContext : IdentityDbContext<IdentityUser>
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options) : base(options) { }

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<ChatSession> ChatSessions => Set<ChatSession>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();

    protected override void OnModelCreating(Microsoft.EntityFrameworkCore.ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<AuditEntry>(e =>
        {
            e.ToTable("AuditEntries");
            // Every real query filters by date and usually by category, so the covering
            // index has to lead with the range column.
            e.HasIndex(a => a.TimestampUtc);
            e.HasIndex(a => new { a.Category, a.TimestampUtc });
            e.HasIndex(a => a.ActorUserId);
        });

        builder.Entity<ChatSession>(e =>
        {
            e.ToTable("ChatSessions");
            // The panel's one query: one user's sessions, most recently active first.
            e.HasIndex(s => new { s.UserId, s.UpdatedUtc }).IsDescending(false, true);
        });

        builder.Entity<ChatMessage>(e =>
        {
            e.ToTable("ChatMessages");
            // Transcripts are read per session in insertion order.
            e.HasIndex(m => new { m.SessionId, m.Id });
            // Mirror db/03_chat_schema.sql's ON DELETE CASCADE so deleting a session through
            // EF takes its messages with it, instead of tripping the FK.
            e.HasOne<ChatSession>().WithMany().HasForeignKey(m => m.SessionId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
