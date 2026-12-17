Imports System
Imports System.IO
Imports System.Windows.Forms
Imports Company.WinFormsHybridVbApp1.Razor
Imports Microsoft.AspNetCore.Components
Imports Microsoft.Extensions.Logging.Abstractions

''' <summary>
'''  Verifies the mixed-language scaffold and its activation barriers without starting a browser.
''' </summary>
Friend Module HybridScaffoldSmoke
    <STAThread>
    Friend Sub Main()
        ExpectUnavailable(Sub() Program.CreateApplication(Array.Empty(Of String)()))
        ExpectUnavailable(Sub() HybridForm.CreateRuntime(Nothing, Nothing, NullLogger(Of HybridForm).Instance))

        Using form As New HybridForm()
            form.CreateControl()
            If form.Controls.Count <> 1 OrElse Not TypeOf form.Controls(0) Is Panel OrElse
                form.Controls(0).Controls.Count <> 0 Then
                Throw New InvalidOperationException("The parameterless Form must contain only an empty native panel.")
            End If
        End Using

        If Not GetType(IComponent).IsAssignableFrom(GetType(App)) OrElse
            GetType(App).Assembly Is GetType(HybridForm).Assembly Then
            Throw New InvalidOperationException("The host must reference a Razor component from the separate class library.")
        End If

        If Not File.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot", "index.html")) Then
            Throw New InvalidOperationException("The WebView host page is missing from the build output.")
        End If

        Console.WriteLine("PASS VB Hybrid activation gates, native Form, Razor reference, and host page.")
    End Sub

    Private Sub ExpectUnavailable(action As Action)
        Try
            action()
        Catch ex As NotSupportedException
            Return
        End Try

        Throw New InvalidOperationException("The gated Hybrid scaffold unexpectedly allowed runtime activation.")
    End Sub
End Module
