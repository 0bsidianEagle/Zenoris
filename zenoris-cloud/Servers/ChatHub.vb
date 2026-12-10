using Microsoft.AspNetCore.SignalR;
using Microsoft.Data.Sqlite;
using System.Collections.Concurrent;
using System.Text.Json;

namespace ZenorisServer;

public record RegisteredMemberDto(
    string Username,
    string RoleName,
    string Bio,
    string AvatarUrl,
    bool IsAdmin
);

public class ChatHub : Hub
{
    private const string DbConnectionString = "Data Source=zenoris.db";
    private static readonly ConcurrentDictionary<string, HashSet<string>> OnlineUsers = new(StringComparer.OrdinalIgnoreCase);
    private static Func<IEnumerable<RegisteredMemberDto>>? _memberProvider;

    public static void ConfigureMemberProvider(Func<IEnumerable<RegisteredMemberDto>> provider)
    {
        _memberProvider = provider;
    }

    public static void EnsureDatabaseSchema()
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
            CREATE INDEX IF NOT EXISTS IX_Messages_RoomId_Id ON Messages (RoomId, Id);
        ";
        cmd.ExecuteNonQuery();
    }

    public async Task RegisterPresence(string username)
    {
        if (string.IsNullOrWhiteSpace(username)) return;
        string cleanName = username.Trim();
        Context.Items["username"] = cleanName;

        OnlineUsers.AddOrUpdate(cleanName,
            _ => new HashSet<string> { Context.ConnectionId },
            (_, set) =>
            {
                lock (set)
                {
                    set.Add(Context.ConnectionId);
                }
                return set;
            });

        await BroadcastMemberList();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        if (Context.Items.TryGetValue("username", out var uObj) && uObj is string username)
        {
            if (OnlineUsers.TryGetValue(username, out var set))
            {
                lock (set)
                {
                    set.Remove(Context.ConnectionId);
                    if (set.Count == 0)
                    {
                        OnlineUsers.TryRemove(username, out _);
                    }
                }
            }
            await BroadcastMemberList();
        }

        await base.OnDisconnectedAsync(exception);
    }

    public async Task BroadcastMemberList()
    {
        var rawMembers = _memberProvider?.Invoke() ?? Enumerable.Empty<RegisteredMemberDto>();
        var knownMap = new Dictionary<string, RegisteredMemberDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var m in rawMembers)
        {
            if (!string.IsNullOrWhiteSpace(m.Username))
            {
                knownMap[m.Username.Trim()] = m;
            }
        }

        foreach (var onlineName in OnlineUsers.Keys)
        {
            if (!knownMap.ContainsKey(onlineName))
            {
                knownMap[onlineName] = new RegisteredMemberDto(onlineName, "Üye", "", "", false);
            }
        }

        var members = knownMap.Values
            .Select(u => new
            {
                username = u.Username,
                roleName = string.IsNullOrWhiteSpace(u.RoleName) ? "Üye" : u.RoleName,
                bio = u.Bio ?? "",
                avatarUrl = u.AvatarUrl ?? "",
                isAdmin = u.IsAdmin,
                isOnline = OnlineUsers.ContainsKey(u.Username)
            })
            .OrderByDescending(x => x.isOnline)
            .ThenByDescending(x => x.isAdmin)
            .ThenBy(x => x.username)
            .ToList();

        await Clients.All.SendAsync("UpdateMemberList", members);
    }

    public async Task JoinRoom(string roomId)
    {
        if (string.IsNullOrWhiteSpace(roomId)) return;
        string cleanRoom = roomId.Trim();
        await Groups.AddToGroupAsync(Context.ConnectionId, cleanRoom);
        var history = LoadRoomHistory(cleanRoom, 50);
        await Clients.Caller.SendAsync("LoadRoomHistory", cleanRoom, history);
    }

    public static string GetDmRoomId(string userA, string userB)
    {
        var pair = new[] { userA.Trim().ToLowerInvariant(), userB.Trim().ToLowerInvariant() };
        Array.Sort(pair, StringComparer.Ordinal);
        return $"dm_{pair[0]}_{pair[1]}";
    }

    public async Task OpenDirectMessage(string targetUsername)
    {
        var sender = Context.Items["username"]?.ToString();
        if (string.IsNullOrWhiteSpace(sender) || string.IsNullOrWhiteSpace(targetUsername)) return;

        string cleanTarget = targetUsername.Trim();
        string dmRoom = GetDmRoomId(sender, cleanTarget);
        await Groups.AddToGroupAsync(Context.ConnectionId, dmRoom);

        var history = LoadRoomHistory(dmRoom, 50);
        await Clients.Caller.SendAsync("DmOpened", new
        {
            roomId = dmRoom,
            targetUser = cleanTarget,
            history
        });
    }

    public async Task SendMessage(string roomId, string content, long? replyToId = null, string? replyPreview = null)
    {
        var sender = Context.Items["username"]?.ToString();
        if (string.IsNullOrWhiteSpace(sender) || string.IsNullOrWhiteSpace(roomId) || string.IsNullOrWhiteSpace(content))
            return;

        string cleanRoom = roomId.Trim();
        string cleanContent = content.Trim();
        string? cleanPreview = string.IsNullOrWhiteSpace(replyPreview) ? null : replyPreview.Trim();
        string createdAt = DateTime.Now.ToString("HH:mm");

        long msgId = SaveMessageToDb(cleanRoom, sender, cleanContent, replyToId, cleanPreview, createdAt);

        var payload = new
        {
            id = msgId,
            roomId = cleanRoom,
            sender,
            content = cleanContent,
            replyToId,
            replyPreview = cleanPreview,
            reactions = new Dictionary<string, List<string>>(),
            createdAt
        };

        await Clients.Group(cleanRoom).SendAsync("ReceiveMessage", payload);

        if (cleanRoom.StartsWith("dm_", StringComparison.OrdinalIgnoreCase))
        {
            var parts = cleanRoom[3..].Split('_', 2);
            var receiver = parts.FirstOrDefault(p => !p.Equals(sender, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(receiver) && OnlineUsers.TryGetValue(receiver, out var connIds))
            {
                List<string> targets;
                lock (connIds) { targets = connIds.ToList(); }
                await Clients.Clients(targets).SendAsync("NewDmNotification", new
                {
                    from = sender,
                    roomId = cleanRoom,
                    preview = cleanContent
                });
            }
        }
    }

    public async Task ToggleReaction(string roomId, long messageId, string emoji)
    {
        var username = Context.Items["username"]?.ToString();
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(roomId) || string.IsNullOrWhiteSpace(emoji))
            return;

        var updatedReactions = ToggleReactionInDb(messageId, emoji.Trim(), username);
        await Clients.Group(roomId.Trim()).SendAsync("ReactionUpdated", new
        {
            roomId = roomId.Trim(),
            messageId,
            reactions = updatedReactions
        });
    }

    public async Task SendTyping(string roomId)
    {
        var username = Context.Items["username"]?.ToString();
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(roomId)) return;
        await Clients.OthersInGroup(roomId.Trim()).SendAsync("UserTyping", new
        {
            roomId = roomId.Trim(),
            username
        });
    }

    public async Task NotifyScreenShareState(string voiceRoomId, bool isSharing)
    {
        var username = Context.Items["username"]?.ToString();
        if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(voiceRoomId)) return;
        await Clients.OthersInGroup(voiceRoomId.Trim()).SendAsync("PeerScreenShareChanged", new
        {
            username,
            isSharing
        });
    }

    private static long SaveMessageToDb(string roomId, string sender, string content, long? replyToId, string? replyPreview, string createdAt)
    {
        EnsureDatabaseSchema();
        using var db = new SqliteConnection(DbConnectionString);
        db.Open();

        using var cmd = db.CreateCommand();
        cmd.CommandText = @"
            INSERT INTO Messages (RoomId, Sender, Content, ReplyToId, ReplyPreview, ReactionsJson, CreatedAt)
            VALUES ($r, $s, $c, $rid, $rp, '{}', $t);
            SELECT last_insert_rowid();";
        cmd.Parameters.AddWithValue("$r", roomId);
        cmd.Parameters.AddWithValue("$s", sender);
        cmd.Parameters.AddWithValue("$c", content);
        cmd.Parameters.AddWithValue("$rid", (object?)replyToId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rp", (object?)replyPreview ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$t", createdAt);

        return (long)(cmd.ExecuteScalar() ?? 0L);
    }

    private static Dictionary<string, List<string>> ToggleReactionInDb(long messageId, string emoji, string username)
    {
        EnsureDatabaseSchema();
        using var db = new SqliteConnection(DbConnectionString);
        db.Open();

        using var sel = db.CreateCommand();
        sel.CommandText = "SELECT ReactionsJson FROM Messages WHERE Id = $id";
        sel.Parameters.AddWithValue("$id", messageId);
        var json = sel.ExecuteScalar()?.ToString() ?? "{}";

        var dict = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(json)
                   ?? new Dictionary<string, List<string>>();

        if (!dict.TryGetValue(emoji, out var users))
        {
            users = new List<string>();
            dict[emoji] = users;
        }

        if (users.Contains(username))
            users.Remove(username);
        else
            users.Add(username);

        if (users.Count == 0)
            dict.Remove(emoji);

        using var upd = db.CreateCommand();
        upd.CommandText = "UPDATE Messages SET ReactionsJson = $j WHERE Id = $id";
        upd.Parameters.AddWithValue("$j", JsonSerializer.Serialize(dict));
        upd.Parameters.AddWithValue("$id", messageId);
        upd.ExecuteNonQuery();

        return dict;
    }

    private static List<object> LoadRoomHistory(string roomId, int limit)
    {
        EnsureDatabaseSchema();
        var list = new List<object>();

        using var db = new SqliteConnection(DbConnectionString);
        db.Open();

        using var cmd = db.CreateCommand();
        cmd.CommandText = @"
            SELECT Id, RoomId, Sender, Content, ReplyToId, ReplyPreview, ReactionsJson, CreatedAt
            FROM Messages
            WHERE RoomId = $r
            ORDER BY Id DESC
            LIMIT $lim";
        cmd.Parameters.AddWithValue("$r", roomId);
        cmd.Parameters.AddWithValue("$lim", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var reactionsJson = reader.IsDBNull(6) ? "{}" : reader.GetString(6);
            var reactions = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(reactionsJson)
                            ?? new Dictionary<string, List<string>>();

            list.Add(new
            {
                id = reader.GetInt64(0),
                roomId = reader.GetString(1),
                sender = reader.GetString(2),
                content = reader.GetString(3),
                replyToId = reader.IsDBNull(4) ? (long?)null : reader.GetInt64(4),
                replyPreview = reader.IsDBNull(5) ? null : reader.GetString(5),
                reactions,
                createdAt = reader.GetString(7)
            });
        }

        list.Reverse();
        return list;
    }
}
