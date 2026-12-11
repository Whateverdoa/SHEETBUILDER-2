namespace ConsoleApp1_vdp_sheetbuilder.Services
{
    public static class UploadPaths
    {
        /// <summary>
        /// Path for a new upload: {guid}_{name}.pdf inside <paramref name="uploadsDir"/>. The client's
        /// file name is untrusted (e.g. "../../x.pdf"), so only its bare file name is kept. The
        /// "_{name}" suffix is what the download endpoint matches on, so it must stay.
        /// </summary>
        public static string ForUpload(string uploadsDir, string clientFileName)
        {
            var name = Path.GetFileName(clientFileName ?? string.Empty);
            if (string.IsNullOrWhiteSpace(name) || name == "." || name == "..")
            {
                name = "upload.pdf";
            }

            var root = Path.GetFullPath(uploadsDir) + Path.DirectorySeparatorChar;
            var path = Path.GetFullPath(Path.Combine(root, $"{Guid.NewGuid()}_{name}"));
            if (!path.StartsWith(root, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Upload file name resolves outside the uploads directory.");
            }
            return path;
        }
    }
}
