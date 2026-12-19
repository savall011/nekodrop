// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Runtime.InteropServices;

namespace NekoDrop;

static class ReceiveFileClassifier
{
    static readonly Dictionary<string, string> Types = BuildTypes();

    static Dictionary<string, string> BuildTypes()
    {
        var types = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string folder, string extensions)
        {
            foreach (var ext in extensions.Split(' ')) types["." + ext] = folder;
        }
        Add("Programs", "exe msi msix apk apks xapk hap ipa tipa dmg pkg deb");
        Add("Compressed", "zip rar 7z tar gz bz2 xz tgz iso");
        Add("Documents", "txt pdf doc docx xls xlsx ppt pptx md rtf csv tsv html htm epub wps et dps pages numbers odt ods odp vcf ics notesairdropdocument");
        Add("Music", "mp3 flac wav aac m4a opus wma amr ogg");
        Add("Video", "mp4 mov mkv avi webm m4v flv wmv mpeg mpg 3gp");
        Add("Pictures", "jpg jpeg png gif bmp webp heic heif avif tiff tif dng svg ico");
        return types;
    }

    static string Category(string path) =>
        Types.GetValueOrDefault(Path.GetExtension(path), "Others");

    // Compare actual Windows paths, including redirected libraries, not display names.
    internal static HashSet<string> SpecialFolders()
    {
        var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in Enum.GetValues<Environment.SpecialFolder>())
        {
            var path = Environment.GetFolderPath(id, Environment.SpecialFolderOption.DoNotVerify);
            if (Path.IsPathFullyQualified(path)) folders.Add(Path.TrimEndingDirectorySeparator(path));
        }
        // Downloads has no Environment.SpecialFolder entry.
        var downloads = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        int hr = SHGetKnownFolderPath(in downloads, 0x4000, IntPtr.Zero, out var ptr);
        try
        {
            if (hr >= 0 && Marshal.PtrToStringUni(ptr) is { Length: > 0 } path)
                folders.Add(Path.TrimEndingDirectorySeparator(path));
        }
        finally { Marshal.FreeCoTaskMem(ptr); }
        return folders;
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    static extern int SHGetKnownFolderPath(in Guid id, uint flags, IntPtr token, out IntPtr path);

    // Stable filesystem names, independent of changes to UI translations.
    static readonly Dictionary<string, string[]> Names = new()
    {
        ["en"] = ["Programs", "Compressed", "Documents", "Music", "Video", "Pictures", "Others"],
        ["zh"] = ["程序", "压缩包", "文档", "音乐", "视频", "图片", "其他"],
        ["zh-Hant"] = ["程式", "壓縮檔", "文件", "音樂", "影片", "圖片", "其他"],
        ["ja"] = ["プログラム", "圧縮ファイル", "ドキュメント", "音楽", "動画", "画像", "その他"],
        ["ko"] = ["프로그램", "압축 파일", "문서", "음악", "동영상", "사진", "기타"],
        ["fr"] = ["Programmes", "Archives", "Documents", "Musique", "Vidéos", "Images", "Autres"],
        ["es"] = ["Programas", "Comprimidos", "Documentos", "Música", "Vídeos", "Imágenes", "Otros"],
        ["ru"] = ["Программы", "Архивы", "Документы", "Музыка", "Видео", "Изображения", "Прочее"],
        ["uk"] = ["Програми", "Архіви", "Документи", "Музика", "Відео", "Зображення", "Інше"]
    };

    internal static string CategoryFolder(string root, string category, IReadOnlySet<string> reserved, string language = "en")
    {
        const FileAttributes skip = FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden;
        var index = Array.IndexOf(Names["en"], category);
        category = Names.GetValueOrDefault(language ?? "en", Names["en"])[index];
        for (int n = 0; n < 10000; n++)
        {
            var path = Path.Combine(root, n == 0 ? category : $"{category} ({n})");
            if (reserved.Contains(path) || File.Exists(path)) continue;
            try
            {
                var dir = Directory.CreateDirectory(path);
                if ((dir.Attributes & skip) == 0) return path;
            }
            catch (IOException) when (File.Exists(path)) { } // A file won the creation race.
        }
        throw new IOException("No available category directory.");
    }

    static readonly object MoveGate = new();

    static string NumberedName(string path, string suffix)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        var ext = Path.GetExtension(path);
        int limit = 255 - suffix.Length - ext.Length;
        if (stem.Length > limit)
        {
            if (limit <= 0) throw new IOException("No room for a numbered filename.");
            if (char.IsHighSurrogate(stem[limit - 1])) limit--;
            stem = stem[..limit];
        }
        return stem + suffix + ext;
    }

    // One history item may include a converted JPG, the original HEIC and a Live Photo movie.
    // Keep the paths accurate even if another process prevents a rollback.
    public static void Organize(string folder, string original, List<string> paths, bool live,
        IReadOnlySet<string>? reserved = null, string language = "en")
    {
        // Concurrent stored events can choose the same numbered destination.
        lock (MoveGate) MoveGroup(folder, original, paths, live, reserved, language);
    }

    static void MoveGroup(string folder, string original, List<string> paths, bool live,
        IReadOnlySet<string>? reserved, string language)
    {
        var before = paths.ToArray();
        int moved = 0;
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (before.Length == 0 || before.Any(p =>
                !string.Equals(Path.GetDirectoryName(Path.GetFullPath(p)), root, StringComparison.OrdinalIgnoreCase)
                || !File.Exists(p) || File.GetAttributes(p).HasFlag(FileAttributes.ReparsePoint))) return;

            var target = CategoryFolder(root, live ? "Pictures" : Category(original), reserved ?? SpecialFolders(), language);

            for (int n = 0; n < 10000; n++)
            {
                var suffix = n == 0 ? "" : $" ({n})";
                var destinations = before.Select(p => Path.Combine(target, NumberedName(p, suffix))).ToArray();
                if (destinations.Any(p => File.Exists(p) || Directory.Exists(p))) continue;
                for (; moved < before.Length; moved++)
                {
                    File.Move(before[moved], destinations[moved]);
                    paths[moved] = destinations[moved];
                }
                return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            for (int i = moved - 1; i >= 0; i--)
            {
                try
                {
                    File.Move(paths[i], before[i]);
                    paths[i] = before[i];
                }
                catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
