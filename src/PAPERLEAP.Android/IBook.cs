using Android.Graphics;

namespace Paperleap.Mobile;

// Local render calls are serialized off the UI thread. The caller owns the returned bitmap.
internal interface IBook : IDisposable
{
    int Count { get; }
    Task<Bitmap> RenderAsync(int index, int width, int height, CancellationToken token);
}
