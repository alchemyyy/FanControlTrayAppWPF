using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using FanControlTrayAppWPF.Visuals;

namespace FanControlTrayAppWPF.WPF;

internal static class WpfAppHost
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run()
    {
#if DEBUG
        RegenerateDebugIcon();
#endif

        App app = new();
        app.InitializeComponent();
        return app.Run();
    }

#if DEBUG
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RegenerateDebugIcon()
    {
        try
        {
            string projectRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", ".."));
            // White glyphs read correctly on Windows' default dark taskbar / Alt-Tab surfaces.
            AppIconGenerator.Generate(
                Path.Combine(projectRoot, "app.ico"), System.Windows.Media.Colors.White);
        }
        catch
        {
            // Dev-only tool; never block app startup on failure.
        }
    }
#endif
}
