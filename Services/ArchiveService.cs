using System.IO.Compression;

namespace LocalDiskBrowser.Services
{
    /// <summary>Archive extraction shared by the file manager (FsController) and the deploy API (DeployController).</summary>
    public static class ArchiveService
    {
        private static readonly string[] Suffixes = { ".tar.gz", ".tgz", ".zip", ".tar", ".gz", ".rar", ".7z" };

        /// <summary>zip, tgz, tar, gz, rar, 7z, or null when the name is not a supported archive.</summary>
        public static string? KindOf(string name)
        {
            var lower = name.ToLowerInvariant();
            return lower.EndsWith(".zip") ? "zip"
                 : lower.EndsWith(".tar.gz") || lower.EndsWith(".tgz") ? "tgz"
                 : lower.EndsWith(".tar") ? "tar"
                 : lower.EndsWith(".gz") ? "gz"
                 : lower.EndsWith(".rar") ? "rar"
                 : lower.EndsWith(".7z") ? "7z" : null;
        }

        public static string StripSuffix(string fileName)
        {
            foreach (var s in Suffixes)
                if (fileName.EndsWith(s, StringComparison.OrdinalIgnoreCase)) return fileName[..^s.Length];
            return fileName;
        }

        /// <summary>Extracts into <paramref name="target"/> (must exist). .NET refuses entries that escape the target (zip-slip) and throws on existing files unless overwrite.</summary>
        public static async Task ExtractAsync(string archive, string kind, string target, bool overwrite, string baseName)
        {
            switch (kind)
            {
                case "zip":
                    ZipFile.ExtractToDirectory(archive, target, overwriteFiles: overwrite);
                    break;
                case "tar":
                    await using (var fs = File.OpenRead(archive))
                        await System.Formats.Tar.TarFile.ExtractToDirectoryAsync(fs, target, overwriteFiles: overwrite);
                    break;
                case "tgz":
                    await using (var fs = File.OpenRead(archive))
                    await using (var gz = new GZipStream(fs, CompressionMode.Decompress))
                        await System.Formats.Tar.TarFile.ExtractToDirectoryAsync(gz, target, overwriteFiles: overwrite);
                    break;
                case "rar":
                case "7z":
                    ExtractWithSharpCompress(archive, target, overwrite);
                    break;
                case "gz":
                    var outFile = Path.Combine(target, baseName);
                    await using (var fs = File.OpenRead(archive))
                    await using (var gz = new GZipStream(fs, CompressionMode.Decompress))
                    await using (var o = new FileStream(outFile, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write))
                        await gz.CopyToAsync(o);
                    break;
            }
        }

        /// <summary>Extracts .rar / .7z. Each entry path is checked to stay inside the target folder, and existing files are never overwritten unless asked.</summary>
        private static void ExtractWithSharpCompress(string archivePath, string target, bool overwrite)
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)) + Path.DirectorySeparatorChar;
            using var archive = SharpCompress.Archives.ArchiveFactory.OpenArchive(archivePath);
            if (archive.Entries.Any(e => e.IsEncrypted))
                throw new InvalidOperationException("The archive is password-protected, which is not supported.");

            foreach (var entry in archive.Entries)
            {
                if (string.IsNullOrEmpty(entry.Key)) continue;
                var dest = Path.GetFullPath(Path.Combine(root, entry.Key.Replace('/', Path.DirectorySeparatorChar)));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Archive entry escapes the target folder: {entry.Key}");

                if (entry.IsDirectory) { Directory.CreateDirectory(dest); continue; }
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                using var src = entry.OpenEntryStream();
                using var dst = new FileStream(dest, overwrite ? FileMode.Create : FileMode.CreateNew, FileAccess.Write); // CreateNew throws if it exists
                src.CopyTo(dst);
            }
        }
    }
}
