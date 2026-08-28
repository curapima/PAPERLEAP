using PDFiumCore;

namespace ComicAgain.Rendering.Pdfium;

public static class PdfiumRuntime
{
    private static readonly object Sync = new();
    private static bool _initialized;

    public static void EnsureInitialized()
    {
        lock (Sync)
        {
            if (_initialized)
            {
                return;
            }

            fpdfview.FPDF_InitLibrary();
            _initialized = true;
        }
    }

    public static void Shutdown()
    {
        lock (Sync)
        {
            if (!_initialized)
            {
                return;
            }

            fpdfview.FPDF_DestroyLibrary();
            _initialized = false;
        }
    }
}
