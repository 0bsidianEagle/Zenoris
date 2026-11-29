Imports System.IO
Imports System.Net.Http
Imports System.Net.Http.Headers
Imports System.Text
Imports System.Text.Json

Public Module UserGistBackup
    Private ReadOnly Http As New HttpClient()
    Private Const UsersFileName As String = "zenoris-users.json"

    ' 1) Sunucu açılırken, kullanıcı dosyası diske/RAM'e yüklenmeden HEMEN ÖNCE çağır
    Public Async Function RestoreUsersFromGistAsync() As Task
        Dim token = Environment.GetEnvironmentVariable("GITHUB_TOKEN")
        Dim gistId = Environment.GetEnvironmentVariable("GIST_ID")
        If String.IsNullOrWhiteSpace(token) OrElse String.IsNullOrWhiteSpace(gistId) Then Return

        Using req As New HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/gists/{gistId}")
            req.Headers.Authorization = New AuthenticationHeaderValue("Bearer", token)
            req.Headers.UserAgent.ParseAdd("ZenorisServer")

            Dim res = Await Http.SendAsync(req)
            If Not res.IsSuccessStatusCode Then Return

            Dim jsonText = Await res.Content.ReadAsStringAsync()
            Using doc = JsonDocument.Parse(jsonText)
                Dim filesProp As JsonElement
                If Not doc.RootElement.TryGetProperty("files", filesProp) Then Return

                Dim userFileObj As JsonElement
                Dim contentProp As JsonElement
                If filesProp.TryGetProperty(UsersFileName, userFileObj) AndAlso userFileObj.TryGetProperty("content", contentProp) Then
                    Dim content = contentProp.GetString()
                    If Not String.IsNullOrWhiteSpace(content) Then
                        Dim targetPath = Path.Combine(AppContext.BaseDirectory, UsersFileName)
                        File.WriteAllText(targetPath, content, Encoding.UTF8)
                    End If
                End If
            End Using
        End Using
    End Function

    ' 2) Yeni üye kaydı olduğunda zenoris-users.json kaydedildikten HEMEN SONRA çağır
    Public Async Function BackupUsersToGistAsync() As Task
        Dim token = Environment.GetEnvironmentVariable("GITHUB_TOKEN")
        Dim gistId = Environment.GetEnvironmentVariable("GIST_ID")
        If String.IsNullOrWhiteSpace(token) OrElse String.IsNullOrWhiteSpace(gistId) Then Return

        Dim filePath = Path.Combine(AppContext.BaseDirectory, UsersFileName)
        If Not File.Exists(filePath) Then Return

        Dim content = File.ReadAllText(filePath, Encoding.UTF8)
        If String.IsNullOrWhiteSpace(content) Then Return

        Dim payload = New With {
            .files = New Dictionary(Of String, Object) From {
                {UsersFileName, New With {.content = content}}
            }
        }

        Dim body = JsonSerializer.Serialize(payload)
        Using req As New HttpRequestMessage(New HttpMethod("PATCH"), $"https://api.github.com/gists/{gistId}")
            req.Headers.Authorization = New AuthenticationHeaderValue("Bearer", token)
            req.Headers.UserAgent.ParseAdd("ZenorisServer")
            req.Content = New StringContent(body, Encoding.UTF8, "application/json")
            Await Http.SendAsync(req)
        End Using
    End Function
End Module
