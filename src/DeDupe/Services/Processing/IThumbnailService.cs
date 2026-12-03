using Microsoft.UI.Xaml.Media.Imaging;
using System.Threading;
using System.Threading.Tasks;

namespace DeDupe.Services.Processing
{
    /// <summary>
    /// Decodes source files into bitmaps for display in UI, caching results.
    /// </summary>
    public interface IThumbnailService
    {
        /// <summary>
        /// Decode <paramref name="filePath"/> into a bitmap scaled to <paramref name="decodePixelWidth"/> logical
        /// pixels wide, preserving aspect ratio.
        /// </summary>
        Task<BitmapImage?> GetThumbnailAsync(string filePath, int decodePixelWidth, CancellationToken cancellationToken = default);

        /// <summary>
        /// Delete oldest entries on disk until cache fits size budget.
        /// </summary>
        Task TrimDiskCacheAsync(CancellationToken cancellationToken = default);
    }
}
