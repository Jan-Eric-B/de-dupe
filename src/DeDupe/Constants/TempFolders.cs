using System.IO;

namespace DeDupe.Constants
{
    public static class TempFolders
    {
        /// <summary>
        /// Folder holding hard links/copies created for the batch image viewer.
        /// </summary>
        public static readonly string BatchViewPath = Path.Combine(Path.GetTempPath(), AppInformation.AppName, "BatchView");

        /// <summary>
        /// Folder holding rendered thumbnails.
        /// </summary>
        public static readonly string ThumbnailCachePath = Path.Combine(Path.GetTempPath(), AppInformation.AppName, "Thumbnails");
    }
}
