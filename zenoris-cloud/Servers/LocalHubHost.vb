Imports System
Imports System.IO
Imports System.Runtime.InteropServices
Imports System.Threading.Tasks
Imports Microsoft.AspNetCore.Builder
Imports Microsoft.AspNetCore.Hosting
Imports Microsoft.Extensions.DependencyInjection
Imports Microsoft.Extensions.FileProviders
Imports Microsoft.Extensions.Hosting
Imports Microsoft.Extensions.Logging

Namespace Zenoris.Server

    Public Module LocalHubHost

        Private _app As WebApplication
        Private _consoleAllocated As Boolean = False

        <DllImport("kernel32.dll", SetLastError:=True)>
        Private Function AllocConsole() As Boolean
        End Function

        Public Sub EnsureConsoleWindow(Optional title As String = "Zenoris Server (:5000)")
            Try
                If Not _consoleAllocated Then
                    AllocConsole()
                    _consoleAllocated = True
                End If
                Console.Title = title
            Catch
            End Try
        End Sub

        Public Async Function StartAsync(Optional port As Integer = 5000, Optional showConsole As Boolean = True) As Task
            If _app IsNot Nothing Then Return

            If showConsole Then
                EnsureConsoleWindow($"Zenoris Server (:{port})")
            End If

            Dim wwwrootPath = FindWwwrootPath()
            Directory.CreateDirectory(wwwrootPath)

            Dim builder = WebApplication.CreateBuilder(New WebApplicationOptions With {
                .WebRootPath = wwwrootPath,
                .ContentRootPath = Path.GetDirectoryName(wwwrootPath),
                .EnvironmentName = Environments.Development
            })

            builder.Logging.ClearProviders()
            builder.Logging.AddConsole()
            builder.Logging.SetMinimumLevel(LogLevel.Information)

            builder.WebHost.UseUrls($"http://0.0.0.0:{port}")

            builder.Services.AddSignalR()
            builder.Services.AddCors(Sub(options)
                                         options.AddDefaultPolicy(Sub(policy)
                                                                      policy.AllowAnyHeader().
                                                                             AllowAnyMethod().
                                                                             SetIsOriginAllowed(Function(origin) True).
                                                                             AllowCredentials()
                                                                  End Sub)
                                     End Sub)

            _app = builder.Build()

            _app.UseCors()
            _app.UseDefaultFiles(New DefaultFilesOptions With {
                .FileProvider = New PhysicalFileProvider(wwwrootPath)
            })
            _app.UseStaticFiles(New StaticFileOptions With {
                .FileProvider = New PhysicalFileProvider(wwwrootPath)
            })

            _app.MapHub(Of ChatHub)("/chathub")

            Await _app.StartAsync()
            Console.WriteLine($"info: Now listening on: http://localhost:{port}")
            Console.WriteLine($"info: Content root path: {Path.GetDirectoryName(wwwrootPath)}")
        End Function

        Private Function FindWwwrootPath() As String
            Dim basePath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
            If Directory.Exists(basePath) Then Return basePath

            Dim devPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..\..\..\wwwroot"))
            If Directory.Exists(devPath) Then Return devPath

            Return basePath
        End Function

        Public Async Function StopAsync() As Task
            If _app Is Nothing Then Return
            Await _app.StopAsync()
            Await _app.DisposeAsync()
            _app = Nothing
        End Function

    End Module

End Namespace