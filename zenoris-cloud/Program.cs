using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using WebPush;

var builder = WebApplication.CreateBuilder(args);

var port = Environment.GetEnvironmentVariable("PORT");
if (string.IsNullOrWhiteSpace(port))
{
    port = "8080";
}

builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
builder.Services.AddSignalR();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.AllowAnyHeader()
              .AllowAnyMethod()
              .SetIsOriginAllowed(_ => true)
              .AllowCredentials();
    });
});

// VAPID anahtarları (ortam değişkenlerinden okunur; yoksa bir kez üretilir)
var vapidPublicKey = Environment.GetEnvironmentVariable("ZENORIS_VAPID_PUBLIC_KEY") ?? "";
var vapidPrivateKey = Environment.GetEnvironmentVariable("ZENORIS_VAPID_PRIVATE_KEY") ?? "";
var vapidSubject = Environment.GetEnvironmentVariable("ZENORIS_VAPID_SUBJECT") ?? "mailto:admin@zenoris.local";

if (string.IsNullOrWhiteSpace(vapidPublicKey) || string.IsNullOrWhiteSpace(vapidPrivateKey))
{
    var generatedKeys = VapidHelper.GenerateVapidKeys();
    vapidPublicKey = generatedKeys.PublicKey;
    vapidPrivateKey = generatedKeys.PrivateKey;
}

var pushSubscriptions = new ConcurrentDictionary<string, PushSubscriptionRecord>(StringComparer.OrdinalIgnoreCase);
var vapidDetails = new VapidDetails(vapidSubject, vapidPublicKey, vapidPrivateKey);
var webPushService = new WebPushService(vapidDetails, pushSubscriptions);

builder.Services.AddSingleton(pushSubscriptions);
builder.Services.AddSingleton(vapidDetails);
builder.Services.AddSingleton(webPushService);

var app = builder.Build();

var wwwrootPath = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
if (!Directory.Exists(wwwrootPath))
{
    Directory.CreateDirectory(wwwrootPath);
}

await UserGistBackup.RestoreUsersFromGistAsync();
ChatHub.ReloadAccountsFromDisk();
ChatHub.EnsureDatabaseSchema();
ChatHub.ConfigureMemberProvider(ChatHub.GetRegisteredMembersForDirectory);

app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "zenoris-server" }));

app.MapGet("/api/push/vapid-public-key", () =>
    Results.Ok(new { publicKey = vapidPublicKey }));

app.MapPost("/api/push/subscribe", (PushSubscribeRequest req, ConcurrentDictionary<string, PushSubscriptionRecord> store) =>
{
    if (req.Subscription is null || string.IsNullOrWhiteSpace(req.Subscription.Endpoint))
    {
        return Results.BadRequest(new { ok = false, message = "Geçersiz abonelik verisi." });
    }

    var p256dh = req.Subscription.Keys?.GetValueOrDefault("p256dh") ?? "";
    var auth = req.Subscription.Keys?.GetValueOrDefault("auth") ?? "";

    if (string.IsNullOrWhiteSpace(p256dh) || string.IsNullOrWhiteSpace(auth))
    {
        return Results.BadRequest(new { ok = false, message = "Eksik push anahtarları." });
    }

    var record = new PushSubscriptionRecord
    {
        Endpoint = req.Subscription.Endpoint.Trim(),
        P256dh = p256dh.Trim(),
        Auth = auth.Trim(),
        Username = string.IsNullOrWhiteSpace(req.Username) ? "guest" : req.Username.Trim(),
        Channels = req.Channels is { Count: > 0 }
            ? req.Channels.Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string> { "genel" }
    };

    store[record.Endpoint] = record;
    return Results.Ok(new { ok = true });
});

app.MapHub<ChatHub>("/chathub");

app.Run();

public record RegisteredMemberDto(
    string Username,
    string RoleName,
    string Bio,
    string AvatarUrl,
    bool IsAdmin
);

public sealed class RoomMessageDto
{
    public string id { get; set; } = "";
    public string roomId { get; set; } = "genel";
    public string sender { get; set; } = "";
    public string content { get; set; } = "";
    public string createdAt { get; set; } = "";
    public string? replyToId { get; set; }
    public string? replyPreview { get; set; }
    public Dictionary<string, List<string>> reactions { get; set; } = new();
}

public sealed class PushSubscribeRequest
{
    public string? Username { get; set; }
    public List<string>? Channels { get; set; }
    public WebPushSubscriptionDto? Subscription { get; set; }
}

public sealed class WebPushSubscriptionDto
{
    public string Endpoint { get; set; } = "";
    public Dictionary<string, string>? Keys { get; set; }
}

public sealed class PushSubscriptionRecord
{
    public string Endpoint { get; set; } = "";
    public string P256dh { get; set; } = "";
    public string Auth { get; set; } = "";
    public string Username { get; set; } = "guest";
    public List<string> Channels { get; set; } = new();
}

public sealed class WebPushService
{
    private readonly VapidDetails _vapid;
    private readonly ConcurrentDictionary<string, PushSubscriptionRecord> _store;

    public WebPushService(VapidDetails vapid, ConcurrentDictionary<string, PushSubscriptionRecord> store)
    {
        _vapid = vapid;
        _store = store;
    }

    public async Task NotifyChannelAsync(string channel, string senderName, string message)
    {
        if (_store.IsEmpty)
        {
            return;
        }

        var client = new WebPushClient();
        var bodyPreview = message.Length > 140 ? message[..140] + "..." : message;
        var payload = JsonSerializer.Serialize(new
        {
            title = $"#{channel} • {senderName}",
            body = bodyPreview,
            channel = channel,
            url = $"/?channel={Uri.EscapeDataString(channel)}"
        });

        foreach (var kvp in _store.ToArray())
        {
            var rec = kvp.Value;
            if (rec.Channels.Count > 0 && !rec.Channels.Contains(channel, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var sub = new PushSubscription(rec.Endpoint, rec.P256dh, rec.Auth);
                await client.SendNotificationAsync(sub, payload, _vapid);
            }
            catch (WebPushException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Gone or System.Net.HttpStatusCode.NotFound)
            {
                _store.TryRemove(kvp.Key, out _);
            }
            catch
            {
            }
        }
    }
}

public static class UserGistBackup
{
    private static readonly HttpClient Http = new();
    private const string UsersFileName = "zenoris-users.json";

    public static async Task RestoreUsersFromGistAsync()
    {
        var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        var gistId = Environment.GetEnvironmentVariable("GIST_ID");
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(gistId))
        {
            return;
        }

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/gists/{gistId}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.UserAgent.ParseAdd("ZenorisServer");

            var res = await Http.SendAsync(req);
            if (!res.IsSuccessStatusCode)
            {
                return;
            }

            var jsonText = await res.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(jsonText);
            if (!doc.RootElement.TryGetProperty("files", out var filesProp))
            {
                return;
            }

            if (filesProp.TryGetProperty(UsersFileName, out var userFileObj) &&
                userFileObj.TryGetProperty("content", out var contentProp))
            {
                var content = contentProp.GetString();
                var trimmed = (content ?? "").TrimStart();
                if (!string.IsNullOrWhiteSpace(content) && (trimmed.StartsWith("[") || trimmed.StartsWith("{")))
                {
                    var targetPath = Path.Combine(AppContext.BaseDirectory, UsersFileName);
                    await File.WriteAllTextAsync(targetPath, content, Encoding.UTF8);
                }
            }
        }
        catch
        {
        }
    }

    public static async Task BackupUsersToGistAsync()
    {
        var token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        var gistId = Environment.GetEnvironmentVariable("GIST_ID");
        if (string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(gistId))
        {
            return;
        }

        try
        {
            var filePath = Path.Combine(AppContext.BaseDirectory, UsersFileName);
            if (!File.Exists(filePath))
            {
                return;
            }

            var content = await File.ReadAllTextAsync(filePath, Encoding.UTF8);
            if (string.IsNullOrWhiteSpace(content))
            {
                return;
            }

            var payload = new
            {
                files = new Dictionary<string, object>
                {
                    [UsersFileName] = new { content }
                }
            };

            var body = JsonSerializer.Serialize(payload);
            using var req = new HttpRequestMessage(HttpMethod.Patch, $"https://api.github.com/gists/{gistId}");
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            req.Headers.UserAgent.ParseAdd("ZenorisServer");
            req.Content = new StringContent(body, Encoding.UTF8, "application/json");

            await Http.SendAsync(req);
        }
        catch
        {
        }
    }
}

public sealed class ChatMessageItem
{
    public string id { get; set; } = Guid.NewGuid().ToString("N");
    public string channel { get; set; } = "genel";
    public string senderName { get; set; } = "";
    public string message { get; set; } = "";
    public string timeText { get; set; } = "";
    public string? replyToId { get; set; }
    public string? replyPreview { get; set; }
    public Dictionary<string, List<string>> reactions { get; set; } = new();
    public bool isEdited { get; set; }
    public bool isDeleted { get; set; }
    public string? previousMessage { get; set; }
}

public sealed class RoleDefinitionRecord
{
    public string name { get; set; } = "Uye";
    public string color { get; set; } = "#7cc0ff";
    public string badge { get; set; } = "";
    public bool writeAllChannels { get; set; }
    public List<string> allowedWriteChannels { get; set; } = new();
    public List<string> allowedViewChannels { get; set; } = new();
    public bool canVoice { get; set; }
    public bool isDefaultMemberRole { get; set; }
}

public sealed class UserAccountRecord
{
    public string username { get; set; } = "";
    public string email { get; set; } = "";
    public string passwordHash { get; set; } = "";
    public string passwordSalt { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? password { get; set; }
    public string securityQuestion { get; set; } = "";
    public string securityAnswerHash { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? securityAnswer { get; set; }
    public string inviteCodeUsed { get; set; } = "";
    public string roleName { get; set; } = "Uye";
    public string bio { get; set; } = "";
    public string avatarUrl { get; set; } = "";
    public bool isAdmin { get; set; }
    public bool isBanned { get; set; }
    public string banReason { get; set; } = "";
    public bool muteChat { get; set; }
    public bool muteVoice { get; set; }
    public string restrictionNote { get; set; } = "";
    public string registerIp { get; set; } = "";
    public string lastIp { get; set; } = "";
    public string createdAt { get; set; } = "";
    public string lastLoginAt { get; set; } = "";
}

public sealed class InviteCodeRecord
{
    public string code { get; set; } = "";
    public string createdBy { get; set; } = "";
    public int maxUses { get; set; } = 10;
    public int usedCount { get; set; }
    public string createdAt { get; set; } = "";
    public bool isActive { get; set; } = true;
}

public sealed class FriendRequestItem
{
    public string requestId { get; set; } = "";
    public string fromUser { get; set; } = "";
    public string toUser { get; set; } = "";
}

public sealed class ChatHub : Hub
{
    private const int MaxHistoryPerChannel = 100;
    private const string DbConnectionString = "Data Source=zenoris.db";

    private static readonly string HistoryFilePath = Path.Combine(AppContext.BaseDirectory, "zenoris-history.json");
    private static readonly string UsersFilePath = Path.Combine(AppContext.BaseDirectory, "zenoris-users.json");
    private static readonly string InvitesFilePath = Path.Combine(AppContext.BaseDirectory, "zenoris-invites.json");
    private static readonly string ChannelsFilePath = Path.Combine(AppContext.BaseDirectory, "zenoris-channels.json");
    private static readonly string RolesFilePath = Path.Combine(AppContext.BaseDirectory, "zenoris-roles.json");

    private static readonly ConcurrentDictionary<string, string> ConnectedUsers = new();
    private static readonly ConcurrentDictionary<string, string> AuthenticatedConnections = new();
    private static readonly ConcurrentDictionary<string, string> ConnectionIps = new();
    private static readonly ConcurrentDictionary<string, bool> AcpConnections = new();
    private static readonly ConcurrentDictionary<string, bool> SpeakingConnections = new();
    private static readonly ConcurrentDictionary<string, bool> DeafenedConnections = new();
    private static readonly ConcurrentDictionary<string, string> VoiceUsers = new();
    private static readonly ConcurrentDictionary<string, List<ChatMessageItem>> ChannelHistories = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, FriendRequestItem> PendingRequests = new();
    private static readonly ConcurrentDictionary<string, UserAccountRecord> UserAccounts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, InviteCodeRecord> InviteCodes = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, RoleDefinitionRecord> RoleDefinitions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, string> BannedIps = new(StringComparer.OrdinalIgnoreCase);

    private static readonly object HistoryLock = new();
    private static readonly object AccountsLock = new();
    private static readonly object InvitesLock = new();
    private static readonly object RolesLock = new();

    private static Func<IEnumerable<RegisteredMemberDto>>? _memberProvider;
    private readonly WebPushService _webPushService;

    public ChatHub(WebPushService webPushService)
    {
        _webPushService = webPushService;
    }

    static ChatHub()
    {
        ChannelHistories["genel"] = new List<ChatMessageItem>
        {
            new()
            {
                id = "welcome-genel",
                channel = "genel",
                senderName = "Zenoris",
                message = "Zenoris bulut sunucusuna bağlandı.",
                timeText = ""
            }
        };

        LoadRolesFromDisk();
        LoadChannelsFromDisk();
        LoadHistoryFromDisk();
        LoadAccountsFromDisk();
        LoadInvitesFromDisk();
    }

    public static void ReloadAccountsFromDisk()
    {
        LoadAccountsFromDisk();
    }

    public static void ConfigureMemberProvider(Func<IEnumerable<RegisteredMemberDto>> provider)
    {
        _memberProvider = provider;
    }

    public static IEnumerable<RegisteredMemberDto> GetRegisteredMembersForDirectory()
    {
        lock (AccountsLock)
        {
            return UserAccounts.Values
                .Where(u => !u.isBanned)
                .Select(u => new RegisteredMemberDto(
                    u.username,
                    string.IsNullOrWhiteSpace(u.roleName) ? (u.isAdmin ? "Admin" : "Uye") : u.roleName,
                    u.bio ?? "",
                    u.avatarUrl ?? "",
                    u.isAdmin))
                .ToList();
        }
    }

    public static void EnsureDatabaseSchema()
    {
        try
        {
            using var db = new SqliteConnection(DbConnectionString);
            db.Open();

            using var cmd = db.CreateCommand();
            cmd.CommandText = @"
                CREATE TABLE IF NOT EXISTS Messages (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    RoomId TEXT NOT NULL,
                    Sender TEXT NOT NULL,
                    Content TEXT NOT NULL,
                    ReplyToId INTEGER NULL,
                    ReplyPreview TEXT NULL,
                    ReactionsJson TEXT NOT NULL DEFAULT '{}',
                    CreatedAt TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS IX_Messages_RoomId_Id ON Messages (RoomId, Id);";
            cmd.ExecuteNonQuery();
        }
        catch
        {
        }
    }

    private static string GenerateSalt()
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        return Convert.ToBase64String(bytes);
    }

    private static string HashWithSalt(string plainText, string salt)
    {
        var combined = Encoding.UTF8.GetBytes($"{salt}:{plainText}");
        var hash = SHA256.HashData(combined);
        return Convert.ToBase64String(hash);
    }

    private static string NormalizeAnswer(string? ans) => (ans ?? "").Trim().ToLowerInvariant();

    private static string NormalizeChannelSlug(string? rawName)
    {
        var s = (rawName ?? "").Trim().ToLowerInvariant();
        while (s.Contains("  "))
        {
            s = s.Replace("  ", " ");
        }
        return s.Replace(" ", "-");
    }

    private static bool IsProtectedChannel(string channelName) =>
        string.Equals(channelName, "genel", StringComparison.OrdinalIgnoreCase);

    private static string[] GetOrderedChannelNames()
    {
        lock (HistoryLock)
        {
            var order = new List<string> { "genel" };
            foreach (var key in ChannelHistories.Keys)
            {
                if (!order.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    order.Add(key);
                }
            }
            return order.ToArray();
        }
    }

    private static void LoadRolesFromDisk()
    {
        lock (RolesLock)
        {
            try
            {
                if (File.Exists(RolesFilePath))
                {
                    var raw = File.ReadAllText(RolesFilePath);
                    var list = JsonSerializer.Deserialize<List<RoleDefinitionRecord>>(raw);
                    if (list is not null)
                    {
                        foreach (var r in list)
                        {
                            if (!string.IsNullOrWhiteSpace(r.name))
                            {
                                r.allowedWriteChannels ??= new List<string>();
                                r.allowedViewChannels ??= new List<string>();
                                if (string.IsNullOrWhiteSpace(r.color)) r.color = "#7cc0ff";
                                r.badge ??= "";
                                RoleDefinitions[r.name.Trim()] = r;
                            }
                        }
                    }
                }
            }
            catch { }

            RoleDefinitions.TryAdd("Admin", new RoleDefinitionRecord
            {
                name = "Admin",
                color = "#ffd43b",
                badge = "👑",
                writeAllChannels = true,
                allowedWriteChannels = new List<string>(),
                allowedViewChannels = new List<string>(),
                canVoice = true,
                isDefaultMemberRole = false
            });

            RoleDefinitions.TryAdd("Uye", new RoleDefinitionRecord
            {
                name = "Uye",
                color = "#7cc0ff",
                badge = "",
                writeAllChannels = false,
                allowedWriteChannels = new List<string> { "genel" },
                allowedViewChannels = new List<string> { "genel" },
                canVoice = false,
                isDefaultMemberRole = true
            });

            SaveRolesToDiskLocked();
        }
    }

    private static void SaveRolesToDiskLocked()
    {
        try
        {
            var snapshot = RoleDefinitions.Values
                .OrderBy(r => r.name == "Admin" ? 0 : (r.name == "Uye" ? 1 : 2))
                .ThenBy(r => r.name)
                .ToList();
            File.WriteAllText(RolesFilePath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static void LoadChannelsFromDisk()
    {
        lock (HistoryLock)
        {
            try
            {
                if (!File.Exists(ChannelsFilePath)) return;
                var list = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(ChannelsFilePath));
                if (list is null) return;
                foreach (var ch in list)
                {
                    if (!string.IsNullOrWhiteSpace(ch) && !ChannelHistories.ContainsKey(ch.Trim()))
                    {
                        ChannelHistories[ch.Trim()] = new List<ChatMessageItem>();
                    }
                }
            }
            catch { }
        }
    }

    private static void SaveChannelsFromHistoryLocked()
    {
        try
        {
            var keys = ChannelHistories.Keys.OrderBy(k => k).ToList();
            File.WriteAllText(ChannelsFilePath, JsonSerializer.Serialize(keys, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static void LoadHistoryFromDisk()
    {
        lock (HistoryLock)
        {
            try
            {
                if (!File.Exists(HistoryFilePath)) return;
                var loaded = JsonSerializer.Deserialize<Dictionary<string, List<ChatMessageItem>>>(File.ReadAllText(HistoryFilePath));
                if (loaded is null) return;
                foreach (var kvp in loaded)
                {
                    var items = kvp.Value ?? new List<ChatMessageItem>();
                    foreach (var m in items)
                    {
                        if (string.IsNullOrWhiteSpace(m.id)) m.id = Guid.NewGuid().ToString("N");
                        m.reactions ??= new Dictionary<string, List<string>>();
                    }
                    if (items.Count > MaxHistoryPerChannel)
                    {
                        items = items.Skip(items.Count - MaxHistoryPerChannel).ToList();
                    }
                    ChannelHistories[kvp.Key] = items;
                }
            }
            catch { }
        }
    }

    private static void SaveHistoryToDiskLocked()
    {
        try
        {
            var snapshot = ChannelHistories.ToDictionary(
                kvp => kvp.Key,
                kvp => kvp.Value.Skip(Math.Max(0, kvp.Value.Count - MaxHistoryPerChannel)).ToList()
            );
            File.WriteAllText(HistoryFilePath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
            SaveChannelsFromHistoryLocked();
        }
        catch { }
    }

    private static void NormalizeAndMigrateAccount(UserAccountRecord acc)
    {
        if (string.IsNullOrWhiteSpace(acc.roleName))
        {
            acc.roleName = acc.isAdmin ? "Admin" : "Uye";
        }
        if (string.Equals(acc.roleName, "Admin", StringComparison.OrdinalIgnoreCase))
        {
            acc.isAdmin = true;
        }
        acc.bio ??= "";
        acc.avatarUrl ??= "";

        if (string.IsNullOrWhiteSpace(acc.passwordHash) && !string.IsNullOrWhiteSpace(acc.password))
        {
            var salt = GenerateSalt();
            acc.passwordSalt = salt;
            acc.passwordHash = HashWithSalt(acc.password, salt);
            if (!string.IsNullOrWhiteSpace(acc.securityAnswer))
            {
                acc.securityAnswerHash = HashWithSalt(NormalizeAnswer(acc.securityAnswer), salt);
            }
            acc.password = null;
            acc.securityAnswer = null;
        }
        else if (!string.IsNullOrWhiteSpace(acc.securityAnswer) && !string.IsNullOrWhiteSpace(acc.passwordSalt))
        {
            acc.securityAnswerHash = HashWithSalt(NormalizeAnswer(acc.securityAnswer), acc.passwordSalt);
            acc.securityAnswer = null;
        }
    }

    private static List<UserAccountRecord> ParseUsersJsonFlexible(string rawJson)
    {
        var trimmed = (rawJson ?? "").Trim();
        if (string.IsNullOrWhiteSpace(trimmed)) return new List<UserAccountRecord>();

        if (trimmed.StartsWith("["))
        {
            return JsonSerializer.Deserialize<List<UserAccountRecord>>(trimmed) ?? new List<UserAccountRecord>();
        }

        using var doc = JsonDocument.Parse(trimmed);
        if (doc.RootElement.TryGetProperty("users", out var usersProp) && usersProp.ValueKind == JsonValueKind.Array)
        {
            return JsonSerializer.Deserialize<List<UserAccountRecord>>(usersProp.GetRawText()) ?? new List<UserAccountRecord>();
        }

        return new List<UserAccountRecord>();
    }

    private static void LoadAccountsFromDisk()
    {
        lock (AccountsLock)
        {
            bool changed = false;
            try
            {
                if (File.Exists(UsersFilePath))
                {
                    var list = ParseUsersJsonFlexible(File.ReadAllText(UsersFilePath));
                    foreach (var acc in list)
                    {
                        if (!string.IsNullOrWhiteSpace(acc.username))
                        {
                            if (!string.IsNullOrWhiteSpace(acc.password) || !string.IsNullOrWhiteSpace(acc.securityAnswer))
                            {
                                changed = true;
                            }
                            NormalizeAndMigrateAccount(acc);
                            UserAccounts[acc.username.Trim()] = acc;
                            if (acc.isBanned && !string.IsNullOrWhiteSpace(acc.lastIp) && acc.lastIp != "local")
                            {
                                BannedIps[acc.lastIp] = string.IsNullOrWhiteSpace(acc.banReason) ? "Yasaklandı" : acc.banReason;
                            }
                        }
                    }
                }
            }
            catch { }

            if (!UserAccounts.ContainsKey("admin"))
            {
                var salt = GenerateSalt();
                UserAccounts["admin"] = new UserAccountRecord
                {
                    username = "admin",
                    email = "admin@zenoris.local",
                    passwordSalt = salt,
                    passwordHash = HashWithSalt("admin123", salt),
                    securityQuestion = "Varsayılan sistem anahtarı nedir?",
                    securityAnswerHash = HashWithSalt(NormalizeAnswer("zenoris"), salt),
                    inviteCodeUsed = "SYSTEM",
                    roleName = "Admin",
                    bio = "Sistem Yöneticisi",
                    isAdmin = true,
                    registerIp = "local",
                    lastIp = "local",
                    createdAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm"),
                    lastLoginAt = "-"
                };
                changed = true;
            }

            if (changed)
            {
                SaveAccountsToDiskLocked();
            }
        }
    }

    private static void SaveAccountsToDiskLocked()
    {
        try
        {
            var snapshot = UserAccounts.Values.OrderBy(u => u.username).ToList();
            File.WriteAllText(UsersFilePath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
            _ = UserGistBackup.BackupUsersToGistAsync();
        }
        catch { }
    }

    private static void LoadInvitesFromDisk()
    {
        lock (InvitesLock)
        {
            try
            {
                if (File.Exists(InvitesFilePath))
                {
                    var list = JsonSerializer.Deserialize<List<InviteCodeRecord>>(File.ReadAllText(InvitesFilePath));
                    if (list is not null)
                    {
                        foreach (var inv in list)
                        {
                            if (!string.IsNullOrWhiteSpace(inv.code))
                            {
                                InviteCodes[inv.code.Trim().ToUpperInvariant()] = inv;
                            }
                        }
                    }
                }
            }
            catch { }

            if (InviteCodes.IsEmpty)
            {
                InviteCodes["ZEN-VIP-2026"] = new InviteCodeRecord
                {
                    code = "ZEN-VIP-2026",
                    createdBy = "admin",
                    maxUses = 100,
                    usedCount = 0,
                    createdAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm"),
                    isActive = true
                };
                SaveInvitesToDiskLocked();
            }
        }
    }

    private static void SaveInvitesToDiskLocked()
    {
        try
        {
            var snapshot = InviteCodes.Values.OrderBy(i => i.code).ToList();
            File.WriteAllText(InvitesFilePath, JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private string GetClientIp()
    {
        try
        {
            var httpCtx = Context.GetHttpContext();
            if (httpCtx is not null)
            {
                var forwarded = httpCtx.Request.Headers["X-Forwarded-For"].FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(forwarded))
                {
                    return forwarded.Split(',')[0].Trim();
                }
                var remoteIp = httpCtx.Connection.RemoteIpAddress;
                if (remoteIp is not null)
                {
                    return remoteIp.IsIPv4MappedToIPv6 ? remoteIp.MapToIPv4().ToString() : remoteIp.ToString();
                }
            }
        }
        catch { }
        return "cloud";
    }

    private bool TryGetAuthenticatedAccount(out string username, out UserAccountRecord? account)
    {
        username = "";
        account = null;

        if (!AuthenticatedConnections.TryGetValue(Context.ConnectionId, out var u) || string.IsNullOrWhiteSpace(u))
            return false;

        if (!UserAccounts.TryGetValue(u, out var acc) || acc is null || acc.isBanned)
            return false;

        if (ConnectionIps.TryGetValue(Context.ConnectionId, out var ip) && !string.IsNullOrWhiteSpace(ip) && BannedIps.ContainsKey(ip))
            return false;

        username = u;
        account = acc;
        return true;
    }

    private string GetEffectiveUserName()
    {
        if (TryGetAuthenticatedAccount(out var authUser, out _))
        {
            return authUser;
        }
        if (ConnectedUsers.TryGetValue(Context.ConnectionId, out var connUser) && !string.IsNullOrWhiteSpace(connUser))
        {
            return connUser;
        }
        return "Misafir";
    }

    private static string BuildDmRoomId(string userA, string userB)
    {
        var pair = new[] { userA.Trim().ToLowerInvariant(), userB.Trim().ToLowerInvariant() }
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        return $"dm-{pair[0]}-{pair[1]}";
    }

    private static RoomMessageDto ToRoomMessageDto(ChatMessageItem item) => new()
    {
        id = item.id,
        roomId = item.channel,
        sender = item.senderName,
        content = item.message,
        createdAt = item.timeText,
        replyToId = item.replyToId,
        replyPreview = item.replyPreview,
        reactions = item.reactions.ToDictionary(
            k => k.Key,
            v => v.Value.ToList()
        )
    };

    private bool IsCallerAdmin() => TryGetAuthenticatedAccount(out _, out var acc) && acc is { isAdmin: true };

    private static RoleDefinitionRecord GetRoleForAccount(UserAccountRecord acc)
    {
        lock (RolesLock)
        {
            if (!string.IsNullOrWhiteSpace(acc.roleName) && RoleDefinitions.TryGetValue(acc.roleName.Trim(), out var r))
            {
                return new RoleDefinitionRecord
                {
                    name = r.name,
                    color = string.IsNullOrWhiteSpace(r.color) ? (acc.isAdmin ? "#ffd43b" : "#7cc0ff") : r.color,
                    badge = r.badge ?? "",
                    writeAllChannels = r.writeAllChannels || acc.isAdmin,
                    allowedWriteChannels = r.allowedWriteChannels.ToList(),
                    allowedViewChannels = r.allowedViewChannels.ToList(),
                    canVoice = r.canVoice || acc.isAdmin,
                    isDefaultMemberRole = r.isDefaultMemberRole
                };
            }
        }

        return new RoleDefinitionRecord
        {
            name = acc.isAdmin ? "Admin" : "Uye",
            color = acc.isAdmin ? "#ffd43b" : "#7cc0ff",
            badge = acc.isAdmin ? "👑" : "",
            writeAllChannels = acc.isAdmin,
            allowedWriteChannels = new List<string> { "genel" },
            allowedViewChannels = new List<string> { "genel" },
            canVoice = acc.isAdmin
        };
    }

    private static bool CanAccountWriteChannel(UserAccountRecord acc, string channelName)
    {
        if (acc.muteChat) return false;
        if (channelName.StartsWith("dm-", StringComparison.OrdinalIgnoreCase)) return true;
        var role = GetRoleForAccount(acc);
        if (role.writeAllChannels || acc.isAdmin) return true;
        return role.allowedWriteChannels.Any(c => string.Equals(c, channelName, StringComparison.OrdinalIgnoreCase));
    }

    private static object BuildPermissionsPayload(UserAccountRecord acc)
    {
        var role = GetRoleForAccount(acc);
        return new
        {
            roleName = role.name,
            roleColor = role.color,
            roleBadge = role.badge,
            writeAllChannels = role.writeAllChannels || acc.isAdmin,
            allowedWriteChannels = role.allowedWriteChannels.ToArray(),
            allowedViewChannels = role.allowedViewChannels.Count > 0 ? role.allowedViewChannels.ToArray() : null,
            canVoice = role.canVoice || acc.isAdmin,
            isAdmin = acc.isAdmin,
            muteChat = acc.muteChat,
            muteVoice = acc.muteVoice,
            restrictionNote = acc.restrictionNote
        };
    }

    private static object BuildAuthPayload(bool ok, string message, UserAccountRecord? acc, string ip)
    {
        if (!ok || acc is null)
        {
            return new { ok = false, message, clientIp = ip };
        }
        var role = GetRoleForAccount(acc);
        return new
        {
            ok = true,
            message,
            username = acc.username,
            email = acc.email,
            bio = acc.bio,
            avatarUrl = acc.avatarUrl,
            securityQuestion = acc.securityQuestion,
            roleName = role.name,
            roleColor = role.color,
            roleBadge = role.badge,
            writeAllChannels = role.writeAllChannels || acc.isAdmin,
            allowedWriteChannels = role.allowedWriteChannels.ToArray(),
            allowedViewChannels = role.allowedViewChannels.Count > 0 ? role.allowedViewChannels.ToArray() : null,
            canVoice = role.canVoice || acc.isAdmin,
            isAdmin = acc.isAdmin,
            muteChat = acc.muteChat,
            muteVoice = acc.muteVoice,
            restrictionNote = acc.restrictionNote,
            clientIp = ip
        };
    }

    private static List<string> GetConnectionsByUserName(string userName) =>
        ConnectedUsers.Where(kvp => string.Equals(kvp.Value, userName, StringComparison.OrdinalIgnoreCase))
                      .Select(kvp => kvp.Key)
                      .ToList();

    private async Task BroadcastMemberDirectoryAsync()
    {
        var onlineSet = ConnectedUsers.Values
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var directory = (_memberProvider?.Invoke() ?? GetRegisteredMembersForDirectory())
            .Select(m => new
            {
                username = m.Username,
                roleName = m.RoleName,
                bio = m.Bio,
                avatarUrl = m.AvatarUrl,
                isAdmin = m.IsAdmin,
                isOnline = onlineSet.Contains(m.Username)
            })
            .ToArray();

        await Clients.All.SendAsync("UpdateMemberList", directory);
    }

    public override async Task OnConnectedAsync()
    {
        var ip = GetClientIp();
        ConnectionIps[Context.ConnectionId] = ip;
        AcpConnections[Context.ConnectionId] = false;
        SpeakingConnections[Context.ConnectionId] = false;
        DeafenedConnections[Context.ConnectionId] = false;

        if (BannedIps.TryGetValue(ip, out var banReason))
        {
            await Clients.Caller.SendAsync("ForceBanned", $"Bu IP adresi ({ip}) yasaklandı. Sebep: {banReason}");
            await base.OnConnectedAsync();
            return;
        }

        Dictionary<string, List<ChatMessageItem>> snapshot;
        lock (HistoryLock)
        {
            snapshot = ChannelHistories.ToDictionary(k => k.Key, v => v.Value.ToList());
        }

        await Clients.Caller.SendAsync("ChannelsUpdated", GetOrderedChannelNames());
        await Clients.Caller.SendAsync("ReceiveChannelHistory", snapshot);
        await BroadcastPresenceAsync();
        await BroadcastMemberDirectoryAsync();
        await base.OnConnectedAsync();
    }

    public async Task RequestHistory()
    {
        Dictionary<string, List<ChatMessageItem>> snapshot;
        lock (HistoryLock)
        {
            snapshot = ChannelHistories.ToDictionary(k => k.Key, v => v.Value.ToList());
        }
        await Clients.Caller.SendAsync("ChannelsUpdated", GetOrderedChannelNames());
        await Clients.Caller.SendAsync("ReceiveChannelHistory", snapshot);
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        ConnectedUsers.TryRemove(Context.ConnectionId, out _);
        AuthenticatedConnections.TryRemove(Context.ConnectionId, out _);
        ConnectionIps.TryRemove(Context.ConnectionId, out _);
        AcpConnections.TryRemove(Context.ConnectionId, out _);
        SpeakingConnections.TryRemove(Context.ConnectionId, out _);
        DeafenedConnections.TryRemove(Context.ConnectionId, out _);
        if (VoiceUsers.TryRemove(Context.ConnectionId, out _))
        {
            await Clients.Others.SendAsync("ReceiveVoiceSignal", Context.ConnectionId, "leave-voice", "{}");
        }
        await BroadcastPresenceAsync();
        await BroadcastMemberDirectoryAsync();
        await base.OnDisconnectedAsync(exception);
    }

    // --- İSTEMCİ ODA / DM / MESAJ / TEPKİ / YAZIYOR / EKRAN PAYLAŞIMI METOTLARI ---
    public async Task RegisterPresence(string username)
    {
        var cleanName = (username ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanName))
        {
            cleanName = TryGetAuthenticatedAccount(out var authUser, out _) ? authUser : "Misafir";
        }
        else if (TryGetAuthenticatedAccount(out var verifiedUser, out _))
        {
            cleanName = verifiedUser;
        }

        ConnectedUsers[Context.ConnectionId] = cleanName;
        await BroadcastPresenceAsync();
        await BroadcastMemberDirectoryAsync();
    }

    public async Task JoinRoom(string roomId)
    {
        var cleanRoom = string.IsNullOrWhiteSpace(roomId) ? "genel" : roomId.Trim();
        await Groups.AddToGroupAsync(Context.ConnectionId, cleanRoom);

        List<RoomMessageDto> historyDto;
        lock (HistoryLock)
        {
            var items = ChannelHistories.GetOrAdd(cleanRoom, _ => new List<ChatMessageItem>());
            historyDto = items.Select(ToRoomMessageDto).ToList();
        }

        await Clients.Caller.SendAsync("LoadRoomHistory", cleanRoom, historyDto);
    }

    public async Task OpenDirectMessage(string targetUser)
    {
        var cleanTarget = (targetUser ?? "").Trim();
        var current = GetEffectiveUserName();
        if (string.IsNullOrWhiteSpace(cleanTarget) || string.Equals(current, cleanTarget, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var roomId = BuildDmRoomId(current, cleanTarget);
        await Groups.AddToGroupAsync(Context.ConnectionId, roomId);

        List<RoomMessageDto> historyDto;
        lock (HistoryLock)
        {
            var items = ChannelHistories.GetOrAdd(roomId, _ => new List<ChatMessageItem>());
            historyDto = items.Select(ToRoomMessageDto).ToList();
        }

        await Clients.Caller.SendAsync("DmOpened", new
        {
            roomId,
            targetUser = cleanTarget,
            history = historyDto
        });
    }

    public async Task SendMessage(string roomId, string content, string? replyToId = null, string? replyPreview = null)
    {
        var cleanText = (content ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanText)) return;

        var cleanRoom = string.IsNullOrWhiteSpace(roomId) ? "genel" : roomId.Trim();
        var sender = GetEffectiveUserName();
        var timeText = DateTime.UtcNow.ToString("HH:mm");

        if (TryGetAuthenticatedAccount(out _, out var acc) && acc is not null)
        {
            if (!CanAccountWriteChannel(acc, cleanRoom))
            {
                await Clients.Caller.SendAsync("ActionRestricted", $"'{cleanRoom}' odasına yazı yazma yetkiniz bulunmuyor.");
                return;
            }
        }

        var item = new ChatMessageItem
        {
            id = Guid.NewGuid().ToString("N"),
            channel = cleanRoom,
            senderName = sender,
            message = cleanText,
            timeText = timeText,
            replyToId = string.IsNullOrWhiteSpace(replyToId) ? null : replyToId.Trim(),
            replyPreview = string.IsNullOrWhiteSpace(replyPreview) ? null : replyPreview.Trim()
        };

        lock (HistoryLock)
        {
            var list = ChannelHistories.GetOrAdd(cleanRoom, _ => new List<ChatMessageItem>());
            list.Add(item);
            while (list.Count > MaxHistoryPerChannel) list.RemoveAt(0);
            SaveHistoryToDiskLocked();
        }

        var dto = ToRoomMessageDto(item);
        await Clients.All.SendAsync("ReceiveMessage", dto);

        if (!cleanRoom.StartsWith("dm-", StringComparison.OrdinalIgnoreCase))
        {
            await _webPushService.NotifyChannelAsync(cleanRoom, sender, cleanText);
        }
        else
        {
            var targetMember = (_memberProvider?.Invoke() ?? GetRegisteredMembersForDirectory())
                .FirstOrDefault(m =>
                    !string.Equals(m.Username, sender, StringComparison.OrdinalIgnoreCase) &&
                    cleanRoom.Contains(m.Username.ToLowerInvariant(), StringComparison.OrdinalIgnoreCase));

            if (targetMember is not null)
            {
                foreach (var connId in GetConnectionsByUserName(targetMember.Username))
                {
                    await Clients.Client(connId).SendAsync("NewDmNotification", new { from = sender, roomId = cleanRoom });
                }
            }
        }
    }

    public async Task ToggleReaction(string roomId, string messageId, string emoji)
    {
        var cleanRoom = string.IsNullOrWhiteSpace(roomId) ? "genel" : roomId.Trim();
        var cleanEmoji = (emoji ?? "").Trim();
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(cleanEmoji)) return;

        var actor = GetEffectiveUserName();
        Dictionary<string, List<string>>? updatedReactions = null;

        lock (HistoryLock)
        {
            if (ChannelHistories.TryGetValue(cleanRoom, out var list))
            {
                var target = list.FirstOrDefault(m => string.Equals(m.id, messageId, StringComparison.Ordinal));
                if (target is not null)
                {
                    target.reactions ??= new Dictionary<string, List<string>>();
                    if (!target.reactions.TryGetValue(cleanEmoji, out var users))
                    {
                        users = new List<string>();
                        target.reactions[cleanEmoji] = users;
                    }

                    var existingIndex = users.FindIndex(u => string.Equals(u, actor, StringComparison.OrdinalIgnoreCase));
                    if (existingIndex >= 0)
                    {
                        users.RemoveAt(existingIndex);
                        if (users.Count == 0)
                        {
                            target.reactions.Remove(cleanEmoji);
                        }
                    }
                    else
                    {
                        users.Add(actor);
                    }

                    updatedReactions = target.reactions.ToDictionary(k => k.Key, v => v.Value.ToList());
                    SaveHistoryToDiskLocked();
                }
            }
        }

        if (updatedReactions is not null)
        {
            await Clients.All.SendAsync("ReactionUpdated", new
            {
                roomId = cleanRoom,
                messageId,
                reactions = updatedReactions
            });
        }
    }

    public async Task SendTyping(string roomId)
    {
        var cleanRoom = string.IsNullOrWhiteSpace(roomId) ? "genel" : roomId.Trim();
        var username = GetEffectiveUserName();
        await Clients.Others.SendAsync("UserTyping", new { roomId = cleanRoom, username });
    }

    public async Task NotifyScreenShareState(string roomId, bool isSharing)
    {
        var username = GetEffectiveUserName();
        await Clients.All.SendAsync("PeerScreenShareChanged", new { username, isSharing });
    }

    public async Task RegisterAccount(string username, string email, string password, string securityQuestion, string securityAnswer, string inviteCode)
    {
        var ip = ConnectionIps.GetOrAdd(Context.ConnectionId, _ => GetClientIp());
        if (BannedIps.TryGetValue(ip, out var banReason))
        {
            await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(false, $"IP adresiniz yasaklı ({banReason}).", null, ip));
            return;
        }

        var u = (username ?? "").Trim();
        var em = (email ?? "").Trim();
        var pw = password ?? "";
        var sq = (securityQuestion ?? "").Trim();
        var sa = (securityAnswer ?? "").Trim();
        var invCode = (inviteCode ?? "").Trim().ToUpperInvariant();

        if (u.Length < 3 || !em.Contains('@') || pw.Length < 4 || sq.Length < 3 || sa.Length < 2 || string.IsNullOrWhiteSpace(invCode))
        {
            await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(false, "Lütfen tüm alanları kurallara uygun doldurun.", null, ip));
            return;
        }

        string? failure = null;
        UserAccountRecord? created = null;

        lock (InvitesLock)
        lock (AccountsLock)
        {
            if (!InviteCodes.TryGetValue(invCode, out var inv) || !inv.isActive)
                failure = "Geçersiz veya pasif onay kodu.";
            else if (inv.maxUses > 0 && inv.usedCount >= inv.maxUses)
                failure = "Bu onay kodunun kullanım limiti dolmuş.";
            else if (UserAccounts.ContainsKey(u))
                failure = "Bu kullanıcı adı zaten kayıtlı.";
            else if (UserAccounts.Values.Any(x => string.Equals(x.email, em, StringComparison.OrdinalIgnoreCase)))
                failure = "Bu e-posta adresi zaten kullanılıyor.";
            else
            {
                inv.usedCount++;
                if (inv.maxUses > 0 && inv.usedCount >= inv.maxUses) inv.isActive = false;
                SaveInvitesToDiskLocked();

                var defaultRole = "Uye";
                lock (RolesLock)
                {
                    var def = RoleDefinitions.Values.FirstOrDefault(r => r.isDefaultMemberRole);
                    if (def is not null && !string.IsNullOrWhiteSpace(def.name)) defaultRole = def.name;
                }

                var salt = GenerateSalt();
                created = new UserAccountRecord
                {
                    username = u,
                    email = em,
                    passwordSalt = salt,
                    passwordHash = HashWithSalt(pw, salt),
                    securityQuestion = sq,
                    securityAnswerHash = HashWithSalt(NormalizeAnswer(sa), salt),
                    inviteCodeUsed = invCode,
                    roleName = defaultRole,
                    bio = "",
                    avatarUrl = "",
                    isAdmin = false,
                    registerIp = ip,
                    lastIp = ip,
                    createdAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm"),
                    lastLoginAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm")
                };
                UserAccounts[u] = created;
                SaveAccountsToDiskLocked();
            }
        }

        if (failure is not null || created is null)
        {
            await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(false, failure ?? "Kayıt başarısız.", null, ip));
            return;
        }

        AuthenticatedConnections[Context.ConnectionId] = created.username;
        ConnectedUsers[Context.ConnectionId] = created.username;
        await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(true, "Üyelik oluşturuldu.", created, ip));
        await BroadcastPresenceAsync();
        await BroadcastMemberDirectoryAsync();
    }

    public async Task LoginAccount(string username, string password)
    {
        var ip = ConnectionIps.GetOrAdd(Context.ConnectionId, _ => GetClientIp());
        if (BannedIps.TryGetValue(ip, out var banReason))
        {
            await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(false, $"IP adresiniz yasaklı ({banReason}).", null, ip));
            return;
        }

        var u = (username ?? "").Trim();
        var pw = password ?? "";
        string? failure = null;
        UserAccountRecord? acc = null;

        lock (AccountsLock)
        {
            if (!UserAccounts.TryGetValue(u, out acc))
                failure = "Kullanıcı bulunamadı.";
            else if (acc.isBanned)
                failure = $"Hesabınız yasaklandı. Sebep: {acc.banReason}";
            else if (!string.Equals(HashWithSalt(pw, acc.passwordSalt), acc.passwordHash, StringComparison.Ordinal))
                failure = "Şifre hatalı.";
            else
            {
                if (string.IsNullOrWhiteSpace(acc.roleName)) acc.roleName = acc.isAdmin ? "Admin" : "Uye";
                acc.lastIp = ip;
                acc.lastLoginAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm");
                SaveAccountsToDiskLocked();
            }
        }

        if (failure is not null || acc is null)
        {
            await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(false, failure ?? "Giriş başarısız.", null, ip));
            return;
        }

        AuthenticatedConnections[Context.ConnectionId] = acc.username;
        ConnectedUsers[Context.ConnectionId] = acc.username;
        await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(true, "Giriş başarılı.", acc, ip));

        var myReqs = PendingRequests.Values.Where(r => string.Equals(r.toUser, acc.username, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (myReqs.Length > 0) await Clients.Caller.SendAsync("SyncFriendRequests", myReqs);

        if (acc.isAdmin)
        {
            await SendAdminRolesAsync();
            await SendAdminUsersAsync();
            await SendAdminInvitesAsync();
        }
        await BroadcastPresenceAsync();
        await BroadcastMemberDirectoryAsync();
    }

    public async Task UpdateOwnProfile(string email, string bio, string avatarUrl, string securityQuestion, string securityAnswer)
    {
        if (!TryGetAuthenticatedAccount(out var authUser, out var acc) || acc is null) return;
        var ip = ConnectionIps.GetOrAdd(Context.ConnectionId, _ => GetClientIp());
        var cleanEmail = (email ?? "").Trim();
        var cleanBio = (bio ?? "").Trim();
        var cleanAvatar = (avatarUrl ?? "").Trim();
        var cleanSq = (securityQuestion ?? "").Trim();
        var cleanSa = (securityAnswer ?? "").Trim();

        if (!string.IsNullOrWhiteSpace(cleanEmail) && !cleanEmail.Contains('@'))
        {
            await Clients.Caller.SendAsync("ProfileUpdated", false, "Geçerli bir e-posta adresi girin.", BuildAuthPayload(true, "", acc, ip));
            return;
        }

        if (cleanBio.Length > 160) cleanBio = cleanBio[..160];

        lock (AccountsLock)
        {
            if (!string.IsNullOrWhiteSpace(cleanEmail) &&
                UserAccounts.Values.Any(x => !string.Equals(x.username, authUser, StringComparison.OrdinalIgnoreCase) &&
                                           string.Equals(x.email, cleanEmail, StringComparison.OrdinalIgnoreCase)))
            {
                _ = Clients.Caller.SendAsync("ProfileUpdated", false, "Bu e-posta başka bir hesapta kullanılıyor.", BuildAuthPayload(true, "", acc, ip));
                return;
            }

            if (!string.IsNullOrWhiteSpace(cleanEmail)) acc.email = cleanEmail;
            acc.bio = cleanBio;
            acc.avatarUrl = cleanAvatar;
            if (!string.IsNullOrWhiteSpace(cleanSq)) acc.securityQuestion = cleanSq;
            if (!string.IsNullOrWhiteSpace(cleanSa)) acc.securityAnswerHash = HashWithSalt(NormalizeAnswer(cleanSa), acc.passwordSalt);
            SaveAccountsToDiskLocked();
        }

        await Clients.Caller.SendAsync("ProfileUpdated", true, "Profil bilgileri güncellendi.", BuildAuthPayload(true, "Profil güncellendi.", acc, ip));
        await BroadcastPresenceAsync();
        await BroadcastMemberDirectoryAsync();
    }

    public async Task GetSecurityQuestionForReset(string username)
    {
        var u = (username ?? "").Trim();
        if (UserAccounts.TryGetValue(u, out var acc))
            await Clients.Caller.SendAsync("SecurityQuestionResult", true, acc.username, acc.securityQuestion);
        else
            await Clients.Caller.SendAsync("SecurityQuestionResult", false, u, "");
    }

    public async Task ResetPasswordBySecurity(string username, string securityAnswer, string newPassword)
    {
        var u = (username ?? "").Trim();
        var sa = NormalizeAnswer(securityAnswer);
        var np = newPassword ?? "";
        if (np.Length < 4)
        {
            await Clients.Caller.SendAsync("ResetPasswordResult", false, "Yeni şifre en az 4 karakter olmalı.");
            return;
        }

        lock (AccountsLock)
        {
            if (!UserAccounts.TryGetValue(u, out var acc))
            {
                _ = Clients.Caller.SendAsync("ResetPasswordResult", false, "Kullanıcı bulunamadı.");
                return;
            }
            if (!string.Equals(HashWithSalt(sa, acc.passwordSalt), acc.securityAnswerHash, StringComparison.Ordinal))
            {
                _ = Clients.Caller.SendAsync("ResetPasswordResult", false, "Güvenlik cevabı hatalı.");
                return;
            }
            var salt = GenerateSalt();
            acc.passwordSalt = salt;
            acc.passwordHash = HashWithSalt(np, salt);
            acc.securityAnswerHash = HashWithSalt(sa, salt);
            SaveAccountsToDiskLocked();
        }

        await Clients.Caller.SendAsync("ResetPasswordResult", true, "Şifreniz güncellendi.");
    }

    public async Task AdminGetRoles() { if (IsCallerAdmin()) await SendAdminRolesAsync(); }

    private async Task SendAdminRolesAsync()
    {
        List<RoleDefinitionRecord> list;
        lock (RolesLock)
        {
            list = RoleDefinitions.Values.OrderBy(r => r.name == "Admin" ? 0 : (r.name == "Uye" ? 1 : 2)).ThenBy(r => r.name).ToList();
        }
        await Clients.Caller.SendAsync("AdminReceiveRoles", list);
    }

    public Task AdminSaveRole(string roleName, string roleColor, string roleBadge, bool writeAllChannels, string[] allowedWriteChannels, bool canVoice, bool setAsDefaultMember)
        => AdminSaveRoleWithView(roleName, roleColor, roleBadge, writeAllChannels, allowedWriteChannels, canVoice, setAsDefaultMember, null);

    public async Task AdminSaveRoleWithView(string roleName, string roleColor, string roleBadge, bool writeAllChannels, string[] allowedWriteChannels, bool canVoice, bool setAsDefaultMember, string[]? allowedViewChannels)
    {
        if (!IsCallerAdmin()) return;
        var cleanName = (roleName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanName)) return;
        var cleanColor = string.IsNullOrWhiteSpace(roleColor) ? "#7cc0ff" : roleColor.Trim();
        var cleanBadge = (roleBadge ?? "").Trim();

        var allowedWrite = (allowedWriteChannels ?? Array.Empty<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var allowedView = (allowedViewChannels ?? Array.Empty<string>())
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        lock (RolesLock)
        {
            if (setAsDefaultMember)
            {
                foreach (var r in RoleDefinitions.Values) r.isDefaultMemberRole = false;
            }

            if (RoleDefinitions.TryGetValue(cleanName, out var existing))
            {
                existing.color = cleanColor;
                existing.badge = cleanBadge;
                existing.writeAllChannels = writeAllChannels;
                existing.allowedWriteChannels = allowedWrite;
                if (allowedViewChannels is not null) existing.allowedViewChannels = allowedView;
                existing.canVoice = canVoice;
                if (setAsDefaultMember) existing.isDefaultMemberRole = true;
            }
            else
            {
                RoleDefinitions[cleanName] = new RoleDefinitionRecord
                {
                    name = cleanName,
                    color = cleanColor,
                    badge = cleanBadge,
                    writeAllChannels = writeAllChannels,
                    allowedWriteChannels = allowedWrite,
                    allowedViewChannels = allowedView,
                    canVoice = canVoice,
                    isDefaultMemberRole = setAsDefaultMember
                };
            }

            if (!RoleDefinitions.Values.Any(r => r.isDefaultMemberRole) && RoleDefinitions.TryGetValue("Uye", out var uye))
            {
                uye.isDefaultMemberRole = true;
            }
            SaveRolesToDiskLocked();
        }

        await SendAdminRolesAsync();
        await BroadcastPresenceAsync();
        await BroadcastMemberDirectoryAsync();

        List<UserAccountRecord> affected;
        lock (AccountsLock)
        {
            affected = UserAccounts.Values.Where(u => !u.isBanned && string.Equals(u.roleName, cleanName, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        foreach (var acc in affected)
        {
            var payload = BuildPermissionsPayload(acc);
            foreach (var connId in GetConnectionsByUserName(acc.username))
            {
                await Clients.Client(connId).SendAsync("AccountRestrictionsUpdated", payload);
            }
        }
    }

    public async Task AdminDeleteRole(string roleName)
    {
        if (!IsCallerAdmin()) return;
        var cleanName = (roleName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanName) ||
            string.Equals(cleanName, "Admin", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(cleanName, "Uye", StringComparison.OrdinalIgnoreCase)) return;

        lock (RolesLock)
        {
            RoleDefinitions.TryRemove(cleanName, out _);
            SaveRolesToDiskLocked();
        }

        lock (AccountsLock)
        {
            foreach (var u in UserAccounts.Values)
            {
                if (string.Equals(u.roleName, cleanName, StringComparison.OrdinalIgnoreCase)) u.roleName = "Uye";
            }
            SaveAccountsToDiskLocked();
        }

        await SendAdminRolesAsync();
        await SendAdminUsersAsync();
        await BroadcastPresenceAsync();
        await BroadcastMemberDirectoryAsync();
    }

    public async Task AdminSyncGitHubUsers(string gistId, string fileName, string payloadJson)
    {
        if (!IsCallerAdmin()) return;
        lock (AccountsLock)
        {
            SaveAccountsToDiskLocked();
        }
        await UserGistBackup.BackupUsersToGistAsync();
    }

    public async Task AdminRestoreGitHubUsers(List<UserAccountRecord> users)
    {
        if (!IsCallerAdmin() || users is null) return;

        lock (AccountsLock)
        {
            foreach (var incoming in users)
            {
                if (incoming is null || string.IsNullOrWhiteSpace(incoming.username)) continue;
                var uname = incoming.username.Trim();
                NormalizeAndMigrateAccount(incoming);

                if (UserAccounts.TryGetValue(uname, out var existing))
                {
                    if (!string.IsNullOrWhiteSpace(incoming.email)) existing.email = incoming.email;
                    if (!string.IsNullOrWhiteSpace(incoming.passwordHash)) existing.passwordHash = incoming.passwordHash;
                    if (!string.IsNullOrWhiteSpace(incoming.passwordSalt)) existing.passwordSalt = incoming.passwordSalt;
                    if (!string.IsNullOrWhiteSpace(incoming.securityQuestion)) existing.securityQuestion = incoming.securityQuestion;
                    if (!string.IsNullOrWhiteSpace(incoming.securityAnswerHash)) existing.securityAnswerHash = incoming.securityAnswerHash;
                    if (!string.IsNullOrWhiteSpace(incoming.roleName)) existing.roleName = incoming.roleName;
                    existing.isAdmin = incoming.isAdmin;
                    existing.isBanned = incoming.isBanned;
                    existing.banReason = incoming.banReason ?? "";
                    existing.muteChat = incoming.muteChat;
                    existing.muteVoice = incoming.muteVoice;
                    existing.restrictionNote = incoming.restrictionNote ?? "";
                    existing.bio = incoming.bio ?? existing.bio;
                    existing.avatarUrl = incoming.avatarUrl ?? existing.avatarUrl;
                }
                else
                {
                    if (string.IsNullOrWhiteSpace(incoming.passwordHash))
                    {
                        var salt = GenerateSalt();
                        incoming.passwordSalt = salt;
                        incoming.passwordHash = HashWithSalt("123456", salt);
                        incoming.securityAnswerHash = HashWithSalt(NormalizeAnswer("zenoris"), salt);
                    }
                    incoming.createdAt = string.IsNullOrWhiteSpace(incoming.createdAt)
                        ? DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm")
                        : incoming.createdAt;
                    UserAccounts[uname] = incoming;
                }
            }
            SaveAccountsToDiskLocked();
        }

        await SendAdminUsersAsync();
        await BroadcastPresenceAsync();
        await BroadcastMemberDirectoryAsync();
    }

    public async Task AdminCreateGameChannels(string gameName)
    {
        if (!IsCallerAdmin()) return;
        var slug = NormalizeChannelSlug(gameName);
        if (string.IsNullOrWhiteSpace(slug)) return;

        lock (HistoryLock)
        {
            ChannelHistories.TryAdd($"{slug}-alim-satim", new List<ChatMessageItem>());
            ChannelHistories.TryAdd($"{slug}-sohbet", new List<ChatMessageItem>());
            SaveHistoryToDiskLocked();
        }
        await Clients.All.SendAsync("ChannelsUpdated", GetOrderedChannelNames());
    }

    public async Task AdminRenameChannel(string oldChannelName, string newChannelName)
    {
        if (!IsCallerAdmin()) return;
        var oldSlug = (oldChannelName ?? "").Trim();
        var newSlug = NormalizeChannelSlug(newChannelName);
        if (string.IsNullOrWhiteSpace(oldSlug) || string.IsNullOrWhiteSpace(newSlug) || IsProtectedChannel(oldSlug)) return;

        Dictionary<string, List<ChatMessageItem>>? snapshot = null;
        lock (HistoryLock)
        {
            if (ChannelHistories.ContainsKey(newSlug)) return;
            if (ChannelHistories.TryRemove(oldSlug, out var items))
            {
                items ??= new List<ChatMessageItem>();
                foreach (var m in items) m.channel = newSlug;
                ChannelHistories[newSlug] = items;
                SaveHistoryToDiskLocked();
                snapshot = ChannelHistories.ToDictionary(k => k.Key, v => v.Value.ToList());
            }
        }

        if (snapshot is not null)
        {
            await Clients.All.SendAsync("ChannelsUpdated", GetOrderedChannelNames());
            await Clients.All.SendAsync("ReceiveChannelHistory", snapshot);
        }
    }

    public async Task AdminDeleteChannel(string channelName)
    {
        if (!IsCallerAdmin()) return;
        var slug = (channelName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(slug) || IsProtectedChannel(slug)) return;

        lock (HistoryLock)
        {
            if (ChannelHistories.TryRemove(slug, out _)) SaveHistoryToDiskLocked();
        }
        await Clients.All.SendAsync("ChannelsUpdated", GetOrderedChannelNames());
    }

    public async Task AdminClearChannelHistory(string channelName)
    {
        if (!IsCallerAdmin()) return;
        var slug = (channelName ?? "").Trim();
        if (string.IsNullOrWhiteSpace(slug)) return;

        Dictionary<string, List<ChatMessageItem>>? snapshot = null;
        lock (HistoryLock)
        {
            if (ChannelHistories.ContainsKey(slug))
            {
                ChannelHistories[slug] = new List<ChatMessageItem>();
                SaveHistoryToDiskLocked();
                snapshot = ChannelHistories.ToDictionary(k => k.Key, v => v.Value.ToList());
            }
        }
        if (snapshot is not null)
        {
            await Clients.All.SendAsync("ReceiveChannelHistory", snapshot);
        }
    }

    public async Task AdminGetInvites() { if (IsCallerAdmin()) await SendAdminInvitesAsync(); }

    private async Task SendAdminInvitesAsync()
    {
        List<InviteCodeRecord> list;
        lock (InvitesLock) { list = InviteCodes.Values.OrderBy(i => i.code).ToList(); }
        await Clients.Caller.SendAsync("AdminReceiveInvites", list);
    }

    public async Task AdminCreateInviteCode(string customCode, int maxUses)
    {
        if (!IsCallerAdmin() || !TryGetAuthenticatedAccount(out var actor, out _)) return;
        var code = string.IsNullOrWhiteSpace(customCode)
            ? "ZEN-" + Guid.NewGuid().ToString("N")[..6].ToUpperInvariant()
            : customCode.Trim().ToUpperInvariant();

        InviteCodeRecord created;
        lock (InvitesLock)
        {
            created = new InviteCodeRecord
            {
                code = code,
                createdBy = actor,
                maxUses = Math.Max(1, maxUses),
                createdAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm"),
                isActive = true
            };
            InviteCodes[code] = created;
            SaveInvitesToDiskLocked();
        }
        await Clients.Caller.SendAsync("InviteCodeCreated", created);
        await SendAdminInvitesAsync();
    }

    public async Task AdminGetUsers() { if (IsCallerAdmin()) await SendAdminUsersAsync(); }

    private async Task SendAdminUsersAsync()
    {
        object[] list;
        lock (AccountsLock)
        {
            list = UserAccounts.Values.OrderBy(u => u.username).Select(u => new
            {
                u.username,
                u.email,
                u.bio,
                u.avatarUrl,
                u.securityQuestion,
                u.inviteCodeUsed,
                roleName = string.IsNullOrWhiteSpace(u.roleName) ? (u.isAdmin ? "Admin" : "Uye") : u.roleName,
                u.isAdmin,
                u.isBanned,
                u.banReason,
                u.muteChat,
                u.muteVoice,
                u.restrictionNote,
                u.registerIp,
                u.lastIp,
                u.createdAt,
                u.lastLoginAt
            }).Cast<object>().ToArray();
        }
        await Clients.Caller.SendAsync("AdminReceiveUsers", list);
    }

    public async Task AdminAddUser(string username, string email, string password, string securityQuestion, string securityAnswer, string roleName, bool isAdmin)
    {
        if (!IsCallerAdmin() || !TryGetAuthenticatedAccount(out var actor, out _)) return;

        var cleanUser = (username ?? "").Trim();
        var cleanEmail = (email ?? "").Trim();
        var cleanPass = password ?? "";
        var cleanSecQ = string.IsNullOrWhiteSpace(securityQuestion) ? "Güvenlik sorusu" : securityQuestion.Trim();
        var cleanSecA = string.IsNullOrWhiteSpace(securityAnswer) ? "cevap" : securityAnswer.Trim();
        var cleanRole = string.IsNullOrWhiteSpace(roleName) ? (isAdmin ? "Admin" : "Uye") : roleName.Trim();

        if (cleanUser.Length < 3 || cleanPass.Length < 4)
        {
            await Clients.Caller.SendAsync("ActionRestricted", "Kullanıcı adı en az 3, şifre en az 4 karakter olmalı.");
            return;
        }

        string? errorMsg = null;
        lock (AccountsLock)
        {
            if (UserAccounts.ContainsKey(cleanUser))
            {
                errorMsg = $"'{cleanUser}' kullanıcı adı zaten kayıtlı.";
            }
            else if (!string.IsNullOrWhiteSpace(cleanEmail) &&
                     UserAccounts.Values.Any(x => string.Equals(x.email, cleanEmail, StringComparison.OrdinalIgnoreCase)))
            {
                errorMsg = $"'{cleanEmail}' e-posta adresi zaten kullanılıyor.";
            }
            else
            {
                lock (RolesLock)
                {
                    if (!RoleDefinitions.ContainsKey(cleanRole))
                    {
                        cleanRole = isAdmin ? "Admin" : "Uye";
                    }
                }

                var salt = GenerateSalt();
                var effectiveAdmin = isAdmin || string.Equals(cleanRole, "Admin", StringComparison.OrdinalIgnoreCase);
                var nowText = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm");

                UserAccounts[cleanUser] = new UserAccountRecord
                {
                    username = cleanUser,
                    email = cleanEmail,
                    passwordSalt = salt,
                    passwordHash = HashWithSalt(cleanPass, salt),
                    securityQuestion = cleanSecQ,
                    securityAnswerHash = HashWithSalt(NormalizeAnswer(cleanSecA), salt),
                    inviteCodeUsed = $"ACP:{actor}",
                    roleName = cleanRole,
                    bio = "",
                    avatarUrl = "",
                    isAdmin = effectiveAdmin,
                    registerIp = "admin-panel",
                    lastIp = "admin-panel",
                    createdAt = nowText,
                    lastLoginAt = "-"
                };

                SaveAccountsToDiskLocked();
            }
        }

        if (errorMsg is not null)
        {
            await Clients.Caller.SendAsync("ActionRestricted", errorMsg);
            return;
        }

        await SendAdminUsersAsync();
        await BroadcastMemberDirectoryAsync();
    }

    public async Task AdminDeleteUser(string targetUsername)
    {
        if (!IsCallerAdmin() || !TryGetAuthenticatedAccount(out var actor, out _)) return;

        var target = (targetUsername ?? "").Trim();
        if (string.IsNullOrWhiteSpace(target)) return;

        if (string.Equals(target, actor, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(target, "admin", StringComparison.OrdinalIgnoreCase))
        {
            await Clients.Caller.SendAsync("ActionRestricted", "Kendi hesabınız veya varsayılan 'admin' hesabı silinemez.");
            return;
        }

        UserAccountRecord? removed = null;
        lock (AccountsLock)
        {
            if (UserAccounts.TryRemove(target, out removed))
            {
                SaveAccountsToDiskLocked();
            }
        }

        if (removed is null)
        {
            await Clients.Caller.SendAsync("ActionRestricted", $"'{target}' kullanıcısı bulunamadı.");
            return;
        }

        foreach (var connId in GetConnectionsByUserName(removed.username))
        {
            ConnectedUsers.TryRemove(connId, out _);
            AuthenticatedConnections.TryRemove(connId, out _);
            VoiceUsers.TryRemove(connId, out _);
            SpeakingConnections[connId] = false;
            await Clients.Client(connId).SendAsync("ForceBanned", "Hesabınız yönetici tarafından silindi.");
        }

        await SendAdminUsersAsync();
        await BroadcastPresenceAsync();
        await BroadcastMemberDirectoryAsync();
    }

    public async Task AdminUpdateUser(string targetUsername, string email, string securityQuestion, string newSecurityAnswer, string newPassword, string roleName, bool isAdmin, bool isBanned, string banReason, bool muteChat, bool muteVoice, string restrictionNote, bool banIpAlso)
    {
        if (!IsCallerAdmin()) return;
        var target = (targetUsername ?? "").Trim();
        UserAccountRecord? acc;

        lock (AccountsLock)
        {
            if (!UserAccounts.TryGetValue(target, out acc)) return;
            if (!string.IsNullOrWhiteSpace(email)) acc.email = email.Trim();
            if (!string.IsNullOrWhiteSpace(securityQuestion)) acc.securityQuestion = securityQuestion.Trim();
            if (!string.IsNullOrWhiteSpace(newSecurityAnswer)) acc.securityAnswerHash = HashWithSalt(NormalizeAnswer(newSecurityAnswer), acc.passwordSalt);
            if (!string.IsNullOrWhiteSpace(newPassword) && newPassword.Length >= 4)
            {
                var salt = GenerateSalt();
                acc.passwordSalt = salt;
                acc.passwordHash = HashWithSalt(newPassword, salt);
            }
            acc.roleName = string.IsNullOrWhiteSpace(roleName) ? (isAdmin ? "Admin" : "Uye") : roleName.Trim();
            acc.isAdmin = isAdmin;
            acc.isBanned = isBanned;
            acc.banReason = (banReason ?? "").Trim();
            acc.muteChat = muteChat;
            acc.muteVoice = muteVoice;
            acc.restrictionNote = (restrictionNote ?? "").Trim();

            if (banIpAlso && !string.IsNullOrWhiteSpace(acc.lastIp) && acc.lastIp != "cloud")
            {
                BannedIps[acc.lastIp] = string.IsNullOrWhiteSpace(acc.banReason) ? "Admin tarafından yasaklandı" : acc.banReason;
            }
            SaveAccountsToDiskLocked();
        }

        foreach (var connId in GetConnectionsByUserName(acc.username))
        {
            if (acc.isBanned)
            {
                ConnectedUsers.TryRemove(connId, out _);
                AuthenticatedConnections.TryRemove(connId, out _);
                await Clients.Client(connId).SendAsync("ForceBanned", $"Hesabınız yasaklandı. Sebep: {acc.banReason}");
            }
            else
            {
                await Clients.Client(connId).SendAsync("AccountRestrictionsUpdated", BuildPermissionsPayload(acc));
            }
        }

        await SendAdminUsersAsync();
        await BroadcastPresenceAsync();
        await BroadcastMemberDirectoryAsync();
    }

    public async Task AdminUnbanIp(string ipAddress)
    {
        if (!IsCallerAdmin()) return;
        if (!string.IsNullOrWhiteSpace(ipAddress))
        {
            BannedIps.TryRemove(ipAddress.Trim(), out _);
            await SendAdminUsersAsync();
        }
    }

    public async Task SendMessageToChannel(string channel, string senderName, string message)
    {
        if (string.IsNullOrWhiteSpace(message) || !TryGetAuthenticatedAccount(out var authUser, out var acc) || acc is null) return;
        if (!CanAccountWriteChannel(acc, channel))
        {
            await Clients.Caller.SendAsync("ActionRestricted", $"'{channel}' odasına yazı yazma yetkiniz bulunmuyor.");
            return;
        }

        var cleanChannel = string.IsNullOrWhiteSpace(channel) ? "genel" : channel.Trim();
        var cleanMsg = message.Trim();
        var timeText = DateTime.UtcNow.ToString("HH:mm");
        var role = GetRoleForAccount(acc);

        var item = new ChatMessageItem
        {
            id = Guid.NewGuid().ToString("N"),
            channel = cleanChannel,
            senderName = authUser,
            message = cleanMsg,
            timeText = timeText
        };

        lock (HistoryLock)
        {
            var list = ChannelHistories.GetOrAdd(cleanChannel, _ => new List<ChatMessageItem>());
            list.Add(item);
            while (list.Count > MaxHistoryPerChannel) list.RemoveAt(0);
            SaveHistoryToDiskLocked();
        }

        await Clients.All.SendAsync("ReceiveMessage", cleanChannel, authUser, cleanMsg, timeText, item.id, role.color, role.badge, acc.avatarUrl);
        await _webPushService.NotifyChannelAsync(cleanChannel, authUser, cleanMsg);
    }

    public async Task EditChannelMessage(string channel, string messageId, string newMessage)
    {
        if (!TryGetAuthenticatedAccount(out var authUser, out var acc) || acc is null) return;
        var cleanChannel = string.IsNullOrWhiteSpace(channel) ? "genel" : channel.Trim();
        var cleanText = (newMessage ?? "").Trim();
        if (string.IsNullOrWhiteSpace(messageId) || string.IsNullOrWhiteSpace(cleanText)) return;

        ChatMessageItem? target = null;
        lock (HistoryLock)
        {
            if (ChannelHistories.TryGetValue(cleanChannel, out var list))
            {
                target = list.FirstOrDefault(m => m.id == messageId);
                if (target is not null && !target.isDeleted)
                {
                    if (!acc.isAdmin && !string.Equals(target.senderName, authUser, StringComparison.OrdinalIgnoreCase)) return;
                    target.previousMessage ??= target.message;
                    target.message = cleanText;
                    target.isEdited = true;
                    SaveHistoryToDiskLocked();
                }
                else
                {
                    target = null;
                }
            }
        }

        if (target is not null)
        {
            await Clients.All.SendAsync("MessageEdited", cleanChannel, target.id, target.message, target.isEdited);
        }
    }

    public async Task DeleteChannelMessage(string channel, string messageId)
    {
        if (!TryGetAuthenticatedAccount(out var authUser, out var acc) || acc is null) return;
        var cleanChannel = string.IsNullOrWhiteSpace(channel) ? "genel" : channel.Trim();
        if (string.IsNullOrWhiteSpace(messageId)) return;

        ChatMessageItem? target = null;
        lock (HistoryLock)
        {
            if (ChannelHistories.TryGetValue(cleanChannel, out var list))
            {
                target = list.FirstOrDefault(m => m.id == messageId);
                if (target is not null && !target.isDeleted)
                {
                    if (!acc.isAdmin && !string.Equals(target.senderName, authUser, StringComparison.OrdinalIgnoreCase)) return;
                    target.previousMessage = target.message;
                    target.isDeleted = true;
                    SaveHistoryToDiskLocked();
                }
                else
                {
                    target = null;
                }
            }
        }

        if (target is not null)
        {
            await Clients.All.SendAsync("MessageDeleted", cleanChannel, target.id, true);
        }
    }

    public async Task RestoreChannelMessage(string channel, string messageId)
    {
        if (!TryGetAuthenticatedAccount(out var authUser, out var acc) || acc is null) return;
        var cleanChannel = string.IsNullOrWhiteSpace(channel) ? "genel" : channel.Trim();
        if (string.IsNullOrWhiteSpace(messageId)) return;

        ChatMessageItem? target = null;
        lock (HistoryLock)
        {
            if (ChannelHistories.TryGetValue(cleanChannel, out var list))
            {
                target = list.FirstOrDefault(m => m.id == messageId);
                if (target is not null && target.isDeleted && !string.IsNullOrWhiteSpace(target.previousMessage))
                {
                    if (!acc.isAdmin && !string.Equals(target.senderName, authUser, StringComparison.OrdinalIgnoreCase)) return;
                    target.message = target.previousMessage;
                    target.isDeleted = false;
                    SaveHistoryToDiskLocked();
                }
                else
                {
                    target = null;
                }
            }
        }

        if (target is not null)
        {
            await Clients.All.SendAsync("MessageRestored", cleanChannel, target.id, target.message, target.isEdited);
        }
    }

    public async Task SetAcpState(bool isAcp)
    {
        if (!TryGetAuthenticatedAccount(out _, out _)) return;
        AcpConnections[Context.ConnectionId] = isAcp;
        await BroadcastPresenceAsync();
    }

    public async Task SetSpeakingState(bool isSpeaking)
    {
        if (!TryGetAuthenticatedAccount(out _, out _)) return;
        SpeakingConnections[Context.ConnectionId] = isSpeaking;
        await BroadcastPresenceAsync();
    }

    public async Task SetDeafenedState(bool isDeafened)
    {
        if (!TryGetAuthenticatedAccount(out _, out _)) return;
        DeafenedConnections[Context.ConnectionId] = isDeafened;
        await BroadcastPresenceAsync();
    }

    public async Task SetVoiceState(bool inVoice, string nickName)
    {
        if (!TryGetAuthenticatedAccount(out var authUser, out var acc) || acc is null) return;
        if (inVoice)
        {
            if (!acc.isAdmin && !GetRoleForAccount(acc).canVoice) return;
            if (acc.muteVoice) return;
            VoiceUsers[Context.ConnectionId] = authUser;
        }
        else
        {
            VoiceUsers.TryRemove(Context.ConnectionId, out _);
            SpeakingConnections[Context.ConnectionId] = false;
        }
        await BroadcastPresenceAsync();
    }

    public async Task SendVoiceSignal(string targetConnectionId, string signalType, string payloadJson)
    {
        if (!TryGetAuthenticatedAccount(out _, out _)) return;
        if (!string.IsNullOrWhiteSpace(targetConnectionId))
        {
            await Clients.Client(targetConnectionId).SendAsync("ReceiveVoiceSignal", Context.ConnectionId, signalType, payloadJson);
        }
        else
        {
            await Clients.Others.SendAsync("ReceiveVoiceSignal", Context.ConnectionId, signalType, payloadJson);
        }
    }

    public async Task SendFriendRequest(string fromUser, string toUser)
    {
        if (!TryGetAuthenticatedAccount(out var authFrom, out _)) return;
        var cleanTo = (toUser ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanTo) || string.Equals(authFrom, cleanTo, StringComparison.OrdinalIgnoreCase)) return;

        var item = new FriendRequestItem { requestId = Guid.NewGuid().ToString("N"), fromUser = authFrom, toUser = cleanTo };
        PendingRequests[item.requestId] = item;

        var targets = GetConnectionsByUserName(cleanTo);
        if (targets.Count > 0) await Clients.Clients(targets).SendAsync("ReceiveFriendRequest", item);
        await Clients.Caller.SendAsync("FriendRequestSent", item);
    }

    public async Task RespondFriendRequest(string requestId, bool accepted)
    {
        if (!TryGetAuthenticatedAccount(out _, out _)) return;
        if (!PendingRequests.TryRemove(requestId, out var item)) return;

        var payload = new { item.requestId, item.fromUser, item.toUser, accepted };
        await Clients.Caller.SendAsync("FriendRequestResolved", payload);
        var senders = GetConnectionsByUserName(item.fromUser);
        if (senders.Count > 0) await Clients.Clients(senders).SendAsync("FriendRequestResolved", payload);
    }

    public async Task RemoveFriendMutual(string actorUser, string targetUser)
    {
        if (!TryGetAuthenticatedAccount(out var authActor, out _)) return;
        var targets = GetConnectionsByUserName((targetUser ?? "").Trim());
        if (targets.Count > 0) await Clients.Clients(targets).SendAsync("FriendRemovedByPeer", authActor);
    }

    public async Task BlockUserMutual(string actorUser, string targetUser)
    {
        if (!TryGetAuthenticatedAccount(out var authActor, out _)) return;
        var targets = GetConnectionsByUserName((targetUser ?? "").Trim());
        if (targets.Count > 0) await Clients.Clients(targets).SendAsync("BlockedByPeer", authActor);
    }

    private async Task BroadcastPresenceAsync()
    {
        var chatList = ConnectedUsers.Select(kvp =>
        {
            AcpConnections.TryGetValue(kvp.Key, out var acp);
            SpeakingConnections.TryGetValue(kvp.Key, out var spk);
            DeafenedConnections.TryGetValue(kvp.Key, out var deaf);
            UserAccounts.TryGetValue(kvp.Value, out var acc);
            var role = acc is not null ? GetRoleForAccount(acc) : new RoleDefinitionRecord();
            return new
            {
                connectionId = kvp.Key,
                name = kvp.Value,
                isAcp = acp,
                isSpeaking = spk,
                isDeafened = deaf,
                roleName = role.name,
                roleColor = role.color,
                roleBadge = role.badge,
                avatarUrl = acc?.avatarUrl ?? "",
                bio = acc?.bio ?? ""
            };
        }).ToArray();

        var voiceList = VoiceUsers.Select(kvp =>
        {
            AcpConnections.TryGetValue(kvp.Key, out var acp);
            SpeakingConnections.TryGetValue(kvp.Key, out var spk);
            DeafenedConnections.TryGetValue(kvp.Key, out var deaf);
            UserAccounts.TryGetValue(kvp.Value, out var acc);
            var role = acc is not null ? GetRoleForAccount(acc) : new RoleDefinitionRecord();
            return new
            {
                connectionId = kvp.Key,
                name = kvp.Value,
                isAcp = acp,
                isSpeaking = spk,
                isDeafened = deaf,
                roleName = role.name,
                roleColor = role.color,
                roleBadge = role.badge,
                avatarUrl = acc?.avatarUrl ?? "",
                bio = acc?.bio ?? ""
            };
        }).ToArray();

        await Clients.All.SendAsync("ReceivePresence", chatList, voiceList);
    }
}
