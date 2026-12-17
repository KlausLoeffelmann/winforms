Imports System.Drawing
Imports System.Windows.Forms

''' <summary>
'''  Defines the native shell without creating a host or WebView.
''' </summary>
<Global.Microsoft.VisualBasic.CompilerServices.DesignerGenerated>
Partial Public Class HybridForm
    Inherits Form

    Private Sub InitializeComponent()
        contentHost = New Panel()
        SuspendLayout()
        contentHost.Dock = DockStyle.Fill
        contentHost.Name = "contentHost"
        Controls.Add(contentHost)
        AutoScaleMode = AutoScaleMode.Font
        ClientSize = New Size(960, 600)
        Name = "HybridForm"
        Text = "VB Hybrid scaffold (disabled)"
        ResumeLayout(False)
    End Sub

    Private WithEvents contentHost As Panel
End Class
