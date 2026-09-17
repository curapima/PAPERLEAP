using PDFiumCore;

namespace PAPERLEAP.Rendering.Pdfium;

public static class PdfiumRuntime
{
    // PDFium requires serialization across documents, not just per document.
    // See public/fpdfview.h: no PDFium API is thread-safe.
    internal static object SyncRoot { get; } = new();
    private static bool _initialized;
    private static int _activeDocuments;
    private static bool _shutdownRequested;

    public static void EnsureInitialized()
    {
        lock (SyncRoot)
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
        lock (SyncRoot)
        {
            _shutdownRequested = true;
            DestroyIfIdle();
        }
    }

    internal static void RetainDocument()
    {
        lock (SyncRoot) _activeDocuments++;
    }

    internal static void ReleaseDocument()
    {
        lock (SyncRoot)
        {
            _activeDocuments--;
            DestroyIfIdle();
        }
    }

    private static void DestroyIfIdle()
    {
        // Window shutdown can race with background library-cover work holding native handles.
        if (!_initialized || !_shutdownRequested || _activeDocuments != 0) return;
        fpdfview.FPDF_DestroyLibrary();
        _initialized = false;
        _shutdownRequested = false;
    }
}
