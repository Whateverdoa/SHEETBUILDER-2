using ConsoleApp1_vdp_sheetbuilder.Models;

namespace ConsoleApp1_vdp_sheetbuilder.Services
{
    /// <summary>
    /// The non-public folder that holds job files (uploads and imposed outputs). Nothing under wwwroot is used,
    /// so the only way to fetch an output is the download API, which enforces the verification lock.
    /// </summary>
    public sealed class JobFileStorage
    {
        public JobFileStorage(string root)
        {
            Root = Path.GetFullPath(root);
        }

        public string Root { get; }

        /// <summary>Builds the storage from options; refuses a folder inside the public web root.</summary>
        public static JobFileStorage Create(FileStorageOptions options, string contentRootPath, string? webRootPath)
        {
            var root = options.GetStoragePath(contentRootPath);
            if (!string.IsNullOrEmpty(webRootPath))
            {
                var web = Path.GetFullPath(webRootPath).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if ((root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).StartsWith(web, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"FileStorage:Directory resolves inside wwwroot ({root}); job files would be publicly downloadable.");
                }
            }
            return new JobFileStorage(root);
        }

        /// <summary>Path of a stored file by its bare name (any directory part is dropped).</summary>
        public string PathOf(string storedFileName) => Path.Combine(Root, Path.GetFileName(storedFileName));

        public string EnsureCreated()
        {
            Directory.CreateDirectory(Root);
            return Root;
        }
    }
}
