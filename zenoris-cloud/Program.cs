using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;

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

var app = builder.Build();

var wwwrootPath = Path.Combine(app.Environment.ContentRootPath, "wwwroot");
if (!Directory.Exists(wwwrootPath))
{
    Directory.CreateDirectory(wwwrootPath);
}

await UserGistBackup.RestoreUsersFromGistAsync();
ChatHub.ReloadAccountsFromDisk();

app.UseCors();
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "ok", service = "zenoris-server" }));
app.MapHub<ChatHub>("/chathub");

app.Run();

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
                if (!string.IsNullOrWhiteSpace(content) && trimmed.StartsWith("["))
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
    public string channel { get; set; } = "genel";
    public string senderName { get; set; } = "";
    public string message { get; set; } = "";
    public string timeText { get; set; } = "";
}

public sealed class RoleDefinitionRecord
{
    public string name { get; set; } = "Uye";
    public bool writeAllChannels { get; set; }
    public List<string> allowedWriteChannels { get; set; } = new();
    public bool canVoice { get; set; }
    public bool isDefaultMemberRole { get; set; }
}

public sealed class UserAccountRecord
{
    public string username { get; set; } = "";
    public string email { get; set; } = "";
    public string passwordHash { get; set; } = "";
    public string passwordSalt { get; set; } = "";
    public string securityQuestion { get; set; } = "";
    public string securityAnswerHash { get; set; } = "";
    public string inviteCodeUsed { get; set; } = "";
    public string roleName { get; set; } = "Uye";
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

public sealed class AuthResultPayload
{
    public bool ok { get; set; }
    public string message { get; set; } = "";
    public string username { get; set; } = "";
    public string email { get; set; } = "";
    public string securityQuestion { get; set; } = "";
    public string roleName { get; set; } = "Uye";
    public bool writeAllChannels { get; set; }
    public string[] allowedWriteChannels { get; set; } = Array.Empty<string>();
    public bool canVoice { get; set; }
    public bool isAdmin { get; set; }
    public bool muteChat { get; set; }
    public bool muteVoice { get; set; }
    public string restrictionNote { get; set; } = "";
    public string clientIp { get; set; } = "";
}

public sealed class ChatHub : Hub
{
    private const int MaxHistoryPerChannel = 100;

    private static readonly string HistoryFilePath = Path.Combine(AppContext.BaseDirectory, "zenoris-history.json");
    private static readonly string UsersFilePath = Path.Combine(AppContext.BaseDirectory, "zenoris-users.json");
    private static readonly string InvitesFilePath = Path.Combine(AppContext.BaseDirectory, "zenoris-invites.json");
    private static readonly string ChannelsFilePath = Path.Combine(AppContext.BaseDirectory, "zenoris-channels.json");
    private static readonly string RolesFilePath = Path.Combine(AppContext.BaseDirectory, "zenoris-roles.json");

    private static readonly ConcurrentDictionary<string, string> ConnectedUsers = new();
    private static readonly ConcurrentDictionary<string, string> AuthenticatedConnections = new();
    private static readonly ConcurrentDictionary<string, string> ConnectionIps = new();
    private static readonly ConcurrentDictionary<string, bool> AfkConnections = new();
    private static readonly ConcurrentDictionary<string, bool> SpeakingConnections = new();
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

    static ChatHub()
    {
        ChannelHistories["genel"] = new List<ChatMessageItem>
        {
            new()
            {
                channel = "genel",
                senderName = "Zenoris",
                message = "Zenoris bulut sunucusuna bağlandı.",
                timeText = ""
            }
        };
        ChannelHistories["sohbet-odası"] = new List<ChatMessageItem>();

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

    private string GetClientIp()
    {
        var httpContext = Context.GetHttpContext();
        var forwarded = httpContext?.Request.Headers["X-Forwarded-For"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(forwarded))
        {
            return forwarded.Split(',')[0].Trim();
        }
        return httpContext?.Connection.RemoteIpAddress?.ToString() ?? "unknown";
    }

    private static AuthResultPayload BuildAuthResult(bool ok, string message, UserAccountRecord? acc, string clientIp)
    {
        if (!ok || acc is null)
        {
            return new AuthResultPayload
            {
                ok = false,
                message = message,
                clientIp = clientIp
            };
        }

        RoleDefinitions.TryGetValue(acc.roleName ?? "Uye", out var role);
        var isAdmin = acc.isAdmin || string.Equals(acc.roleName, "Admin", StringComparison.OrdinalIgnoreCase);

        return new AuthResultPayload
        {
            ok = true,
            message = message,
            username = acc.username,
            email = acc.email,
            securityQuestion = acc.securityQuestion,
            roleName = string.IsNullOrWhiteSpace(acc.roleName) ? (isAdmin ? "Admin" : "Uye") : acc.roleName,
            writeAllChannels = isAdmin || (role?.writeAllChannels ?? false),
            allowedWriteChannels = role?.allowedWriteChannels?.ToArray() ?? new[] { "genel", "sohbet-odası" },
            canVoice = isAdmin || (role?.canVoice ?? false),
            isAdmin = isAdmin,
            muteChat = acc.muteChat,
            muteVoice = acc.muteVoice,
            restrictionNote = acc.restrictionNote,
            clientIp = clientIp
        };
    }

    public Task<AuthResultPayload> Register(
        string username,
        string password,
        string email = "",
        string securityQuestion = "",
        string securityAnswer = "",
        string inviteCode = "") =>
        RegisterAccount(username, password, email, securityQuestion, securityAnswer, inviteCode);

    public async Task<AuthResultPayload> RegisterAccount(
        string username,
        string password,
        string email = "",
        string securityQuestion = "",
        string securityAnswer = "",
        string inviteCode = "")
    {
        await Task.CompletedTask;
        var ip = GetClientIp();
        ConnectionIps[Context.ConnectionId] = ip;

        if (BannedIps.ContainsKey(ip))
        {
            return BuildAuthResult(false, "Bu IP adresi sistemden yasaklandı.", null, ip);
        }

        var cleanUser = (username ?? "").Trim();
        var cleanPass = password ?? "";
        var cleanEmail = (email ?? "").Trim();

        if (cleanUser.Length < 2 || cleanUser.Length > 24)
        {
            return BuildAuthResult(false, "Kullanıcı adı 2-24 karakter arasında olmalıdır.", null, ip);
        }

        if (cleanPass.Length < 4)
        {
            return BuildAuthResult(false, "Şifre en az 4 karakter olmalıdır.", null, ip);
        }

        lock (AccountsLock)
        {
            if (UserAccounts.ContainsKey(cleanUser))
            {
                return BuildAuthResult(false, "Bu kullanıcı adı zaten kayıtlı.", null, ip);
            }

            if (!string.IsNullOrWhiteSpace(cleanEmail) &&
                UserAccounts.Values.Any(u => string.Equals(u.email, cleanEmail, StringComparison.OrdinalIgnoreCase)))
            {
                return BuildAuthResult(false, "Bu e-posta adresi zaten kullanılıyor.", null, ip);
            }

            var cleanInvite = (inviteCode ?? "").Trim().ToUpperInvariant();
            if (!string.IsNullOrWhiteSpace(cleanInvite) && InviteCodes.TryGetValue(cleanInvite, out var inv))
            {
                if (!inv.isActive || inv.usedCount >= inv.maxUses)
                {
                    return BuildAuthResult(false, "Davet kodu geçersiz veya kullanım limitine ulaştı.", null, ip);
                }
                inv.usedCount += 1;
                SaveInvitesToDiskLocked();
            }

            var salt = GenerateSalt();
            var newAcc = new UserAccountRecord
            {
                username = cleanUser,
                email = cleanEmail,
                passwordSalt = salt,
                passwordHash = HashWithSalt(cleanPass, salt),
                securityQuestion = string.IsNullOrWhiteSpace(securityQuestion) ? "Varsayılan anahtar nedir?" : securityQuestion.Trim(),
                securityAnswerHash = HashWithSalt(NormalizeAnswer(string.IsNullOrWhiteSpace(securityAnswer) ? "zenoris" : securityAnswer), salt),
                inviteCodeUsed = cleanInvite,
                roleName = "Uye",
                isAdmin = false,
                registerIp = ip,
                lastIp = ip,
                createdAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm"),
                lastLoginAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm")
            };

            UserAccounts[cleanUser] = newAcc;
            SaveAccountsToDiskLocked();

            AuthenticatedConnections[Context.ConnectionId] = cleanUser;
            ConnectedUsers[Context.ConnectionId] = cleanUser;

            return BuildAuthResult(true, "Kayıt başarılı.", newAcc, ip);
        }
    }

    public Task<AuthResultPayload> Login(string username, string password) =>
        LoginAccount(username, password);

    public async Task<AuthResultPayload> LoginAccount(string username, string password)
    {
        await Task.CompletedTask;
        var ip = GetClientIp();
        ConnectionIps[Context.ConnectionId] = ip;

        if (BannedIps.ContainsKey(ip))
        {
            return BuildAuthResult(false, "Bu IP adresi sistemden yasaklandı.", null, ip);
        }

        var cleanUser = (username ?? "").Trim();
        var cleanPass = password ?? "";

        if (string.IsNullOrWhiteSpace(cleanUser) || string.IsNullOrWhiteSpace(cleanPass))
        {
            return BuildAuthResult(false, "Kullanıcı adı ve şifre zorunludur.", null, ip);
        }

        lock (AccountsLock)
        {
            if (!UserAccounts.TryGetValue(cleanUser, out var acc))
            {
                return BuildAuthResult(false, "Kullanıcı bulunamadı.", null, ip);
            }

            if (acc.isBanned)
            {
                return BuildAuthResult(false, $"Hesabınız yasaklandı. Sebep: {acc.banReason}", acc, ip);
            }

            var computedHash = HashWithSalt(cleanPass, acc.passwordSalt);
            if (!string.Equals(computedHash, acc.passwordHash, StringComparison.Ordinal))
            {
                return BuildAuthResult(false, "Şifre hatalı.", null, ip);
            }

            acc.lastIp = ip;
            acc.lastLoginAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm");
            SaveAccountsToDiskLocked();

            AuthenticatedConnections[Context.ConnectionId] = acc.username;
            ConnectedUsers[Context.ConnectionId] = acc.username;

            return BuildAuthResult(true, "Giriş başarılı.", acc, ip);
        }
    }

    public async Task<string[]> GetChannels()
    {
        await Task.CompletedTask;
        return GetOrderedChannelNames();
    }

    public async Task<List<ChatMessageItem>> GetChannelHistory(string channel)
    {
        await Task.CompletedTask;
        var slug = NormalizeChannelSlug(channel);
        if (string.IsNullOrWhiteSpace(slug)) slug = "genel";
        lock (HistoryLock)
        {
            if (ChannelHistories.TryGetValue(slug, out var list))
            {
                return list.ToList();
            }
            return new List<ChatMessageItem>();
        }
    }

    public async Task SendChannelMessage(string channel, string senderName, string message)
    {
        var slug = NormalizeChannelSlug(channel);
        if (string.IsNullOrWhiteSpace(slug)) slug = "genel";
        var cleanMsg = (message ?? "").Trim();
        if (string.IsNullOrWhiteSpace(cleanMsg)) return;

        var user = AuthenticatedConnections.TryGetValue(Context.ConnectionId, out var authUser)
            ? authUser
            : (string.IsNullOrWhiteSpace(senderName) ? "Misafir" : senderName.Trim());

        var item = new ChatMessageItem
        {
            channel = slug,
            senderName = user,
            message = cleanMsg,
            timeText = DateTime.Now.ToString("HH:mm")
        };

        lock (HistoryLock)
        {
            if (!ChannelHistories.TryGetValue(slug, out var list))
            {
                list = new List<ChatMessageItem>();
                ChannelHistories[slug] = list;
            }
            list.Add(item);
            if (list.Count > MaxHistoryPerChannel)
            {
                list.RemoveRange(0, list.Count - MaxHistoryPerChannel);
            }
            SaveHistoryToDiskLocked();
        }

        await Clients.All.SendAsync("ReceiveChannelMessage", item);
    }

    public async Task<bool> CreateChannel(string channelName)
    {
        var slug = NormalizeChannelSlug(channelName);
        if (string.IsNullOrWhiteSpace(slug)) return false;

        lock (HistoryLock)
        {
            if (!ChannelHistories.ContainsKey(slug))
            {
                ChannelHistories[slug] = new List<ChatMessageItem>();
                SaveChannelsFromHistoryLocked();
            }
        }

        await Clients.All.SendAsync("ChannelsUpdated", GetOrderedChannelNames());
        return true;
    }

    public async Task<bool> DeleteChannel(string channelName)
    {
        var slug = NormalizeChannelSlug(channelName);
        if (string.IsNullOrWhiteSpace(slug) || IsProtectedChannel(slug)) return false;

        bool removed;
        lock (HistoryLock)
        {
            removed = ChannelHistories.TryRemove(slug, out _);
            if (removed)
            {
                SaveChannelsFromHistoryLocked();
            }
        }

        if (removed)
        {
            await Clients.All.SendAsync("ChannelsUpdated", GetOrderedChannelNames());
        }
        return removed;
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        ConnectedUsers.TryRemove(Context.ConnectionId, out _);
        AuthenticatedConnections.TryRemove(Context.ConnectionId, out _);
        ConnectionIps.TryRemove(Context.ConnectionId, out _);
        AfkConnections.TryRemove(Context.ConnectionId, out _);
        SpeakingConnections.TryRemove(Context.ConnectionId, out _);
        VoiceUsers.TryRemove(Context.ConnectionId, out _);
        await base.OnDisconnectedAsync(exception);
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
        string.Equals(channelName, "genel", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(channelName, "sohbet-odası", StringComparison.OrdinalIgnoreCase);

    private static string[] GetOrderedChannelNames()
    {
        lock (HistoryLock)
        {
            var order = new List<string> { "genel", "sohbet-odası" };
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
                writeAllChannels = true,
                allowedWriteChannels = new List<string>(),
                canVoice = true,
                isDefaultMemberRole = false
            });

            RoleDefinitions.TryAdd("Uye", new RoleDefinitionRecord
            {
                name = "Uye",
                writeAllChannels = false,
                allowedWriteChannels = new List<string> { "genel", "sohbet-odası" },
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

    private static void LoadAccountsFromDisk()
    {
        lock (AccountsLock)
        {
            try
            {
                if (File.Exists(UsersFilePath))
                {
                    var list = JsonSerializer.Deserialize<List<UserAccountRecord>>(File.ReadAllText(UsersFilePath));
                    if (list is not null)
                    {
                        foreach (var acc in list)
                        {
                            if (!string.IsNullOrWhiteSpace(acc.username))
                            {
                                if (string.IsNullOrWhiteSpace(acc.roleName))
                                {
                                    acc.roleName = acc.isAdmin ? "Admin" : "Uye";
                                }
                                UserAccounts[acc.username.Trim()] = acc;
                                if (acc.isBanned && !string.IsNullOrWhiteSpace(acc.lastIp) && acc.lastIp != "local")
                                {
                                    BannedIps[acc.lastIp] = string.IsNullOrWhiteSpace(acc.banReason) ? "Yasaklandı" : acc.banReason;
                                }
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
                    isAdmin = true,
                    registerIp = "local",
                    lastIp = "local",
                    createdAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm"),
                    lastLoginAt = "-"
                };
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
                InviteCodes["ZENORIS"] = new InviteCodeRecord
                {
                    code = "ZENORIS",
                    createdBy = "admin",
                    maxUses = 9999,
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
}
