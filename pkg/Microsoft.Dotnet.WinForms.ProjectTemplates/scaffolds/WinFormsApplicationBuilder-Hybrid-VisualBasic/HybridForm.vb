Imports System
Imports System.IO
Imports System.Windows.Forms
Imports Company.WinFormsHybridVbApp1.Razor
Imports Microsoft.AspNetCore.Components.WebView
Imports Microsoft.AspNetCore.Components.WebView.WindowsForms
Imports Microsoft.Extensions.Logging

''' <summary>
'''  Keeps native Designer construction separate from the proposed WebView integration.
''' </summary>
Public Partial Class HybridForm
    Public Sub New()
        InitializeComponent()
    End Sub

    Friend Shared Function CreateRuntime(
        services As IServiceProvider, options As ApplicationOptions, logger As ILogger(Of HybridForm)) As HybridForm
        Program.EnsureHybridLifecycleReady()
        Return New HybridForm(services, options, logger)
    End Function

    Private Sub New(services As IServiceProvider, options As ApplicationOptions, logger As ILogger(Of HybridForm))
        Me.New()
        Text = options.Title
        Dim webView As New BlazorWebView With {
            .Dock = DockStyle.Fill,
            .HostPage = Path.Combine("wwwroot", "index.html"),
            .Services = services
        }
        webView.RootComponents.Add(Of App)("#app")
        webView.UrlLoading =
            Sub(sender, e)
                Dim address As Uri = e.Url
                If address.IsAbsoluteUri AndAlso address.Scheme = Uri.UriSchemeHttps AndAlso
                    address.Host = "0.0.0.0" AndAlso address.IsDefaultPort AndAlso address.UserInfo.Length = 0 Then
                    Return
                End If

                e.UrlLoadingStrategy = UrlLoadingStrategy.CancelLoad
                logger.LogWarning("Navigation outside the application origin was blocked.")
            End Sub
        contentHost.Controls.Add(webView)
    End Sub
End Class
