using System.Windows.Forms.VisualStyles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.WinForms;

namespace Company.WinFormsBuilderApp1;

/// <summary>
///  Configures optional builder services and startup defaults before creating the main form.
/// </summary>
internal static class Program
{
    [STAThread]
    internal static void Main()
    {
        WinFormsApplicationBuilder builder = WinFormsApplication.CreateBuilder().UseHost(new HostBuilder());

#if (UseUserSettings)
        builder.Services.AddWinFormsUserSettingsService();
#endif
#if (UseExceptionService)
        builder.Services.AddWinFormsExceptionService();
#endif
#if (UseLogging)
        builder.Logging.UseWinFormsLogging();
#endif

        builder.UseStartupForm<Form1>()
            .UseHighDpiMode(HighDpiMode.SystemAware)
            .UseColorMode(SystemColorMode.System)
            .UseTextRendering(false)
            .UseLegacyVisualStyles()
            .UseFormRevealMode(FormRevealMode.Deferred)
            .UseVisualStylesMode(VisualStylesMode.Net11)
            .UseDefaultFont(SystemFonts.DefaultFont)
            .UseUnhandledExceptionMode(UnhandledExceptionMode.CatchException)
            .UseVisualStyleState(VisualStyleState.ClientAndNonClientAreasEnabled);

        using WinFormsApplication app = builder.Build();
        app.Run();
    }

}
