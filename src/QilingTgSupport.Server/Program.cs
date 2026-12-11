using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o => { o.SingleLine = true; o.TimestampFormat = "yyyy-MM-ddTHH:mm:ssZ "; });
builder.Logging.SetMinimumLevel(LogLevel.Information);

var cfg = SupportBotConfig.FromEnvironment();
builder.WebHost.UseUrls(cfg.ListenUrl);
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxRequestBodySize = 128 * 1024;
    k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
});
builder.Services.ConfigureHttpJsonOptions(j =>
{
    j.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
    j.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
});
builder.Services.AddRateLimiter(r =>
{
    r.RejectionStatusCode = 429;
    r.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(http =>
        RateLimitPartition.GetFixedWindowLimiter(
            http.Request.Headers["CF-Connecting-IP"].FirstOrDefault() ?? http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = 120, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
});

var kb = KnowledgeBase.LoadFromFile(cfg.KnowledgeFile);
var moderation = new ModerationEngine(cfg.BlockedPatterns);
var tickets = new SupportTicketStore();
var seenUpdates = new ConcurrentDictionary<long, DateTimeOffset>();

var app = builder.Build();
app.UseRateLimiter();
app.Use(async (ctx, next) =>
{
    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Response.Headers.XContentTypeOptions = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next(ctx);
});
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/healthz", () => Results.Ok(new
{
    status = "ok",
    service = "qiling-tg-support",
    faq_count = kb.Entries.Count,
    open_tickets = tickets.CountOpen(),
    webhook_secret_configured = !string.IsNullOrWhiteSpace(cfg.WebhookSecret)
}));

app.MapGet("/api/kb/search", (string? q) =>
{
    var matches = kb.Search(q ?? "");
    return Results.Ok(new { query = q ?? "", count = matches.Count, items = matches });
});

app.MapGet("/api/tickets", () => Results.Ok(new { items = tickets.ListAll() }));

app.MapPost("/api/tickets", (CreateTicketRequest req) =>
{
    if (string.IsNullOrWhiteSpace(req.UserRef) || string.IsNullOrWhiteSpace(req.Summary) || req.Summary.Length > 500)
        return Results.BadRequest(new { code = "ticket_invalid" });
    var created = tickets.Create(req.UserRef.Trim(), req.Category?.Trim() ?? "general", req.Summary.Trim());
    return Results.Created($"/api/tickets/{created.TicketId}", created);
});

app.MapPost("/api/tickets/{ticketId}/resolve", (string ticketId, ResolveTicketRequest req) =>
{
    if (!tickets.Resolve(ticketId, req.ResolutionNote?.Trim() ?? "resolved"))
        return Results.NotFound(new { code = "ticket_not_found" });
    return Results.Ok(new { ticket_id = ticketId, status = "resolved" });
});

app.MapPost("/api/moderation/evaluate", (ModerationRequest req) =>
{
    var decision = moderation.Evaluate(req.Text ?? "", req.OcrText ?? "");
    return Results.Ok(decision);
});

// Telegram Bot API Webhook endpoint with constant-time secret validation and update deduplication
app.MapPost("/telegram/webhook", (TelegramUpdate update, HttpContext http) =>
{
    if (!string.IsNullOrWhiteSpace(cfg.WebhookSecret))
    {
        var provided = http.Request.Headers["X-Telegram-Bot-Api-Secret-Token"].FirstOrDefault() ?? "";
        var a = Encoding.UTF8.GetBytes(provided);
        var b = Encoding.UTF8.GetBytes(cfg.WebhookSecret);
        if (a.Length != b.Length || !CryptographicOperations.FixedTimeEquals(a, b))
            return Results.Json(new { code = "webhook_secret_invalid" }, statusCode: 401);
    }

    if (update.UpdateId <= 0)
        return Results.BadRequest(new { code = "update_invalid" });
    if (!seenUpdates.TryAdd(update.UpdateId, DateTimeOffset.UtcNow))
        return Results.Ok(new { accepted = true, deduplicated = true });

    var text = update.Message?.Text?.Trim() ?? "";
    var sender = update.Message?.From?.Id.ToString() ?? "unknown";
    if (text.Length == 0)
        return Results.Ok(new { accepted = true, action = "ignored" });

    var mod = moderation.Evaluate(text, "");
    if (mod.Flagged)
        return Results.Ok(new { accepted = true, action = "moderation_flagged", rule = mod.MatchedRule });

    if (text.StartsWith("/ticket ", StringComparison.OrdinalIgnoreCase))
    {
        var summary = text[8..].Trim();
        if (summary.Length > 0)
        {
            var t = tickets.Create("tg:" + sender, "telegram", summary);
            return Results.Ok(new { accepted = true, action = "ticket_created", ticket_id = t.TicketId });
        }
    }

    var hits = kb.Search(text);
    if (hits.Count > 0)
        return Results.Ok(new { accepted = true, action = "faq_matched", faq_id = hits[0].Id, reply = hits[0].Answer });

    return Results.Ok(new { accepted = true, action = "no_match" });
});

app.Run();

public sealed record SupportBotConfig(string ListenUrl, string? WebhookSecret, string KnowledgeFile, string[] BlockedPatterns)
{
    public static SupportBotConfig FromEnvironment()
    {
        var kbPath = Environment.GetEnvironmentVariable("SUPPORT_KB_FILE")
            ?? Path.Combine(AppContext.BaseDirectory, "data", "faq.example.json");
        var extra = (Environment.GetEnvironmentVariable("SUPPORT_BLOCKED_PATTERNS") ?? "")
            .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        string[] defaults = ["free\\s+crypto\\s+giveaway", "airdrop\\s+claim\\s+now", "t\\.me/\\+[A-Za-z0-9_-]{12,}"];
        return new(
            Environment.GetEnvironmentVariable("SUPPORT_LISTEN_URL") ?? "http://127.0.0.1:8095",
            Environment.GetEnvironmentVariable("TELEGRAM_WEBHOOK_SECRET"),
            kbPath,
            extra.Length > 0 ? extra : defaults);
    }
}

public sealed record KnowledgeEntry(string Id, string Title, string[] Keywords, string Answer);
public sealed record CreateTicketRequest(string UserRef, string? Category, string Summary);
public sealed record ResolveTicketRequest(string? ResolutionNote);
public sealed record ModerationRequest(string? Text, string? OcrText);
public sealed record ModerationDecision(bool Flagged, string? MatchedRule);
public sealed record TelegramUser(long Id, string? Username);
public sealed record TelegramMessage(long MessageId, TelegramUser? From, string? Text);
public sealed record TelegramUpdate(long UpdateId, TelegramMessage? Message);
public sealed record TicketRecord(string TicketId, string UserRef, string Category, string Summary, string Status, string? ResolutionNote, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc);

public sealed class KnowledgeBase
{
    public IReadOnlyList<KnowledgeEntry> Entries { get; }
    private KnowledgeBase(IReadOnlyList<KnowledgeEntry> entries) => Entries = entries;

    public static KnowledgeBase LoadFromFile(string path)
    {
        if (File.Exists(path))
        {
            var parsed = JsonSerializer.Deserialize<List<KnowledgeEntry>>(File.ReadAllBytes(path),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (parsed is { Count: > 0 }) return new KnowledgeBase(parsed);
        }
        return new KnowledgeBase([
            new("faq-login-verify", "Email verification not received", ["verify", "email", "verification", "spam"], "Check your spam folder and request a fresh verification link from the account portal."),
            new("faq-clock-skew", "Device login rejected due to clock drift", ["clock", "time", "expired", "skew"], "Sync your operating system clock with NTP and retry signing in."),
            new("faq-license-seat", "Maximum active seats reached", ["seat", "device", "limit", "unbind"], "Sign out on an unused device or unbind the old machine from your account portal.")
        ]);
    }

    public IReadOnlyList<KnowledgeEntry> Search(string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return Entries;
        var q = query.Trim();
        return Entries
            .Where(e => e.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        e.Answer.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                        e.Keywords.Any(k => q.Contains(k, StringComparison.OrdinalIgnoreCase) || k.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
    }
}

public sealed class ModerationEngine
{
    private readonly (string Name, Regex Pattern)[] _rules;
    public ModerationEngine(string[] patterns)
    {
        _rules = patterns.Select((p, i) => ($"rule_{i + 1}", new Regex(p, RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromMilliseconds(150)))).ToArray();
    }

    public ModerationDecision Evaluate(string text, string ocrText)
    {
        var combined = (text + "\n" + ocrText).Trim();
        if (combined.Length == 0) return new(false, null);
        foreach (var (name, rx) in _rules)
        {
            if (rx.IsMatch(combined)) return new(true, name);
        }
        return new(false, null);
    }
}

public sealed class SupportTicketStore
{
    private readonly object _gate = new();
    private readonly Dictionary<string, TicketRecord> _items = new(StringComparer.Ordinal);

    public TicketRecord Create(string userRef, string category, string summary)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var id = "tkt_" + RandomNumberGenerator.GetHexString(10).ToLowerInvariant();
            var rec = new TicketRecord(id, userRef, category, summary, "open", null, now, now);
            _items[id] = rec;
            return rec;
        }
    }

    public bool Resolve(string id, string note)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(id, out var existing)) return false;
            _items[id] = existing with { Status = "resolved", ResolutionNote = note, UpdatedAtUtc = DateTimeOffset.UtcNow };
            return true;
        }
    }

    public int CountOpen() { lock (_gate) return _items.Values.Count(t => t.Status == "open"); }
    public IReadOnlyList<TicketRecord> ListAll() { lock (_gate) return _items.Values.OrderByDescending(t => t.CreatedAtUtc).ToArray(); }
}
