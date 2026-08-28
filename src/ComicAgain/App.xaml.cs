using System.Windows;
using ComicAgain.Rendering.Pdfium;

namespace ComicAgain;

public partial class App : Application
{
    protected override void OnExit(ExitEventArgs e)
    {
        PdfiumRuntime.Shutdown();
        base.OnExit(e);
    }
}
