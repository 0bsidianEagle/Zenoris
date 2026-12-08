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
                          RoleDefinitions(r.name.Trim()) = r
                                    End If
                                Next
                            End If
                        End If
                    End If

                    If Not RoleDefinitions.ContainsKey("Admin") Then
                        RoleDefinitions("Admin") = New RoleDefinitionRecord With {
                            .name = "Admin",
                            .writeAllChannels = True,
                            .allowedWriteChannels = New List(Of String)(),
                            .canVoice = True,
                            .isDefaultMemberRole = False
                        }
                    End If

                    If Not RoleDefinitions.ContainsKey("Uye") Then
                        RoleDefinitions("Uye") = New RoleDefinitionRecord With {
                            .name = "Uye",
                            .writeAllChannels = False,
                            .allowedWriteChannels = New List(Of String) From {"genel", "sohbet-odası"},
                            .canVoice = False,
                            .isDefaultMemberRole = True
                        }
                    End If

                    SaveRolesToDiskLocked()
                Catch
                End Try
            End SyncLock
        End Sub

        Private Shared Sub SaveRolesToDiskLocked()
            Try
                Dim snapshot = RoleDefinitions.Values.OrderBy(Function(r) If(r.name = "Admin", 0, If(r.name = "Uye", 1, 2))).ThenBy(Function(r) r.name).ToList()
                Dim options = New JsonSerializerOptions With {.WriteIndented = True}
                File.WriteAllText(RolesFilePath, JsonSerializer.Serialize(snapshot, options))
            Catch
            End Try
        End Sub

        Private Shared Function GetRoleForAccount(acc As UserAccountRecord) As RoleDefinitionRecord
            If acc Is Nothing Then
                Return New RoleDefinitionRecord With {
                    .name = "Uye",
                    .writeAllChannels = False,
                    .allowedWriteChannels = New List(Of String) From {"genel", "sohbet-odası"},
                    .canVoice = False
                }
            End If

            SyncLock RolesLock
                Dim r As RoleDefinitionRecord = Nothing
                If Not String.IsNullOrWhiteSpace(acc.roleName) AndAlso RoleDefinitions.TryGetValue(acc.roleName.Trim(), r) AndAlso r IsNot Nothing Then
                    Return New RoleDefinitionRecord With {
                        .name = r.name,
                        .writeAllChannels = r.writeAllChannels OrElse acc.isAdmin,
                        .allowedWriteChannels = If(r.allowedWriteChannels, New List(Of String)()).ToList(),
                        .canVoice = r.canVoice OrElse acc.isAdmin,
                        .isDefaultMemberRole = r.isDefaultMemberRole
                    }
                End If
            End SyncLock

            If acc.isAdmin Then
                Return New RoleDefinitionRecord With {
                    .name = "Admin",
                    .writeAllChannels = True,
                    .allowedWriteChannels = New List(Of String)(),
                    .canVoice = True
                }
            End If

            Return New RoleDefinitionRecord With {
                .name = If(String.IsNullOrWhiteSpace(acc.roleName), "Uye", acc.roleName),
                .writeAllChannels = False,
                .allowedWriteChannels = New List(Of String) From {"genel", "sohbet-odası"},
                .canVoice = False
            }
        End Function

        Private Shared Function CanAccountWriteChannel(acc As UserAccountRecord, channelName As String) As Boolean
            If acc Is Nothing OrElse acc.muteChat Then Return False
            Dim role = GetRoleForAccount(acc)
            If role.writeAllChannels OrElse acc.isAdmin Then Return True
            Dim ch = If(channelName, "").Trim()
            If String.IsNullOrWhiteSpace(ch) Then Return False
            Return role.allowedWriteChannels IsNot Nothing AndAlso
                   role.allowedWriteChannels.Any(Function(x) String.Equals(x, ch, StringComparison.OrdinalIgnoreCase))
        End Function

        Private Shared Function CanAccountUseVoice(acc As UserAccountRecord) As Boolean
            If acc Is Nothing OrElse acc.muteVoice Then Return False
            Dim role = GetRoleForAccount(acc)
            Return acc.isAdmin OrElse role.canVoice
        End Function

        Private Shared Function BuildPermissionsPayload(acc As UserAccountRecord) As EffectivePermissionsPayload
            Dim role = GetRoleForAccount(acc)
            Return New EffectivePermissionsPayload With {
                .roleName = role.name,
                .writeAllChannels = role.writeAllChannels OrElse acc.isAdmin,
                .allowedWriteChannels = If(role.allowedWriteChannels, New List(Of String)()).ToArray(),
                .canVoice = role.canVoice OrElse acc.isAdmin,
                .isAdmin = acc.isAdmin,
                .muteChat = acc.muteChat,
                .muteVoice = acc.muteVoice,
                .restrictionNote = acc.restrictionNote
            }
        End Function

        Private Shared Sub LoadChannelsFromDisk()
            SyncLock HistoryLock
                Try
                    If Not File.Exists(ChannelsFilePath) Then Return
                    Dim raw = File.ReadAllText(ChannelsFilePath)
                    If String.IsNullOrWhiteSpace(raw) Then Return
                    Dim chList = JsonSerializer.Deserialize(Of List(Of String))(raw)
                    If chList IsNot Nothing Then
                        For Each ch In chList
                            If Not String.IsNullOrWhiteSpace(ch) AndAlso Not ChannelHistories.ContainsKey(ch.Trim()) Then
                                ChannelHistories(ch.Trim()) = New List(Of ChatMessageItem)()
                            End If
                        Next
                    End If
                Catch
                End Try
            End SyncLock
        End Sub

        Private Shared Sub SaveChannelsFromHistoryLocked()
            Try
                Dim keys = ChannelHistories.Keys.OrderBy(Function(k) k).ToList()
                Dim options = New JsonSerializerOptions With {.WriteIndented = True}
                File.WriteAllText(ChannelsFilePath, JsonSerializer.Serialize(keys, options))
            Catch
            End Try
        End Sub

        Private Shared Sub LoadInvitesFromDisk()
            SyncLock InvitesLock
                Try
                    If File.Exists(InvitesFilePath) Then
                        Dim raw = File.ReadAllText(InvitesFilePath)
                        If Not String.IsNullOrWhiteSpace(raw) Then
                            Dim list = JsonSerializer.Deserialize(Of List(Of InviteCodeRecord))(raw)
                            If list IsNot Nothing Then
                                For Each inv In list
                                    If inv IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(inv.code) Then
                                        InviteCodes(inv.code.Trim().ToUpperInvariant()) = inv
                                    End If
                                Next
                            End If
                        End If
                    End If

                    If InviteCodes.Count = 0 Then
                        InviteCodes("ZEN-VIP-2026") = New InviteCodeRecord With {
                            .code = "ZEN-VIP-2026",
                            .createdBy = "admin",
                            .maxUses = 100,
                            .usedCount = 0,
                            .createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                            .isActive = True
                        }
                        SaveInvitesToDiskLocked()
                    End If
                Catch
                End Try
            End SyncLock
        End Sub

        Private Shared Sub SaveInvitesToDiskLocked()
            Try
                Dim snapshot = InviteCodes.Values.OrderBy(Function(i) i.code).ToList()
                Dim options = New JsonSerializerOptions With {.WriteIndented = True}
                File.WriteAllText(InvitesFilePath, JsonSerializer.Serialize(snapshot, options))
            Catch
            End Try
        End Sub

        Private Shared Sub LoadAccountsFromDisk()
            SyncLock AccountsLock
                Try
                    If File.Exists(UsersFilePath) Then
                        Dim raw = File.ReadAllText(UsersFilePath)
                        If Not String.IsNullOrWhiteSpace(raw) Then
                            Dim list = JsonSerializer.Deserialize(Of List(Of UserAccountRecord))(raw)
                            If list IsNot Nothing Then
                                For Each acc In list
                                    If acc IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(acc.username) Then
                                        If String.IsNullOrWhiteSpace(acc.roleName) Then
                                            acc.roleName = If(acc.isAdmin, "Admin", "Uye")
                                        End If
                                        UserAccounts(acc.username.Trim()) = acc
                                        If acc.isBanned AndAlso Not String.IsNullOrWhiteSpace(acc.lastIp) AndAlso acc.lastIp <> "local" Then
                                            BannedIps(acc.lastIp) = If(String.IsNullOrWhiteSpace(acc.banReason), "Yasaklandı", acc.banReason)
                                        End If
                                    End If
                                Next
                            End If
                        End If
                    End If

                    If Not UserAccounts.ContainsKey("admin") Then
                        Dim salt = GenerateSalt()
                        UserAccounts("admin") = New UserAccountRecord With {
                            .username = "admin",
                            .email = "admin@zenoris.local",
                            .passwordSalt = salt,
                            .passwordHash = HashWithSalt("admin123", salt),
                            .securityQuestion = "Varsayılan sistem anahtarı nedir?",
                            .securityAnswerHash = HashWithSalt(NormalizeAnswer("zenoris"), salt),
                            .inviteCodeUsed = "SYSTEM",
                            .roleName = "Admin",
                            .isAdmin = True,
                            .isBanned = False,
                            .registerIp = "local",
                            .lastIp = "local",
                            .createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                            .lastLoginAt = "-"
                        }
                        SaveAccountsToDiskLocked()
                    End If
                Catch
                End Try
            End SyncLock
        End Sub

        Private Shared Sub SaveAccountsToDiskLocked()
            Try
                Dim snapshot = UserAccounts.Values.OrderBy(Function(u) u.username).ToList()
                Dim options = New JsonSerializerOptions With {.WriteIndented = True}
                File.WriteAllText(UsersFilePath, JsonSerializer.Serialize(snapshot, options))
            Catch
            End Try
        End Sub

        Private Shared Sub LoadHistoryFromDisk()
            SyncLock HistoryLock
                Try
                    If Not File.Exists(HistoryFilePath) Then Return
                    Dim jsonText = File.ReadAllText(HistoryFilePath)
                    If String.IsNullOrWhiteSpace(jsonText) Then Return

                    Dim loaded = JsonSerializer.Deserialize(Of Dictionary(Of String, List(Of ChatMessageItem)))(jsonText)
                    If loaded Is Nothing Then Return

                    For Each kvp In loaded
                        Dim list = If(kvp.Value, New List(Of ChatMessageItem)())
                        If list.Count > MaxHistoryPerChannel Then
                            list = list.Skip(list.Count - MaxHistoryPerChannel).ToList()
                        End If
                        ChannelHistories(kvp.Key) = list
                    Next

                    If Not ChannelHistories.ContainsKey("genel") Then
                        ChannelHistories("genel") = New List(Of ChatMessageItem)()
                    End If
                    If Not ChannelHistories.ContainsKey("sohbet-odası") Then
                        ChannelHistories("sohbet-odası") = New List(Of ChatMessageItem)()
                    End If
                Catch
                End Try
            End SyncLock
        End Sub

        Private Shared Sub SaveHistoryToDiskLocked()
            Try
                Dim snapshot = ChannelHistories.ToDictionary(
                    Function(kvp) kvp.Key,
                    Function(kvp) kvp.Value.Skip(Math.Max(0, kvp.Value.Count - MaxHistoryPerChannel)).ToList()
                )
                Dim options = New JsonSerializerOptions With {.WriteIndented = True}
                File.WriteAllText(HistoryFilePath, JsonSerializer.Serialize(snapshot, options))
                SaveChannelsFromHistoryLocked()
            Catch
            End Try
        End Sub

        Private Function GetClientIp() As String
            Try
                Dim httpCtx = Context.GetHttpContext()
                If httpCtx IsNot Nothing Then
                    Dim forwarded = httpCtx.Request.Headers("X-Forwarded-For").FirstOrDefault()
                    If Not String.IsNullOrWhiteSpace(forwarded) Then
                        Return forwarded.Split(","c)(0).Trim()
                    End If
                    Dim remoteIp = httpCtx.Connection.RemoteIpAddress
                    If remoteIp IsNot Nothing Then
                        If remoteIp.IsIPv4MappedToIPv6 Then
                            Return remoteIp.MapToIPv4().ToString()
                        End If
                        Return remoteIp.ToString()
                    End If
                End If
            Catch
            End Try
            Return "local"
        End Function

        Private Function TryGetAuthenticatedAccount(ByRef outUsername As String, ByRef outAccount As UserAccountRecord) As Boolean
            outUsername = Nothing
            outAccount = Nothing

            If Not AuthenticatedConnections.TryGetValue(Context.ConnectionId, outUsername) OrElse
               String.IsNullOrWhiteSpace(outUsername) Then
                Return False
            End If

            If Not UserAccounts.TryGetValue(outUsername, outAccount) OrElse outAccount Is Nothing Then
                Return False
            End If

            If outAccount.isBanned Then
                Return False
            End If

            Dim ip As String = Nothing
            Dim banReason As String = Nothing
            If ConnectionIps.TryGetValue(Context.ConnectionId, ip) AndAlso
               Not String.IsNullOrWhiteSpace(ip) AndAlso
               ip <> "local" AndAlso
               BannedIps.TryGetValue(ip, banReason) Then
                Return False
            End If

            Return True
        End Function

        Private Function IsCallerAdmin() As Boolean
            Dim uname As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(uname, acc) Then Return False
            Return acc.isAdmin
        End Function

        Private Function BuildAuthPayload(ok As Boolean, message As String, acc As UserAccountRecord, ip As String) As AuthResultPayload
            If Not ok OrElse acc Is Nothing Then
                Return New AuthResultPayload With {
                    .ok = False,
                    .message = message,
                    .clientIp = ip
                }
            End If
            Dim perms = BuildPermissionsPayload(acc)
            Return New AuthResultPayload With {
                .ok = True,
                .message = message,
                .username = acc.username,
                .email = acc.email,
                .securityQuestion = acc.securityQuestion,
                .roleName = perms.roleName,
                .writeAllChannels = perms.writeAllChannels,
                .allowedWriteChannels = perms.allowedWriteChannels,
                .canVoice = perms.canVoice,
                .isAdmin = acc.isAdmin,
                .muteChat = acc.muteChat,
                .muteVoice = acc.muteVoice,
                .restrictionNote = acc.restrictionNote,
                .clientIp = ip
            }
        End Function

        Private Function GetConnectionsByUserName(userName As String) As List(Of String)
            If String.IsNullOrWhiteSpace(userName) Then Return New List(Of String)()
            Return ConnectedUsers.
                Where(Function(kvp) String.Equals(kvp.Value, userName.Trim(), StringComparison.OrdinalIgnoreCase)).
                Select(Function(kvp) kvp.Key).
                ToList()
        End Function

        Private Async Function PushPermissionsToRoleAsync(roleName As String) As Task
            If String.IsNullOrWhiteSpace(roleName) Then Return
            Dim affectedUsers As List(Of UserAccountRecord)
            SyncLock AccountsLock
                affectedUsers = UserAccounts.Values.
                    Where(Function(u) Not u.isBanned AndAlso String.Equals(u.roleName, roleName.Trim(), StringComparison.OrdinalIgnoreCase)).
                    ToList()
            End SyncLock

            For Each acc In affectedUsers
                Dim perms = BuildPermissionsPayload(acc)
                Dim conns = GetConnectionsByUserName(acc.username)
                For Each connId In conns
                    If Not perms.canVoice Then
                        Dim removedVoice As String = Nothing
                        SpeakingConnections(connId) = False
                        If VoiceUsers.TryRemove(connId, removedVoice) Then
                            Await Clients.Client(connId).SendAsync("ReceiveVoiceSignal", connId, "leave-voice", "{}")
                            Await Clients.Others.SendAsync("ReceiveVoiceSignal", connId, "leave-voice", "{}")
                        End If
                    End If
                    Await Clients.Client(connId).SendAsync("AccountRestrictionsUpdated", perms)
                Next
            Next

            Await BroadcastPresenceAsync()
        End Function

        Public Overrides Async Function OnConnectedAsync() As Task
            Dim ip = GetClientIp()
            ConnectionIps(Context.ConnectionId) = ip
            AfkConnections(Context.ConnectionId) = False
            SpeakingConnections(Context.ConnectionId) = False

            Dim banReason As String = Nothing
            If Not String.IsNullOrWhiteSpace(ip) AndAlso ip <> "local" AndAlso BannedIps.TryGetValue(ip, banReason) Then
                Await Clients.Caller.SendAsync("ForceBanned", $"Bu IP adresi ({ip}) yasaklandı. Sebep: {banReason}")
                Await MyBase.OnConnectedAsync()
                Return
            End If

            Dim snapshot As Dictionary(Of String, List(Of ChatMessageItem))
            SyncLock HistoryLock
                snapshot = ChannelHistories.ToDictionary(
                    Function(kvp) kvp.Key,
                    Function(kvp) kvp.Value.ToList()
                )
            End SyncLock

            Await Clients.Caller.SendAsync("ChannelsUpdated", GetOrderedChannelNames())
            Await Clients.Caller.SendAsync("ReceiveChannelHistory", snapshot)
            Await BroadcastPresenceAsync()
            Await MyBase.OnConnectedAsync()
        End Function

        Public Async Function RequestHistory() As Task
            Dim snapshot As Dictionary(Of String, List(Of ChatMessageItem))
            SyncLock HistoryLock
                snapshot = ChannelHistories.ToDictionary(
                    Function(kvp) kvp.Key,
                    Function(kvp) kvp.Value.ToList()
                )
            End SyncLock

            Await Clients.Caller.SendAsync("ChannelsUpdated", GetOrderedChannelNames())
            Await Clients.Caller.SendAsync("ReceiveChannelHistory", snapshot)
        End Function

        Public Overrides Async Function OnDisconnectedAsync(exception As Exception) As Task
            Dim removedName As String = Nothing
            ConnectedUsers.TryRemove(Context.ConnectionId, removedName)

            Dim removedAuth As String = Nothing
            AuthenticatedConnections.TryRemove(Context.ConnectionId, removedAuth)

            Dim removedIp As String = Nothing
            ConnectionIps.TryRemove(Context.ConnectionId, removedIp)

            Dim removedAfk As Boolean
            AfkConnections.TryRemove(Context.ConnectionId, removedAfk)

            Dim removedSpeaking As Boolean
            SpeakingConnections.TryRemove(Context.ConnectionId, removedSpeaking)

            Dim removedVoiceName As String = Nothing
            Dim wasInVoice = VoiceUsers.TryRemove(Context.ConnectionId, removedVoiceName)

            If wasInVoice Then
                Await Clients.Others.SendAsync("ReceiveVoiceSignal", Context.ConnectionId, "leave-voice", "{}")
            End If

            Await BroadcastPresenceAsync()
            Await MyBase.OnDisconnectedAsync(exception)
        End Function

        Public Async Function RegisterAccount(username As String, email As String, password As String, securityQuestion As String, securityAnswer As String, inviteCode As String) As Task
            Dim ip = ConnectionIps.GetOrAdd(Context.ConnectionId, GetClientIp())
            Dim banReason As String = Nothing
            If Not String.IsNullOrWhiteSpace(ip) AndAlso ip <> "local" AndAlso BannedIps.TryGetValue(ip, banReason) Then
                Await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(False, $"IP adresiniz yasaklı ({banReason}).", Nothing, ip))
                Return
            End If

            Dim u = If(username, "").Trim()
            Dim em = If(email, "").Trim()
            Dim pw = If(password, "")
            Dim sq = If(securityQuestion, "").Trim()
            Dim sa = If(securityAnswer, "").Trim()
            Dim invCode = If(inviteCode, "").Trim().ToUpperInvariant()

            If u.Length < 3 Then
                Await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(False, "Kullanıcı adı en az 3 karakter olmalı.", Nothing, ip))
                Return
            End If
            If Not em.Contains("@") OrElse Not em.Contains(".") Then
                Await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(False, "Geçerli bir e-posta adresi girin.", Nothing, ip))
                Return
            End If
            If pw.Length < 4 Then
                Await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(False, "Şifre en az 4 karakter olmalı.", Nothing, ip))
                Return
            End If
            If sq.Length < 3 OrElse sa.Length < 2 Then
                Await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(False, "Güvenlik sorusu ve cevabı zorunludur.", Nothing, ip))
                Return
            End If
            If String.IsNullOrWhiteSpace(invCode) Then
                Await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(False, "Onay / davet kodu girilmelidir.", Nothing, ip))
                Return
            End If

            Dim authFailureMessage As String = Nothing
            Dim createdAcc As UserAccountRecord = Nothing

            SyncLock InvitesLock
                SyncLock AccountsLock
                    Dim invRec As InviteCodeRecord = Nothing
                    If Not InviteCodes.TryGetValue(invCode, invRec) OrElse invRec Is Nothing OrElse Not invRec.isActive Then
                        authFailureMessage = "Geçersiz veya pasif onay kodu."
                    ElseIf invRec.maxUses > 0 AndAlso invRec.usedCount >= invRec.maxUses Then
                        authFailureMessage = "Bu onay kodunun kullanım limiti dolmuş."
                    ElseIf UserAccounts.ContainsKey(u) Then
                        authFailureMessage = "Bu kullanıcı adı zaten kayıtlı."
                    ElseIf UserAccounts.Values.Any(Function(x) String.Equals(x.email, em, StringComparison.OrdinalIgnoreCase)) Then
                        authFailureMessage = "Bu e-posta adresi zaten kullanılıyor."
                    Else
                        invRec.usedCount += 1
                        If invRec.maxUses > 0 AndAlso invRec.usedCount >= invRec.maxUses Then
                            invRec.isActive = False
                        End If
                        SaveInvitesToDiskLocked()

                        Dim defaultRoleName = "Uye"
                        SyncLock RolesLock
                            Dim defRole = RoleDefinitions.Values.FirstOrDefault(Function(r) r.isDefaultMemberRole)
                            If defRole IsNot Nothing AndAlso Not String.IsNullOrWhiteSpace(defRole.name) Then
                                defaultRoleName = defRole.name
                            End If
                        End SyncLock

                        Dim salt = GenerateSalt()
                        createdAcc = New UserAccountRecord With {
                            .username = u,
                            .email = em,
                            .passwordSalt = salt,
                            .passwordHash = HashWithSalt(pw, salt),
                            .securityQuestion = sq,
                            .securityAnswerHash = HashWithSalt(NormalizeAnswer(sa), salt),
                            .inviteCodeUsed = invCode,
                            .roleName = defaultRoleName,
                            .isAdmin = False,
                            .isBanned = False,
                            .registerIp = ip,
                            .lastIp = ip,
                            .createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                            .lastLoginAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
                        }
                        UserAccounts(u) = createdAcc
                        SaveAccountsToDiskLocked()
                    End If
                End SyncLock
            End SyncLock

            If Not String.IsNullOrEmpty(authFailureMessage) Then
                Await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(False, authFailureMessage, Nothing, ip))
                Return
            End If

            AuthenticatedConnections(Context.ConnectionId) = createdAcc.username
            ConnectedUsers(Context.ConnectionId) = createdAcc.username

            Await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(True, "Üyelik oluşturuldu ve giriş yapıldı.", createdAcc, ip))
            Await CompleteLoginPostStepsAsync(createdAcc)
        End Function

        Public Async Function LoginAccount(username As String, password As String) As Task
            Dim ip = ConnectionIps.GetOrAdd(Context.ConnectionId, GetClientIp())
            Dim banReason As String = Nothing
            If Not String.IsNullOrWhiteSpace(ip) AndAlso ip <> "local" AndAlso BannedIps.TryGetValue(ip, banReason) Then
                Await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(False, $"IP adresiniz yasaklı ({banReason}).", Nothing, ip))
                Return
            End If

            Dim u = If(username, "").Trim()
            Dim pw = If(password, "")

            Dim loginFailureMessage As String = Nothing
            Dim acc As UserAccountRecord = Nothing

            SyncLock AccountsLock
                If Not UserAccounts.TryGetValue(u, acc) OrElse acc Is Nothing Then
                    loginFailureMessage = "Kullanıcı bulunamadı."
                ElseIf acc.isBanned Then
                    loginFailureMessage = $"Hesabınız yasaklandı. Sebep: {If(String.IsNullOrWhiteSpace(acc.banReason), "Belirtilmedi", acc.banReason)}"
                Else
                    Dim computed = HashWithSalt(pw, acc.passwordSalt)
                    If Not String.Equals(computed, acc.passwordHash, StringComparison.Ordinal) Then
                        loginFailureMessage = "Şifre hatalı."
                    Else
                        If String.IsNullOrWhiteSpace(acc.roleName) Then
                            acc.roleName = If(acc.isAdmin, "Admin", "Uye")
                        End If
                        acc.lastIp = ip
                        acc.lastLoginAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm")
                        SaveAccountsToDiskLocked()
                    End If
                End If
            End SyncLock

            If Not String.IsNullOrEmpty(loginFailureMessage) Then
                Await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(False, loginFailureMessage, Nothing, ip))
                Return
            End If

            AuthenticatedConnections(Context.ConnectionId) = acc.username
            ConnectedUsers(Context.ConnectionId) = acc.username

            Await Clients.Caller.SendAsync("AuthResult", BuildAuthPayload(True, "Giriş başarılı.", acc, ip))
            Await CompleteLoginPostStepsAsync(acc)
        End Function

        Public Async Function GetSecurityQuestionForReset(username As String) As Task
            Dim u = If(username, "").Trim()
            Dim acc As UserAccountRecord = Nothing
            If Not String.IsNullOrWhiteSpace(u) AndAlso UserAccounts.TryGetValue(u, acc) AndAlso acc IsNot Nothing Then
                Await Clients.Caller.SendAsync("SecurityQuestionResult", True, acc.username, acc.securityQuestion)
            Else
                Await Clients.Caller.SendAsync("SecurityQuestionResult", False, u, "")
            End If
        End Function

        Public Async Function ResetPasswordBySecurity(username As String, securityAnswer As String, newPassword As String) As Task
            Dim u = If(username, "").Trim()
            Dim sa = NormalizeAnswer(securityAnswer)
            Dim np = If(newPassword, "")

            If np.Length < 4 Then
                Await Clients.Caller.SendAsync("ResetPasswordResult", False, "Yeni şifre en az 4 karakter olmalı.")
                Return
            End If

            Dim resetFailureMessage As String = Nothing

            SyncLock AccountsLock
                Dim acc As UserAccountRecord = Nothing
                If Not UserAccounts.TryGetValue(u, acc) OrElse acc Is Nothing Then
                    resetFailureMessage = "Kullanıcı bulunamadı."
                Else
                    Dim ansHash = HashWithSalt(sa, acc.passwordSalt)
                    If Not String.Equals(ansHash, acc.securityAnswerHash, StringComparison.Ordinal) Then
                        resetFailureMessage = "Güvenlik sorusu cevabı hatalı."
                    Else
                        Dim newSalt = GenerateSalt()
                        acc.passwordSalt = newSalt
                        acc.passwordHash = HashWithSalt(np, newSalt)
                        acc.securityAnswerHash = HashWithSalt(sa, newSalt)
                        SaveAccountsToDiskLocked()
                    End If
                End If
            End SyncLock

            If Not String.IsNullOrEmpty(resetFailureMessage) Then
                Await Clients.Caller.SendAsync("ResetPasswordResult", False, resetFailureMessage)
                Return
            End If

            Await Clients.Caller.SendAsync("ResetPasswordResult", True, "Şifreniz güncellendi, şimdi giriş yapabilirsiniz.")
        End Function

        Private Async Function CompleteLoginPostStepsAsync(acc As UserAccountRecord) As Task
            Dim myRequests = PendingRequests.Values.
                Where(Function(r) String.Equals(r.toUser, acc.username, StringComparison.OrdinalIgnoreCase)).
                ToArray()

            If myRequests.Length > 0 Then
                Await Clients.Caller.SendAsync("SyncFriendRequests", myRequests)
            End If

            If acc.isAdmin Then
                Await SendAdminUserListToCallerAsync()
                Await SendAdminInviteListToCallerAsync()
                Await SendAdminRolesListToCallerAsync()
            End If

            Await BroadcastPresenceAsync()
        End Function

        Public Async Function AdminGetRoles() As Task
            If Not IsCallerAdmin() Then Return
            Await SendAdminRolesListToCallerAsync()
        End Function

        Private Async Function SendAdminRolesListToCallerAsync() As Task
            Dim roleList As List(Of RoleDefinitionRecord)
            SyncLock RolesLock
                roleList = RoleDefinitions.Values.
                    OrderBy(Function(r) If(r.name = "Admin", 0, If(r.name = "Uye", 1, 2))).
                    ThenBy(Function(r) r.name).
                    Select(Function(r) New RoleDefinitionRecord With {
                        .name = r.name,
                        .writeAllChannels = r.writeAllChannels,
                        .allowedWriteChannels = If(r.allowedWriteChannels, New List(Of String)()).ToList(),
                        .canVoice = r.canVoice,
                        .isDefaultMemberRole = r.isDefaultMemberRole
                    }).
                    ToList()
            End SyncLock
            Await Clients.Caller.SendAsync("AdminReceiveRoles", roleList)
        End Function

        Public Async Function AdminSaveRole(roleName As String, writeAllChannels As Boolean, allowedWriteChannels As String(), canVoice As Boolean, setAsDefaultMember As Boolean) As Task
            If Not IsCallerAdmin() Then Return
            Dim cleanName = If(roleName, "").Trim()
            If String.IsNullOrWhiteSpace(cleanName) Then Return

            Dim cleanedAllowed = If(allowedWriteChannels, Array.Empty(Of String)()).
                Where(Function(c) Not String.IsNullOrWhiteSpace(c)).
                Select(Function(c) c.Trim()).
                Distinct(StringComparer.OrdinalIgnoreCase).
                ToList()

            SyncLock RolesLock
                If setAsDefaultMember Then
                    For Each r In RoleDefinitions.Values
                        r.isDefaultMemberRole = False
                    Next
                End If

                Dim existing As RoleDefinitionRecord = Nothing
                If RoleDefinitions.TryGetValue(cleanName, existing) AndAlso existing IsNot Nothing Then
                    existing.writeAllChannels = writeAllChannels
                    existing.allowedWriteChannels = cleanedAllowed
                    existing.canVoice = canVoice
                    If setAsDefaultMember Then
                        existing.isDefaultMemberRole = True
                    End If
                Else
                    RoleDefinitions(cleanName) = New RoleDefinitionRecord With {
                        .name = cleanName,
                        .writeAllChannels = writeAllChannels,
                        .allowedWriteChannels = cleanedAllowed,
                        .canVoice = canVoice,
                        .isDefaultMemberRole = setAsDefaultMember
                    }
                End If

                If Not RoleDefinitions.Values.Any(Function(r) r.isDefaultMemberRole) AndAlso RoleDefinitions.ContainsKey("Uye") Then
                    RoleDefinitions("Uye").isDefaultMemberRole = True
                End If

                SaveRolesToDiskLocked()
            End SyncLock

            Await SendAdminRolesListToCallerAsync()
            Await PushPermissionsToRoleAsync(cleanName)
        End Function

        Public Async Function AdminDeleteRole(roleName As String) As Task
            If Not IsCallerAdmin() Then Return
            Dim cleanName = If(roleName, "").Trim()
            If String.IsNullOrWhiteSpace(cleanName) Then Return
            If String.Equals(cleanName, "Admin", StringComparison.OrdinalIgnoreCase) OrElse
               String.Equals(cleanName, "Uye", StringComparison.OrdinalIgnoreCase) Then
                Await Clients.Caller.SendAsync("ActionRestricted", "'Admin' ve 'Uye' varsayılan rolleri silinemez.")
                Return
            End If

            Dim removed As Boolean = False
            SyncLock RolesLock
                Dim ignored As RoleDefinitionRecord = Nothing
                If RoleDefinitions.TryRemove(cleanName, ignored) Then
                    If ignored IsNot Nothing AndAlso ignored.isDefaultMemberRole AndAlso RoleDefinitions.ContainsKey("Uye") Then
                        RoleDefinitions("Uye").isDefaultMemberRole = True
                    End If
                    SaveRolesToDiskLocked()
                    removed = True
                End If
            End SyncLock

            If removed Then
                SyncLock AccountsLock
                    For Each acc In UserAccounts.Values
                        If String.Equals(acc.roleName, cleanName, StringComparison.OrdinalIgnoreCase) Then
                            acc.roleName = "Uye"
                        End If
                    Next
                    SaveAccountsToDiskLocked()
                End SyncLock

                Await SendAdminRolesListToCallerAsync()
                Await SendAdminUserListToCallerAsync()
                Await PushPermissionsToRoleAsync("Uye")
            End If
        End Function

        Public Async Function AdminGetInvites() As Task
            If Not IsCallerAdmin() Then Return
            Await SendAdminInviteListToCallerAsync()
        End Function

        Private Async Function SendAdminInviteListToCallerAsync() As Task
            Dim invList As List(Of InviteCodeRecord)
            SyncLock InvitesLock
                invList = InviteCodes.Values.
                    OrderByDescending(Function(i) i.createdAt).
                    ThenBy(Function(i) i.code).
                    ToList()
            End SyncLock
            Await Clients.Caller.SendAsync("AdminReceiveInvites", invList)
        End Function

        Public Async Function AdminCreateInviteCode(customCode As String, maxUses As Integer) As Task
            If Not IsCallerAdmin() Then Return
            Dim actor As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(actor, acc) Then Return

            Dim codeVal = If(customCode, "").Trim().ToUpperInvariant()
            If String.IsNullOrWhiteSpace(codeVal) Then
                codeVal = "ZEN-" & Guid.NewGuid().ToString("N").Substring(0, 6).ToUpperInvariant()
            End If

            Dim createdInv As InviteCodeRecord = Nothing
            SyncLock InvitesLock
                createdInv = New InviteCodeRecord With {
                    .code = codeVal,
                    .createdBy = actor,
                    .maxUses = Math.Max(1, maxUses),
                    .usedCount = 0,
                    .createdAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm"),
                    .isActive = True
                }
                InviteCodes(codeVal) = createdInv
                SaveInvitesToDiskLocked()
            End SyncLock

            Await Clients.Caller.SendAsync("InviteCodeCreated", createdInv)
            Await SendAdminInviteListToCallerAsync()
        End Function

        Public Async Function AdminCreateGameChannels(gameName As String) As Task
            If Not IsCallerAdmin() Then Return
            Dim cleanGame = NormalizeChannelSlug(gameName)
            If String.IsNullOrWhiteSpace(cleanGame) Then Return

            Dim tradeRoom = $"{cleanGame}-alim-satim"
            Dim chatRoom = $"{cleanGame}-sohbet"

            SyncLock HistoryLock
                If Not ChannelHistories.ContainsKey(tradeRoom) Then
                    ChannelHistories(tradeRoom) = New List(Of ChatMessageItem)()
                End If
                If Not ChannelHistories.ContainsKey(chatRoom) Then
                    ChannelHistories(chatRoom) = New List(Of ChatMessageItem)()
                End If
                SaveHistoryToDiskLocked()
            End SyncLock

            Await Clients.All.SendAsync("ChannelsUpdated", GetOrderedChannelNames())
        End Function

        Public Async Function AdminRenameChannel(oldChannelName As String, newChannelName As String) As Task
            If Not IsCallerAdmin() Then Return
            Dim oldSlug = If(oldChannelName, "").Trim()
            Dim newSlug = NormalizeChannelSlug(newChannelName)

            If String.IsNullOrWhiteSpace(oldSlug) OrElse String.IsNullOrWhiteSpace(newSlug) Then Return
            If IsProtectedChannel(oldSlug) Then
                Await Clients.Caller.SendAsync("ActionRestricted", "Varsayılan 'genel' ve 'sohbet-odası' kanalları yeniden adlandırılamaz.")
                Return
            End If
            If String.Equals(oldSlug, newSlug, StringComparison.OrdinalIgnoreCase) Then Return

            Dim renamedOk As Boolean = False
            Dim snapshot As Dictionary(Of String, List(Of ChatMessageItem)) = Nothing

            SyncLock HistoryLock
                If ChannelHistories.ContainsKey(newSlug) Then
                    renamedOk = False
                Else
                    Dim existingList As List(Of ChatMessageItem) = Nothing
                    If ChannelHistories.TryRemove(oldSlug, existingList) Then
                        Dim targetList = If(existingList, New List(Of ChatMessageItem)())
                        For Each item In targetList
                            item.channel = newSlug
                        Next
                        ChannelHistories(newSlug) = targetList
                        SaveHistoryToDiskLocked()
                        renamedOk = True
                        snapshot = ChannelHistories.ToDictionary(
                            Function(kvp) kvp.Key,
                            Function(kvp) kvp.Value.ToList()
                        )
                    End If
                End If
            End SyncLock

            If Not renamedOk Then
                Await Clients.Caller.SendAsync("ActionRestricted", "Oda adı değiştirilemedi (hedef isim zaten mevcut veya oda bulunamadı).")
                Return
            End If

            SyncLock RolesLock
                For Each r In RoleDefinitions.Values
                    If r.allowedWriteChannels IsNot Nothing Then
                        For i = 0 To r.allowedWriteChannels.Count - 1
                            If String.Equals(r.allowedWriteChannels(i), oldSlug, StringComparison.OrdinalIgnoreCase) Then
                                r.allowedWriteChannels(i) = newSlug
                            End If
                        Next
                    End If
                Next
                SaveRolesToDiskLocked()
            End SyncLock

            Await Clients.All.SendAsync("ChannelsUpdated", GetOrderedChannelNames())
            Await Clients.All.SendAsync("ReceiveChannelHistory", snapshot)
        End Function

        Public Async Function AdminDeleteChannel(channelName As String) As Task
            If Not IsCallerAdmin() Then Return
            Dim targetSlug = If(channelName, "").Trim()
            If String.IsNullOrWhiteSpace(targetSlug) Then Return

            If IsProtectedChannel(targetSlug) Then
                Await Clients.Caller.SendAsync("ActionRestricted", "Varsayılan 'genel' ve 'sohbet-odası' kanalları silinemez.")
                Return
            End If

            Dim removed As Boolean = False
            SyncLock HistoryLock
                Dim ignored As List(Of ChatMessageItem) = Nothing
                If ChannelHistories.TryRemove(targetSlug, ignored) Then
                    SaveHistoryToDiskLocked()
                    removed = True
                End If
            End SyncLock

            If removed Then
                SyncLock RolesLock
                    For Each r In RoleDefinitions.Values
                        If r.allowedWriteChannels IsNot Nothing Then
                            r.allowedWriteChannels.RemoveAll(Function(c) String.Equals(c, targetSlug, StringComparison.OrdinalIgnoreCase))
                        End If
                    Next
                    SaveRolesToDiskLocked()
                End SyncLock

                Await Clients.All.SendAsync("ChannelsUpdated", GetOrderedChannelNames())
            End If
        End Function

        Public Async Function AdminClearChannelHistory(channelName As String) As Task
            If Not IsCallerAdmin() Then Return
            Dim targetSlug = If(channelName, "").Trim()
            If String.IsNullOrWhiteSpace(targetSlug) Then Return

            Dim cleared As Boolean = False
            Dim snapshot As Dictionary(Of String, List(Of ChatMessageItem)) = Nothing

            SyncLock HistoryLock
                If ChannelHistories.ContainsKey(targetSlug) Then
                    ChannelHistories(targetSlug) = New List(Of ChatMessageItem)()
                    SaveHistoryToDiskLocked()
                    cleared = True
                    snapshot = ChannelHistories.ToDictionary(
                        Function(kvp) kvp.Key,
                        Function(kvp) kvp.Value.ToList()
                    )
                End If
            End SyncLock

            If cleared Then
                Await Clients.All.SendAsync("ReceiveChannelHistory", snapshot)
            End If
        End Function

        Public Async Function AdminGetUsers() As Task
            If Not IsCallerAdmin() Then Return
            Await SendAdminUserListToCallerAsync()
        End Function

        Private Async Function SendAdminUserListToCallerAsync() As Task
            Dim list As List(Of AdminUserView)
            SyncLock AccountsLock
                list = UserAccounts.Values.
                    OrderBy(Function(u) u.username).
                    Select(Function(u) New AdminUserView With {
                        .username = u.username,
                        .email = u.email,
                        .securityQuestion = u.securityQuestion,
                        .inviteCodeUsed = u.inviteCodeUsed,
                        .roleName = If(String.IsNullOrWhiteSpace(u.roleName), If(u.isAdmin, "Admin", "Uye"), u.roleName),
                        .isAdmin = u.isAdmin,
                        .isBanned = u.isBanned,
                        .banReason = u.banReason,
                        .muteChat = u.muteChat,
                        .muteVoice = u.muteVoice,
                        .restrictionNote = u.restrictionNote,
                        .registerIp = u.registerIp,
                        .lastIp = u.lastIp,
                        .createdAt = u.createdAt,
                        .lastLoginAt = u.lastLoginAt
                    }).
                    ToList()
            End SyncLock

            Await Clients.Caller.SendAsync("AdminReceiveUsers", list)
        End Function

        Public Async Function AdminUpdateUser(targetUsername As String, email As String, securityQuestion As String, newSecurityAnswer As String, newPassword As String, roleName As String, isAdmin As Boolean, isBanned As Boolean, banReason As String, muteChat As Boolean, muteVoice As Boolean, restrictionNote As String, banIpAlso As Boolean) As Task
            If Not IsCallerAdmin() Then Return
            Dim target = If(targetUsername, "").Trim()
            If String.IsNullOrWhiteSpace(target) Then Return

            Dim updatedAcc As UserAccountRecord = Nothing
            SyncLock AccountsLock
                If Not UserAccounts.TryGetValue(target, updatedAcc) OrElse updatedAcc Is Nothing Then Return

                If Not String.IsNullOrWhiteSpace(email) Then updatedAcc.email = email.Trim()
                If Not String.IsNullOrWhiteSpace(securityQuestion) Then updatedAcc.securityQuestion = securityQuestion.Trim()
                If Not String.IsNullOrWhiteSpace(newSecurityAnswer) Then
                    updatedAcc.securityAnswerHash = HashWithSalt(NormalizeAnswer(newSecurityAnswer), updatedAcc.passwordSalt)
                End If
                If Not String.IsNullOrWhiteSpace(newPassword) AndAlso newPassword.Length >= 4 Then
                    Dim newSalt = GenerateSalt()
                    updatedAcc.passwordSalt = newSalt
                    updatedAcc.passwordHash = HashWithSalt(newPassword, newSalt)
                End If

                Dim chosenRole = If(roleName, "").Trim()
                If String.IsNullOrWhiteSpace(chosenRole) Then
                    chosenRole = If(isAdmin, "Admin", "Uye")
                End If
                SyncLock RolesLock
                    If Not RoleDefinitions.ContainsKey(chosenRole) Then
                        chosenRole = If(isAdmin, "Admin", "Uye")
                    End If
                End SyncLock

                updatedAcc.roleName = chosenRole
                updatedAcc.isAdmin = isAdmin
                updatedAcc.isBanned = isBanned
                updatedAcc.banReason = If(banReason, "").Trim()
                updatedAcc.muteChat = muteChat
                updatedAcc.muteVoice = muteVoice
                updatedAcc.restrictionNote = If(restrictionNote, "").Trim()

                If banIpAlso AndAlso Not String.IsNullOrWhiteSpace(updatedAcc.lastIp) AndAlso updatedAcc.lastIp <> "local" Then
                    BannedIps(updatedAcc.lastIp) = If(String.IsNullOrWhiteSpace(updatedAcc.banReason), "Admin tarafından IP yasaklandı", updatedAcc.banReason)
                End If

                SaveAccountsToDiskLocked()
            End SyncLock

            Dim targetConns = GetConnectionsByUserName(updatedAcc.username)
            If updatedAcc.isBanned Then
                For Each connId In targetConns
                    Dim removedName As String = Nothing
                    Dim removedAuth As String = Nothing
                    Dim removedVoice As String = Nothing
                    ConnectedUsers.TryRemove(connId, removedName)
                    AuthenticatedConnections.TryRemove(connId, removedAuth)
                    SpeakingConnections(connId) = False
                    If VoiceUsers.TryRemove(connId, removedVoice) Then
                        Await Clients.Client(connId).SendAsync("ReceiveVoiceSignal", connId, "leave-voice", "{}")
                        Await Clients.Others.SendAsync("ReceiveVoiceSignal", connId, "leave-voice", "{}")
                    End If
                    Await Clients.Client(connId).SendAsync("ForceBanned", $"Hesabınız yasaklandı. Sebep: {If(String.IsNullOrWhiteSpace(updatedAcc.banReason), "Belirtilmedi", updatedAcc.banReason)}")
                Next
            Else
                Dim perms = BuildPermissionsPayload(updatedAcc)
                For Each connId In targetConns
                    If Not perms.canVoice Then
                        Dim removedVoice As String = Nothing
                        SpeakingConnections(connId) = False
                        If VoiceUsers.TryRemove(connId, removedVoice) Then
                            Await Clients.Client(connId).SendAsync("ReceiveVoiceSignal", connId, "leave-voice", "{}")
                            Await Clients.Others.SendAsync("ReceiveVoiceSignal", connId, "leave-voice", "{}")
                        End If
                    End If
                    Await Clients.Client(connId).SendAsync("AccountRestrictionsUpdated", perms)
                Next
            End If

            Await SendAdminUserListToCallerAsync()
            Await BroadcastPresenceAsync()
        End Function

        Public Async Function AdminUnbanIp(ipAddress As String) As Task
            If Not IsCallerAdmin() Then Return
            Dim cleanIp = If(ipAddress, "").Trim()
            If String.IsNullOrWhiteSpace(cleanIp) Then Return
            Dim ignored As String = Nothing
            BannedIps.TryRemove(cleanIp, ignored)
            Await SendAdminUserListToCallerAsync()
        End Function

        Public Async Function RegisterUser(userName As String) As Task
            Dim authUser As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(authUser, acc) Then Return

            ConnectedUsers(Context.ConnectionId) = authUser
            If VoiceUsers.ContainsKey(Context.ConnectionId) Then
                VoiceUsers(Context.ConnectionId) = authUser
            End If
            Await BroadcastPresenceAsync()
        End Function

        Public Async Function SetAfkState(isAfk As Boolean) As Task
            Dim authUser As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(authUser, acc) Then Return

            AfkConnections(Context.ConnectionId) = isAfk
            Await BroadcastPresenceAsync()
        End Function

        Public Async Function SetSpeakingState(isSpeaking As Boolean) As Task
            Dim authUser As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(authUser, acc) Then Return

            Dim current As Boolean = False
            SpeakingConnections.TryGetValue(Context.ConnectionId, current)
            If current <> isSpeaking Then
                SpeakingConnections(Context.ConnectionId) = isSpeaking
                Await BroadcastPresenceAsync()
            End If
        End Function

        Public Async Function SendFriendRequest(fromUser As String, toUser As String) As Task
            Dim authFrom As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(authFrom, acc) Then Return

            Dim cleanTo = If(toUser, "").Trim()
            If String.IsNullOrWhiteSpace(cleanTo) OrElse
               String.Equals(authFrom, cleanTo, StringComparison.OrdinalIgnoreCase) Then
                Return
            End If

            Dim existing = PendingRequests.Values.FirstOrDefault(
                Function(r) String.Equals(r.fromUser, authFrom, StringComparison.OrdinalIgnoreCase) AndAlso
                           String.Equals(r.toUser, cleanTo, StringComparison.OrdinalIgnoreCase)
            )

            If existing IsNot Nothing Then Return

            Dim reqItem As New FriendRequestItem With {
                .requestId = Guid.NewGuid().ToString("N"),
                .fromUser = authFrom,
                .toUser = cleanTo
            }

            PendingRequests(reqItem.requestId) = reqItem

            Dim targetConnections = GetConnectionsByUserName(cleanTo)
            If targetConnections.Count > 0 Then
                Await Clients.Clients(targetConnections).SendAsync("ReceiveFriendRequest", reqItem)
            End If

            Await Clients.Caller.SendAsync("FriendRequestSent", reqItem)
        End Function

        Public Async Function RespondFriendRequest(requestId As String, accepted As Boolean) As Task
            Dim authUser As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(authUser, acc) Then Return

            Dim item As FriendRequestItem = Nothing
            If Not PendingRequests.TryRemove(requestId, item) OrElse item Is Nothing Then
                Return
            End If

            Dim senderConnections = GetConnectionsByUserName(item.fromUser)

            Dim payload = New With {
                .requestId = item.requestId,
                .fromUser = item.fromUser,
                .toUser = item.toUser,
                .accepted = accepted
            }

            Await Clients.Caller.SendAsync("FriendRequestResolved", payload)

            If senderConnections.Count > 0 Then
                Await Clients.Clients(senderConnections).SendAsync("FriendRequestResolved", payload)
            End If
        End Function

        Public Async Function RemoveFriendMutual(actorUser As String, targetUser As String) As Task
            Dim authActor As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(authActor, acc) Then Return

            Dim cleanTarget = If(targetUser, "").Trim()
            If String.IsNullOrWhiteSpace(cleanTarget) Then Return

            Dim targetConns = GetConnectionsByUserName(cleanTarget)
            If targetConns.Count > 0 Then
                Await Clients.Clients(targetConns).SendAsync("FriendRemovedByPeer", authActor)
            End If
        End Function

        Public Async Function BlockUserMutual(actorUser As String, targetUser As String) As Task
            Dim authActor As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(authActor, acc) Then Return

            Dim cleanTarget = If(targetUser, "").Trim()
            If String.IsNullOrWhiteSpace(cleanTarget) Then Return

            Dim targetConns = GetConnectionsByUserName(cleanTarget)
            If targetConns.Count > 0 Then
                Await Clients.Clients(targetConns).SendAsync("BlockedByPeer", authActor)
            End If
        End Function

        Public Async Function SetVoiceState(isInVoice As Boolean, userName As String) As Task
            Dim authUser As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(authUser, acc) Then Return

            If isInVoice AndAlso Not CanAccountUseVoice(acc) Then
                Await Clients.Caller.SendAsync("ActionRestricted", "Sesli sohbet yetkiniz bulunmuyor veya kısıtlandı.")
                Return
            End If

            ConnectedUsers(Context.ConnectionId) = authUser

            If isInVoice Then
                VoiceUsers(Context.ConnectionId) = authUser
            Else
                Dim ignored As String = Nothing
                VoiceUsers.TryRemove(Context.ConnectionId, ignored)
                SpeakingConnections(Context.ConnectionId) = False
            End If

            Await BroadcastPresenceAsync()
        End Function

        Public Async Function SendMessageToChannel(channel As String, senderName As String, message As String) As Task
            If String.IsNullOrWhiteSpace(message) Then Return
            Dim authUser As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(authUser, acc) Then Return

            If acc.muteChat Then
                Await Clients.Caller.SendAsync("ActionRestricted", "Mesaj gönderme yetkiniz kısıtlandı.")
                Return
            End If

            Dim cleanChannel = If(String.IsNullOrWhiteSpace(channel), "genel", channel.Trim())
            If Not CanAccountWriteChannel(acc, cleanChannel) Then
                Await Clients.Caller.SendAsync("ActionRestricted", $"'{cleanChannel}' odasına yazı yazma yetkiniz bulunmuyor.")
                Return
            End If

            Dim cleanSender = authUser
            Dim timeText = DateTime.Now.ToString("HH:mm")
            Dim cleanMsg = message.Trim()

            SyncLock HistoryLock
                Dim list = ChannelHistories.GetOrAdd(cleanChannel, Function(k) New List(Of ChatMessageItem)())
                list.Add(New ChatMessageItem With {
                    .channel = cleanChannel,
                    .senderName = cleanSender,
                    .message = cleanMsg,
                    .timeText = timeText
                })
                While list.Count > MaxHistoryPerChannel
                    list.RemoveAt(0)
                End While
                SaveHistoryToDiskLocked()
            End SyncLock

            Await Clients.All.SendAsync("ReceiveMessage", cleanChannel, cleanSender, cleanMsg, timeText)
        End Function

        Public Async Function SendVoiceSignal(targetConnectionId As String, signalType As String, payloadJson As String) As Task
            Dim authUser As String = Nothing
            Dim acc As UserAccountRecord = Nothing
            If Not TryGetAuthenticatedAccount(authUser, acc) Then Return
            If Not CanAccountUseVoice(acc) AndAlso Not String.Equals(signalType, "leave-voice", StringComparison.OrdinalIgnoreCase) Then Return

            If String.IsNullOrWhiteSpace(targetConnectionId) Then
                Await Clients.Others.SendAsync("ReceiveVoiceSignal", Context.ConnectionId, signalType, payloadJson)
            Else
                Await Clients.Client(targetConnectionId).SendAsync("ReceiveVoiceSignal", Context.ConnectionId, signalType, payloadJson)
            End If
        End Function

        Private Async Function BroadcastPresenceAsync() As Task
            Dim chatList = ConnectedUsers.Select(Function(kvp)
                                                     Dim isAfk As Boolean = False
                                                     Dim isSpeaking As Boolean = False
                                                     AfkConnections.TryGetValue(kvp.Key, isAfk)
                                                     SpeakingConnections.TryGetValue(kvp.Key, isSpeaking)
                                                     Return New With {
                                                         .connectionId = kvp.Key,
                                                         .name = kvp.Value,
                                                         .isAfk = isAfk,
                                                         .isSpeaking = isSpeaking
                                                     }
                                                 End Function).ToArray()

            Dim voiceList = VoiceUsers.Select(Function(kvp)
                                                  Dim isAfk As Boolean = False
                                                  Dim isSpeaking As Boolean = False
                                                  AfkConnections.TryGetValue(kvp.Key, isAfk)
                                                  SpeakingConnections.TryGetValue(kvp.Key, isSpeaking)
                                                  Return New With {
                                                      .connectionId = kvp.Key,
                                                      .name = kvp.Value,
                                                      .isAfk = isAfk,
                                                      .isSpeaking = isSpeaking
                                                  }
                                              End Function).ToArray()

            Await Clients.All.SendAsync("ReceivePresence", chatList, voiceList)
        End Function

    End Class

    Public Class Form1
        Inherits Form

        Private Const ListenUrl As String = "http://0.0.0.0:5055"
        Private Const GitHubOwner As String = "KULLANICI_ADIN"
        Private Const GitHubRepo As String = "REPO_ADIN"
        Private Const GitHubBranch As String = "main"
        Private Const GitHubAnnouncementFile As String = "ornekoyunduyuru.txt"

        Private Shared ReadOnly SharedHttpClient As New HttpClient() With {
            .Timeout = TimeSpan.FromSeconds(10)
        }

        Private _webApp As WebApplication
        Private _serverCts As CancellationTokenSource
        Private _githubTimer As System.Windows.Forms.Timer
        Private _lastAnnouncementText As String = Nothing
        Private _isShuttingDown As Boolean = False

        Public Sub New()
            Me.Text = "ZenorisBackgroundHost"
            Me.FormBorderStyle = FormBorderStyle.None
            Me.ShowInTaskbar = False
            Me.Opacity = 0.0
            Me.Size = New Drawing.Size(1, 1)
            Me.WindowState = FormWindowState.Minimized

            AddHandler Me.Load, AddressOf Form1_Load
            AddHandler Me.FormClosing, AddressOf Form1_FormClosing
        End Sub

        Protected Overrides Sub SetVisibleCore(value As Boolean)
            MyBase.SetVisibleCore(False)
        End Sub

        Private Async Sub Form1_Load(sender As Object, e As EventArgs)
            Try
                _serverCts = New CancellationTokenSource()
                Await StartBackgroundServerAsync(_serverCts.Token)

                _githubTimer = New System.Windows.Forms.Timer()
                _githubTimer.Interval = 7000
                AddHandler _githubTimer.Tick, AddressOf GitHubTimer_Tick
                _githubTimer.Start()

                Await CheckGitHubAnnouncementAsync()
            Catch
            End Try
        End Sub

        Private Async Function StartBackgroundServerAsync(ct As CancellationToken) As Task
            Dim wwwrootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
            If Not Directory.Exists(wwwrootPath) Then
                Directory.CreateDirectory(wwwrootPath)
            End If

            Dim builder = WebApplication.CreateBuilder(New WebApplicationOptions With {
                .ContentRootPath = AppContext.BaseDirectory,
                .WebRootPath = wwwrootPath
            })

            builder.Logging.ClearProviders()
            builder.WebHost.UseUrls(ListenUrl)
            builder.Services.AddSignalR()
            builder.Services.AddCors(Sub(options)
                                         options.AddDefaultPolicy(Sub(policy)
                                                                      policy.AllowAnyHeader().
                                                                             AllowAnyMethod().
                                                                             SetIsOriginAllowed(Function(origin) True).
                                                                             AllowCredentials()
                                                                  End Sub)
                                     End Sub)

            _webApp = builder.Build()
            _webApp.UseCors()
            _webApp.UseDefaultFiles()
            _webApp.UseStaticFiles()
            _webApp.MapHub(Of ChatHub)("/chathub")
            _webApp.MapGet("/health", Function() Results.Ok(New With {.status = "ok", .fallbackHtml = True}))

            Await _webApp.StartAsync(ct)
        End Function

        Private Async Sub GitHubTimer_Tick(sender As Object, e As EventArgs)
            If _isShuttingDown Then Return
            Await CheckGitHubAnnouncementAsync()
        End Sub

        Private Async Function CheckGitHubAnnouncementAsync() As Task
            If String.IsNullOrWhiteSpace(GitHubOwner) OrElse GitHubOwner = "KULLANICI_ADIN" Then Return

            Try
                Dim encodedPath = String.Join("/", GitHubAnnouncementFile.Split("/"c).Select(Function(p) Uri.EscapeDataString(p)))
                Dim rawUrl = $"https://raw.githubusercontent.com/{Uri.EscapeDataString(GitHubOwner)}/{Uri.EscapeDataString(GitHubRepo)}/{Uri.EscapeDataString(GitHubBranch)}/{encodedPath}?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}"

                Dim content = Await SharedHttpClient.GetStringAsync(rawUrl)
                If _lastAnnouncementText Is Nothing Then
                    _lastAnnouncementText = content
                    Return
                End If

                If Not String.Equals(content, _lastAnnouncementText, StringComparison.Ordinal) Then
                    _lastAnnouncementText = content
                    Dim firstToken = content.Split(New Char() {" "c, vbCr, vbLf}, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
                    Dim gameTag = If(String.IsNullOrWhiteSpace(firstToken), "genel", firstToken.Trim().ToLowerInvariant())

                    If _webApp IsNot Nothing Then
                        Dim hubContext = _webApp.Services.GetRequiredService(Of IHubContext(Of ChatHub))()
                        Await hubContext.Clients.All.SendAsync("GitHubAnnouncementUpdated", New With {
                            .game = gameTag,
                            .content = content.Trim(),
                            .reloadAfterMs = 3000
                        })
                    End If
                End If
            Catch
            End Try
        End Function

        Private Async Sub Form1_FormClosing(sender As Object, e As FormClosingEventArgs)
            _isShuttingDown = True
            If _githubTimer IsNot Nothing Then
                _githubTimer.Stop()
                _githubTimer.Dispose()
                _githubTimer = Nothing
            End If

            Try
                If _webApp IsNot Nothing Then
                    Await _webApp.StopAsync(TimeSpan.FromSeconds(3))
                    Await _webApp.DisposeAsync()
                    _webApp = Nothing
                End If
            Catch
            End Try

            If _serverCts IsNot Nothing Then
                _serverCts.Cancel()
                _serverCts.Dispose()
                _serverCts = Nothing
            End If
        End Sub

    End Class

End Namespace
