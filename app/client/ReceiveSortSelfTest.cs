// SPDX-License-Identifier: GPL-2.0-only
using System.IO;
using System.Text.Json;

namespace NekoDrop;

static class ReceiveSortSelfTest
{
    public static int Run()
    {
        var root = Directory.CreateTempSubdirectory("nekodrop-sort-").FullName;
        var failures = new List<string>();
        void Check(bool ok, string label) { if (!ok) failures.Add(label); }
        string Put(string name)
        {
            var path = Path.Combine(root, name);
            File.WriteAllText(path, name);
            return path;
        }
        try
        {
            Check(!new Settings().SortReceivedFiles, "disabled by default");
            var json = JsonSerializer.Serialize(new Settings { SortReceivedFiles = true });
            Check(JsonSerializer.Deserialize<Settings>(json)!.SortReceivedFiles, "setting round trip");
            foreach (var (name, category) in new[] {
                ("image.HEIC", "Pictures"), ("app.apk", "Programs"), ("a.zip", "Compressed"),
                ("音频.m4a", "Music"), ("clip.mov", "Video"), ("readme.txt", "Documents"),
                ("page.HTML", "Documents"), ("table.tsv", "Documents"), ("clip.ts", "Others"),
                ("file.key", "Others"), ("sound.ogg", "Music"), ("voice.amr", "Music"),
                ("app.HAP", "Programs"), ("contact.vcf", "Documents"), ("event.ics", "Documents"),
                ("letter.odt", "Documents"), ("sheet.ods", "Documents"), ("slides.odp", "Documents"),
                ("archive.arj", "Others"), ("raw", "Others") })
            {
                var source = Put(name);
                var paths = new List<string> { source };
                ReceiveFileClassifier.Organize(root, source, paths, false);
                Check(!File.Exists(source) && paths[0] == Path.Combine(root, category, name)
                    && File.ReadAllText(paths[0]) == name, name);
            }

            // Four nested field-1 messages with "note" in the body's field 2.
            var note = Path.Combine(root, "shared.notesairdropdocument");
            File.WriteAllBytes(note, [10, 12, 10, 10, 10, 8, 10, 6, 18, 4, 110, 111, 116, 101]);
            var notes = new List<string> { note };
            ReceiveFileClassifier.Organize(root, note, notes, false);
            Check(notes[0] == Path.Combine(root, "Documents", Path.GetFileName(note))
                && !File.Exists(note) && ReceivedText.TryReadBatch(notes) == "note", "read sorted Apple note");

            var reserved = ReceiveFileClassifier.SpecialFolders();
            foreach (var (code, expectedName) in new[] {
                ("zh", "图片"), ("zh-Hant", "圖片"), ("ja", "画像"), ("ko", "사진"),
                ("fr", "Images"), ("es", "Imágenes"), ("ru", "Изображения"), ("uk", "Зображення") })
            {
                var dir = Path.Combine(root, code);
                string Choose(string lang) => ReceiveFileClassifier.CategoryFolder(dir, "Pictures", reserved, lang);
                var localized = Path.Combine(dir, expectedName);
                var english = Path.Combine(dir, "Pictures");
                Check(Choose(code) == localized && Directory.Exists(localized), "create " + code);
                var existingPhoto = Path.Combine(localized, "old.jpg");
                File.WriteAllText(existingPhoto, "old");
                Check(Choose("en") == english && Directory.Exists(english), "switch to English from " + code);
                Check(Choose(code) == localized && File.ReadAllText(existingPhoto) == "old", "switch back to " + code);
            }
            var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments,
                Environment.SpecialFolderOption.DoNotVerify);
            if (documents.Length > 0) Check(reserved.Contains(Path.TrimEndingDirectorySeparator(documents)), "Windows Documents");
            var test = Directory.CreateDirectory(Path.Combine(root, "folders")).FullName;
            string Pick() => ReceiveFileClassifier.CategoryFolder(test, "Pictures", reserved);
            var primary = Path.Combine(test, "Pictures");
            var ordinary = Directory.CreateDirectory(primary);
            Check(Pick() == primary, "reuse ordinary folder");
            ordinary.MoveTo(Path.Combine(test, "renamed"));
            Check(Pick() == primary && Directory.Exists(ordinary.FullName), "recreate after rename");
            Directory.Delete(primary);
            Check(Pick() == primary && Directory.Exists(primary), "recreate after deletion");
            // Simulate a redirected system library without writing to the user's real folders.
            reserved.Add(primary);
            var blocker = Put(Path.Combine("folders", "Pictures (1)"));
            var hidden = Directory.CreateDirectory(Path.Combine(test, "Pictures (2)"));
            hidden.Attributes |= FileAttributes.Hidden;
            var system = Directory.CreateDirectory(Path.Combine(test, "Pictures (3)"));
            system.Attributes |= FileAttributes.System;
            var expected = Path.Combine(test, "Pictures (4)");
            Check(Pick() == expected && Pick() == expected, "skip protected paths and reuse numbered folder");
            var newFile = Put(Path.Combine("folders", "test.png"));
            var moved = new List<string> { newFile };
            ReceiveFileClassifier.Organize(test, newFile, moved, false, reserved);
            Check(moved[0] == Path.Combine(expected, "test.png") && File.Exists(moved[0])
                && !Directory.EnumerateFileSystemEntries(primary).Any()
                && File.ReadAllText(blocker) == Path.Combine("folders", "Pictures (1)"), "protected folder and file intact");

            var existing = Put(Path.Combine("Pictures", "live.mov"));
            var live = new List<string> { Put("live.jpg"), Put("live.heic"), Put("live.mov") };
            ReceiveFileClassifier.Organize(root, live[1], live, true);
            Check(live.All(p => Path.GetDirectoryName(p) == Path.Combine(root, "Pictures")
                && Path.GetFileNameWithoutExtension(p) == "live (1)" && File.Exists(p)), "Live Photo + converted JPG");
            Check(File.ReadAllText(existing) == Path.Combine("Pictures", "live.mov"), "no overwrite");

            var old = Put(Path.Combine("Pictures", "race.jpg"));
            var race = new[] { new List<string> { Put("race.jpg") }, new List<string> { Put("race (1).jpg") } };
            Parallel.ForEach(race, paths => ReceiveFileClassifier.Organize(root, paths[0], paths, false, reserved));
            Check(race.All(paths => Path.GetDirectoryName(paths[0]) == Path.Combine(root, "Pictures"))
                && File.ReadAllText(race[0][0]) == "race.jpg" && File.ReadAllText(race[1][0]) == "race (1).jpg"
                && File.ReadAllText(old) == Path.Combine("Pictures", "race.jpg"), "parallel numbering");

            var longName = new string('x', 246) + "📷abc.jpg";
            var original = Put(Path.Combine("Pictures", longName));
            var large = new List<string> { Put(longName) };
            ReceiveFileClassifier.Organize(root, large[0], large, false, reserved);
            Check(large[0] == Path.Combine(root, "Pictures", new string('x', 246) + " (1).jpg")
                && File.ReadAllText(large[0]) == longName && File.ReadAllText(original) == Path.Combine("Pictures", longName),
                "long filename collision preserves surrogate pair boundary");

            var locked = new List<string> { Put("busy.heic"), Put("busy.mov") };
            using (File.OpenRead(locked[1]))
                ReceiveFileClassifier.Organize(root, locked[0], locked, true);
            Check(locked.All(p => Path.GetDirectoryName(p) == root && File.Exists(p)), "rollback locked pair");
            var nested = new List<string> { existing };
            ReceiveFileClassifier.Organize(root, existing, nested, false);
            Check(nested[0] == existing && File.Exists(existing), "skip nested files");
        }
        finally { Directory.Delete(root, recursive: true); }
        foreach (var failure in failures) Console.WriteLine("receive-sort-selftest: FAILED " + failure);
        if (failures.Count == 0) Console.WriteLine("receive-sort-selftest: ok");
        return failures.Count == 0 ? 0 : 1;
    }
}
