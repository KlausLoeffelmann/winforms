Imports System
Imports System.Collections.Generic
Imports System.Diagnostics
Imports System.Windows.Forms
Imports Microsoft.Extensions.Configuration
Imports Microsoft.Extensions.DependencyInjection
Imports Microsoft.Extensions.Hosting
Imports Microsoft.Extensions.Logging
Imports Microsoft.Extensions.Options
Imports Microsoft.Extensions.WinForms

''' <summary>
'''  Stages one host for the VB shell and C# Razor UI without enabling Hybrid activation.
''' </summary>
Friend Module Program
    <STAThread>
    Friend Function Main(args As String()) As Integer
        Try
            Using app As WinFormsApplication = CreateApplication(args)
                Application.SetHighDpiMode(HighDpiMode.SystemAware)
                Application.EnableVisualStyles()
                Application.SetCompatibleTextRenderingDefault(False)
                app.Run()
            End Using

            Return 0
        Catch ex As Exception When Not (TypeOf ex Is OutOfMemoryException OrElse
                                        TypeOf ex Is StackOverflowException OrElse
                                        TypeOf ex Is AccessViolationException)
            Trace.TraceError(ex.ToString())
            MessageBox.Show(ex.Message, "Hybrid scaffold unavailable", MessageBoxButtons.OK, MessageBoxIcon.Error)
            Return 1
        End Try
    End Function

    Friend Function CreateApplication(args As String()) As WinFormsApplication
        EnsureHybridLifecycleReady()
        Dim app As WinFormsApplication = Nothing
        app = WinFormsApplication.CreateBuilder().
            UseHost(CreateHostBuilder(args)).
            UseApplicationContext(
                Function()
                    Dim services As IServiceProvider = app.Host.Services
                    Dim options = services.GetRequiredService(Of IOptions(Of ApplicationOptions))()
                    Dim logger = services.GetRequiredService(Of ILogger(Of HybridForm))()
                    Return New ApplicationContext(HybridForm.CreateRuntime(services, options.Value, logger))
                End Function).
            Build()

        Return app
    End Function

    Friend Sub EnsureHybridLifecycleReady()
        Throw New NotSupportedException(
            "This source-only Hybrid scaffold is disabled pending approval and integration of public WinForms " &
            "initialization and shutdown registration and an awaitable BlazorWebView cleanup contract.")
    End Sub

    Private Function CreateHostBuilder(args As String()) As IHostBuilder
        Return New HostBuilder().
            ConfigureHostConfiguration(
                Sub(configuration) configuration.AddInMemoryCollection(
                    New Dictionary(Of String, String) From {{"hostBuilder:reloadConfigOnChange", "false"}})).
            ConfigureWinFormsConfiguration(args).
            UseDefaultServiceProvider(
                Sub(options)
                    options.ValidateScopes = True
                    options.ValidateOnBuild = True
                End Sub).
            ConfigureLogging(
                Sub(context, logging) logging.AddConfiguration(context.Configuration.GetSection("Logging")).AddDebug()).
            ConfigureServices(
                Sub(context, services)
                    services.AddOptions(Of ApplicationOptions)().
                        Bind(context.Configuration.GetSection("Application")).
                        Validate(Function(options) Not String.IsNullOrWhiteSpace(options.Title), "Application:Title must not be empty.").
                        ValidateOnStart()
                    services.AddWindowsFormsBlazorWebView()
                End Sub)
    End Function
End Module
