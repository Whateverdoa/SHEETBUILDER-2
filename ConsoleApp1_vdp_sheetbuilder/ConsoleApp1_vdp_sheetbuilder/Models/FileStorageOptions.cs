namespace ConsoleApp1_vdp_sheetbuilder.Models
{
    public class FileStorageOptions
    {
        /// <summary>
        /// Directory where uploads and processed files are stored, relative to the content root (or absolute).
        /// It must not be inside wwwroot: job files are only handed out through the API, which applies the
        /// verification download lock. Default: "Data/files"
        /// </summary>
        public string StorageDirectory { get; set; } = DefaultDirectory;

        public const string DefaultDirectory = "Data/files";

        /// <summary>
        /// Whether to automatically delete files after download
        /// Default: false
        /// </summary>
        public bool AutoDeleteAfterDownload { get; set; } = false;

        /// <summary>
        /// Maximum age in days before files are eligible for cleanup
        /// Default: 7 days
        /// </summary>
        public int MaxStorageAgeDays { get; set; } = 7;

        /// <summary>
        /// Full storage path: &lt;ContentRoot&gt;/StorageDirectory (an absolute StorageDirectory is used as is).
        /// </summary>
        /// <param name="contentRootPath">Content root path from IWebHostEnvironment</param>
        public string GetStoragePath(string contentRootPath)
        {
            return Path.GetFullPath(Path.Combine(contentRootPath, StorageDirectory));
        }
    }
}
