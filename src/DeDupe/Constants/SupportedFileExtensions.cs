using SixLabors.ImageSharp;
using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;

namespace DeDupe.Constants
{
    public static class SupportedFileExtensions
    {
        /// <summary>
        /// Formats only Windows Imaging can decode (through OS codec extensions).
        /// </summary>
        public static readonly FrozenSet<string> WindowsDecodedImageExtensions = FrozenSet.ToFrozenSet(
            (string[])[".heic", ".heif"],
            StringComparer.OrdinalIgnoreCase
        );

        public static readonly FrozenSet<string> SupportedImageExtensions = BuildImageExtensions();

        public static readonly FrozenSet<string> SupportedVideoExtensions = FrozenSet.ToFrozenSet(
            (string[])[".mp4", ".avi", ".mov", ".wmv", ".flv", ".webm", ".mkv", ".m4v"],
            StringComparer.OrdinalIgnoreCase
        );

        public static readonly FrozenSet<string> SupportedModelExtensions = FrozenSet.ToFrozenSet(
            (string[])[".onnx"],
            StringComparer.OrdinalIgnoreCase
        );

        public static readonly FrozenSet<string> AllSupportedExtensions = FrozenSet.ToFrozenSet(SupportedImageExtensions.Concat(SupportedVideoExtensions), StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// Every extension ImageSharp can decode, except non-photo formats.
        /// </summary>
        private static FrozenSet<string> BuildImageExtensions()
        {
            string[] excludedExtensions = [".ico", ".cur", ".ani"];

            IEnumerable<string> extensions = Configuration.Default.ImageFormats
                .SelectMany(format => format.FileExtensions)
                .Select(extension => $".{extension.ToLowerInvariant()}")
                .Where(extension => !excludedExtensions.Contains(extension));

            return FrozenSet.ToFrozenSet(extensions, StringComparer.OrdinalIgnoreCase);
        }

        public static IReadOnlyList<string> GetSortedImageExtensions()
        {
            return SupportedImageExtensions.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        }

        public static bool IsImageFile(string extension)
        {
            return SupportedImageExtensions.Contains(extension);
        }

        public static bool IsWindowsDecodedImageFile(string extension)
        {
            return WindowsDecodedImageExtensions.Contains(extension);
        }

        public static bool IsVideoFile(string extension)
        {
            return SupportedVideoExtensions.Contains(extension);
        }

        public static bool IsSupportedMediaFile(string extension)
        {
            return AllSupportedExtensions.Contains(extension);
        }

        public static bool IsSupportedModelFile(string extension)
        {
            return SupportedModelExtensions.Contains(extension);
        }
    }
}
