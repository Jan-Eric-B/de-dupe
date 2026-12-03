using DeDupe.Constants;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Media.Imaging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Processing;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;

namespace DeDupe.Services.Processing
{
    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Windows Imaging (WIC) is tried first because it is a cheaper decoder, but it only covers the formats the OS has
    /// a codec for. ImageSharp acts as the fallback, so anything the app can analyse can also be displayed.
    /// </para>
    /// </remarks>
    public sealed partial class ThumbnailService(ILogger<ThumbnailService> logger) : IThumbnailService
    {
        /// <summary>
        /// Around 64 MB of decoded pixels (about 130 cards at 320px detail size).
        /// </summary>
        private const long MemoryBudgetBytes = 64L * 1024 * 1024;

        private const long DiskBudgetBytes = 256L * 1024 * 1024;

        private const int MaxConcurrentDecodes = 8;

        /// <summary>
        /// Grace period before an orphaned partial write is cleaned up, so a trim cannot race an in-flight write.
        /// </summary>
        private static readonly TimeSpan PartialWriteGracePeriod = TimeSpan.FromHours(1);

        private readonly ILogger<ThumbnailService> _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        /// <summary>
        /// Caps concurrent decodes across all cards so a large result set cannot exhaust memory or starve the UI thread.
        /// </summary>
        private readonly SemaphoreSlim _decodeThrottle = new(MaxConcurrentDecodes, MaxConcurrentDecodes);

        private readonly object _cacheLock = new();
        private readonly Dictionary<string, LinkedListNode<CacheEntry>> _memoryIndex = new(StringComparer.Ordinal);

        /// <summary>
        /// Most recently used at the front, eviction candidates at the back.
        /// </summary>
        private readonly LinkedList<CacheEntry> _memoryOrder = new();

        private long _memoryBytes;

        private sealed record CacheEntry(string Key, BitmapImage Bitmap, long Bytes);

        /// <inheritdoc />
        public async Task<BitmapImage?> GetThumbnailAsync(string filePath, int decodePixelWidth, CancellationToken cancellationToken = default)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(decodePixelWidth);

            string? cacheKey = TryBuildCacheKey(filePath, decodePixelWidth);

            if (cacheKey != null && TryGetFromMemory(cacheKey, out BitmapImage? cached))
            {
                return cached;
            }

            await _decodeThrottle.WaitAsync(cancellationToken);

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Another card may have decoded the same file while this one waited for a slot.
                if (cacheKey != null && TryGetFromMemory(cacheKey, out cached))
                {
                    return cached;
                }

                if (cacheKey != null)
                {
                    BitmapImage? fromDisk = await TryLoadFromDiskCacheAsync(cacheKey, cancellationToken);

                    if (fromDisk != null)
                    {
                        StoreInMemory(cacheKey, fromDisk, decodePixelWidth);
                        return fromDisk;
                    }
                }

                BitmapImage? bitmap = await TryLoadViaWindowsImagingAsync(filePath, decodePixelWidth, cancellationToken);

                if (bitmap != null)
                {
                    StoreInMemory(cacheKey, bitmap, decodePixelWidth);
                    return bitmap;
                }

                cancellationToken.ThrowIfCancellationRequested();

                // ImageSharp has no decoder for these formats, so a Windows Imaging miss is final.
                if (SupportedFileExtensions.IsWindowsDecodedImageFile(Path.GetExtension(filePath)))
                {
                    LogNoFallbackDecoder(filePath);
                    return null;
                }

                (BitmapImage? decoded, byte[]? encoded) = await TryLoadViaImageSharpAsync(filePath, decodePixelWidth, cancellationToken);

                if (decoded != null)
                {
                    StoreInMemory(cacheKey, decoded, decodePixelWidth);

                    if (cacheKey != null && encoded != null)
                    {
                        WriteToDiskCache(cacheKey, encoded);
                    }
                }

                return decoded;
            }
            finally
            {
                _decodeThrottle.Release();
            }
        }

        #region Memory Cache

        /// <summary>
        /// Identity of a rendered thumbnail. Size and timestamp are part of the key, so an edited or replaced file
        /// misses the cache instead of serving a stale preview.
        /// </summary>
        private string? TryBuildCacheKey(string filePath, int decodePixelWidth)
        {
            try
            {
                FileInfo info = new(filePath);

                if (!info.Exists)
                {
                    return null;
                }

                return string.Create(CultureInfo.InvariantCulture, $"{info.FullName.ToLowerInvariant()}|{info.LastWriteTimeUtc.Ticks}|{info.Length}|{decodePixelWidth}");
            }
            catch (Exception ex)
            {
                // Unreadable path, e.g. a disconnected network share. Decode uncached rather than fail.
                LogCacheKeySkipped(filePath, ex.Message);
                return null;
            }
        }

        private bool TryGetFromMemory(string cacheKey, out BitmapImage? bitmap)
        {
            lock (_cacheLock)
            {
                if (_memoryIndex.TryGetValue(cacheKey, out LinkedListNode<CacheEntry>? node))
                {
                    _memoryOrder.Remove(node);
                    _memoryOrder.AddFirst(node);

                    bitmap = node.Value.Bitmap;
                    return true;
                }
            }

            bitmap = null;
            return false;
        }

        private void StoreInMemory(string? cacheKey, BitmapImage bitmap, int decodePixelWidth)
        {
            if (cacheKey == null)
            {
                return;
            }

            long bytes = EstimateDecodedBytes(bitmap, decodePixelWidth);

            lock (_cacheLock)
            {
                if (_memoryIndex.ContainsKey(cacheKey))
                {
                    return;
                }

                _memoryIndex[cacheKey] = _memoryOrder.AddFirst(new CacheEntry(cacheKey, bitmap, bytes));
                _memoryBytes += bytes;

                // Keep at least the entry just added, even if it alone exceeds the budget.
                while (_memoryBytes > MemoryBudgetBytes && _memoryOrder.Count > 1)
                {
                    CacheEntry evicted = _memoryOrder.Last!.Value;

                    _memoryOrder.RemoveLast();
                    _memoryIndex.Remove(evicted.Key);
                    _memoryBytes -= evicted.Bytes;
                }
            }
        }

        /// <summary>
        /// Decoded footprint at 4 bytes per pixel, sized from the requested decode width rather than from
        /// <see cref="BitmapSource.PixelWidth"/> and <see cref="BitmapSource.PixelHeight"/>.
        /// Those may report the source's natural size instead of the decoded size, which would count a 12 MP photo as
        /// about 48 MB and leave the LRU holding a single entry. Only their ratio is used, which is the same either way.
        /// </summary>
        /// <remarks>
        /// The decode width is in logical pixels (<see cref="DecodePixelType.Logical"/>), so at display scales above 100%
        /// the physical bitmap is larger by the scale factor squared. The scale is not known here, so the budget is
        /// effectively counted in logical pixels and real memory use can exceed it by that factor.
        /// </remarks>
        private static long EstimateDecodedBytes(BitmapImage bitmap, int decodePixelWidth)
        {
            // Read here, on the UI thread, as the bitmap has thread affinity.
            int sourceWidth = bitmap.PixelWidth;
            int sourceHeight = bitmap.PixelHeight;

            long decodedHeight = sourceWidth > 0 && sourceHeight > 0
                ? Math.Max(1L, (long)Math.Round((double)decodePixelWidth * sourceHeight / sourceWidth))
                : decodePixelWidth;

            return Math.Max(1L, decodePixelWidth * decodedHeight * 4);
        }

        #endregion Memory Cache

        #region Disk Cache

        private static string GetDiskCachePath(string cacheKey)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(cacheKey));

            return Path.Combine(TempFolders.ThumbnailCachePath, $"{Convert.ToHexString(hash)}.png");
        }

        private async Task<BitmapImage?> TryLoadFromDiskCacheAsync(string cacheKey, CancellationToken cancellationToken)
        {
            try
            {
                string cachePath = GetDiskCachePath(cacheKey);

                if (!File.Exists(cachePath))
                {
                    return null;
                }

                byte[] encoded = await File.ReadAllBytesAsync(cachePath, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();

                return await CreateBitmapFromBytesAsync(encoded);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // A corrupt or locked entry is not fatal - fall through and decode the original again.
                LogDiskCacheReadFailed(cacheKey, ex);
                return null;
            }
        }

        private void WriteToDiskCache(string cacheKey, byte[] encoded)
        {
            // Fire and forget: the caller already has its bitmap and must not wait on cache upkeep.
            _ = Task.Run(async () =>
            {
                string stagingPath = string.Empty;

                try
                {
                    Directory.CreateDirectory(TempFolders.ThumbnailCachePath);

                    string cachePath = GetDiskCachePath(cacheKey);

                    // Stage then move, so an interrupted write cannot leave a truncated entry to be read back later.
                    stagingPath = $"{cachePath}.{Guid.NewGuid():N}.tmp";

                    await File.WriteAllBytesAsync(stagingPath, encoded);
                    File.Move(stagingPath, cachePath, overwrite: true);
                }
                catch (Exception ex)
                {
                    LogDiskCacheWriteFailed(cacheKey, ex);

                    try
                    {
                        if (stagingPath.Length > 0 && File.Exists(stagingPath))
                        {
                            File.Delete(stagingPath);
                        }
                    }
                    catch
                    {
                        // Left for the next trim to collect.
                    }
                }
            });
        }

        /// <inheritdoc />
        public async Task TrimDiskCacheAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Run(() =>
                {
                    if (!Directory.Exists(TempFolders.ThumbnailCachePath))
                    {
                        return;
                    }

                    DirectoryInfo cacheFolder = new(TempFolders.ThumbnailCachePath);

                    RemoveOrphanedPartialWrites(cacheFolder, cancellationToken);

                    // Entries are written once and never updated, so newest-first is a meaningful ordering here.
                    List<FileInfo> entries = [.. cacheFolder.EnumerateFiles("*.png").OrderByDescending(entry => entry.LastWriteTimeUtc)];

                    long runningTotal = 0;
                    int removedCount = 0;
                    long reclaimedBytes = 0;

                    foreach (FileInfo entry in entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        long length = entry.Length;
                        runningTotal += length;

                        if (runningTotal <= DiskBudgetBytes)
                        {
                            continue;
                        }

                        try
                        {
                            entry.Delete();
                            removedCount++;
                            reclaimedBytes += length;
                        }
                        catch
                        {
                            // Another instance may hold the file - it will be reconsidered next startup.
                        }
                    }

                    if (removedCount > 0)
                    {
                        LogDiskCacheTrimmed(removedCount, reclaimedBytes / 1024d / 1024d);
                    }
                }, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogDiskCacheTrimFailed(ex);
            }
        }

        private static void RemoveOrphanedPartialWrites(DirectoryInfo cacheFolder, CancellationToken cancellationToken)
        {
            DateTime cutoff = DateTime.UtcNow - PartialWriteGracePeriod;

            foreach (FileInfo staged in cacheFolder.EnumerateFiles("*.tmp"))
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    if (staged.LastWriteTimeUtc < cutoff)
                    {
                        staged.Delete();
                    }
                }
                catch
                {
                    // Best effort.
                }
            }
        }

        #endregion Disk Cache

        #region Windows Imaging

        private async Task<BitmapImage?> TryLoadViaWindowsImagingAsync(string filePath, int decodePixelWidth, CancellationToken cancellationToken)
        {
            try
            {
                StorageFile file = await StorageFile.GetFileFromPathAsync(filePath);

                cancellationToken.ThrowIfCancellationRequested();

                using IRandomAccessStreamWithContentType stream = await file.OpenReadAsync();

                cancellationToken.ThrowIfCancellationRequested();

                BitmapImage bitmap = new()
                {
                    DecodePixelWidth = decodePixelWidth,
                    DecodePixelType = DecodePixelType.Logical
                };

                await bitmap.SetSourceAsync(stream);

                // A missing codec can complete without producing pixels, so treat an empty bitmap as a miss.
                if (bitmap.PixelWidth == 0)
                {
                    LogWindowsImagingMiss(filePath, "decoder produced no pixels");
                    return null;
                }

                return bitmap;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Expected whenever the OS has no codec for the format - ImageSharp gets the next attempt.
                LogWindowsImagingMiss(filePath, ex.Message);
                return null;
            }
        }

        #endregion Windows Imaging

        #region ImageSharp

        private async Task<(BitmapImage? Bitmap, byte[]? Encoded)> TryLoadViaImageSharpAsync(string filePath, int decodePixelWidth, CancellationToken cancellationToken)
        {
            try
            {
                byte[] encoded = await Task.Run(() => RenderThumbnailAsync(filePath, decodePixelWidth, cancellationToken), cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();

                BitmapImage bitmap = await CreateBitmapFromBytesAsync(encoded);

                LogImageSharpFallbackUsed(filePath);

                return (bitmap, encoded);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                LogThumbnailDecodeFailed(filePath, ex);
                return (null, null);
            }
        }

        /// <summary>
        /// Decode and downscale off UI thread, then hand back PNG bytes.
        /// </summary>
        private static async Task<byte[]> RenderThumbnailAsync(string filePath, int targetWidth, CancellationToken cancellationToken)
        {
            Size? targetSize = null;

            // Header-only probe, so decoder can scale down while decoding:
            try
            {
                ImageInfo info = await Image.IdentifyAsync(filePath, cancellationToken);

                if (info.Width > targetWidth && info.Height > 0)
                {
                    int targetHeight = Math.Max(1, (int)Math.Ceiling(info.Height * ((double)targetWidth / info.Width)));
                    targetSize = new Size(targetWidth, targetHeight);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                // Decode at full size.
            }

            DecoderOptions options = new()
            {
                // Animated GIFs and multi-page TIFFs would otherwise pull every frame into memory.
                MaxFrames = 1,
                TargetSize = targetSize
            };

            using Image image = await Image.LoadAsync(options, filePath, cancellationToken);

            image.Mutate(x => x.AutoOrient());

            using MemoryStream buffer = new();
            await image.SaveAsPngAsync(buffer, new PngEncoder { CompressionLevel = PngCompressionLevel.BestSpeed }, cancellationToken);

            return buffer.ToArray();
        }

        #endregion ImageSharp

        #region Bitmap Construction

        private static async Task<BitmapImage> CreateBitmapFromBytesAsync(byte[] encoded)
        {
            using InMemoryRandomAccessStream stream = new();

            Stream writeStream = stream.AsStreamForWrite();
            await writeStream.WriteAsync(encoded);
            await writeStream.FlushAsync();
            stream.Seek(0);

            BitmapImage bitmap = new();
            await bitmap.SetSourceAsync(stream);

            return bitmap;
        }

        #endregion Bitmap Construction

        #region Logging

        [LoggerMessage(Level = LogLevel.Debug, Message = "Windows Imaging could not decode {FilePath} ({Reason})")]
        private partial void LogWindowsImagingMiss(string filePath, string reason);

        [LoggerMessage(Level = LogLevel.Debug, Message = "No thumbnail for {FilePath}, its format has no decoder besides Windows Imaging")]
        private partial void LogNoFallbackDecoder(string filePath);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Thumbnail for {FilePath} decoded via ImageSharp fallback")]
        private partial void LogImageSharpFallbackUsed(string filePath);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Thumbnail decode failed for {FilePath}, no decoder could read the file")]
        private partial void LogThumbnailDecodeFailed(string filePath, Exception ex);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Thumbnail caching skipped for {FilePath} ({Reason})")]
        private partial void LogCacheKeySkipped(string filePath, string reason);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Thumbnail disk cache read failed for key {CacheKey}")]
        private partial void LogDiskCacheReadFailed(string cacheKey, Exception ex);

        [LoggerMessage(Level = LogLevel.Debug, Message = "Thumbnail disk cache write failed for key {CacheKey}")]
        private partial void LogDiskCacheWriteFailed(string cacheKey, Exception ex);

        [LoggerMessage(Level = LogLevel.Information, Message = "Thumbnail disk cache trimmed, removed {RemovedCount} entries ({ReclaimedMegabytes:F1} MB)")]
        private partial void LogDiskCacheTrimmed(int removedCount, double reclaimedMegabytes);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Thumbnail disk cache trim failed")]
        private partial void LogDiskCacheTrimFailed(Exception ex);

        #endregion Logging
    }
}
