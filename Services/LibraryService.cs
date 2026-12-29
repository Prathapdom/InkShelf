using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using InkShelf.Models;

namespace InkShelf.Services;

public sealed class LibraryService
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".jpg", ".jpeg", ".png", ".webp", ".bmp" };
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly string _root = Environment.GetEnvironmentVariable("INKSHELF_DATA_DIR")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InkShelf");
    private string LibraryFile => Path.Combine(_root, "library.json");
    private string BackupFile => Path.Combine(_root, "library.backup.json");
    private string ComicsFolder => Path.Combine(_root, "Comics");
    private string CacheFolder => Path.Combine(_root, "Cache");

    private bool _keepFileAsIs;

    /// <summary>What went wrong with the last load, in words for the user; null when it was fine.</summary>
    public string? LoadProblem { get; private set; }

    public LibraryService()
    {
        Directory.CreateDirectory(ComicsFolder);
        Directory.CreateDirectory(CacheFolder);
    }

    public async Task<List<ComicBook>> LoadAsync()
    {
        LoadProblem = null;
        _keepFileAsIs = false;
        if (!File.Exists(LibraryFile)) return File.Exists(BackupFile) ? await LoadBackupAsync("The library file was missing") : [];
        try
        {
            var books = await ReadAsync(LibraryFile);
            // This copy is known to be readable, so it is what a damaged file is restored from.
            if (books.Count > 0) try { File.Copy(LibraryFile, BackupFile, true); } catch { }
            return books;
        }
        catch (JsonException)
        {
            // Keep the damaged file: the next save would replace it, and its contents may still be of use.
            try { File.Move(LibraryFile, Path.Combine(_root, $"library.damaged-{DateTime.Now:yyyyMMdd-HHmmss}.json"), true); }
            catch { _keepFileAsIs = true; }
            return await LoadBackupAsync("The library file was damaged");
        }
        catch (Exception ex)
        {
            // Locked or not readable right now, not damaged: show nothing rather than save an empty list over it.
            _keepFileAsIs = true;
            LoadProblem = $"The library file could not be opened ({ex.Message.TrimEnd('.')}). It has not been changed, and nothing will be saved until InkShelf is restarted.";
            return [];
        }
    }

    private static async Task<List<ComicBook>> ReadAsync(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var stream = File.OpenRead(path);
                return await JsonSerializer.DeserializeAsync<List<ComicBook>>(stream) ?? throw new JsonException("The file holds no list.");
            }
            catch (IOException) when (attempt < 5) { await Task.Delay(200); } // a virus scanner or backup may hold it for a moment
        }
    }

    private async Task<List<ComicBook>> LoadBackupAsync(string reason)
    {
        try
        {
            var books = await ReadAsync(BackupFile);
            LoadProblem = $"{reason}, so your shelf was restored from the last good copy. The newest comics or reading progress may be missing.";
            return books;
        }
        catch
        {
            LoadProblem = $"{reason} and there is no good copy to restore. Your comic files are still in {ComicsFolder}, so you can import them again.";
            return [];
        }
    }

    public async Task SaveAsync(IEnumerable<ComicBook> books)
    {
        if (_keepFileAsIs) return;
        await _saveGate.WaitAsync();
        try
        {
            Directory.CreateDirectory(_root);
            var temp = LibraryFile + ".tmp";
            await using (var stream = File.Create(temp))
            {
                await JsonSerializer.SerializeAsync(stream, books, new JsonSerializerOptions { WriteIndented = true });
                await Task.Run(() => stream.Flush(true)); // on the disk before it takes the old file's place, so a power cut can't leave it empty
            }
            File.Move(temp, LibraryFile, true);
        }
        finally { _saveGate.Release(); }
    }

    public async Task<ComicBook> ImportAsync(string sourcePath)
    {
        await using var hashStream = File.OpenRead(sourcePath);
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(hashStream)).ToLowerInvariant();
        var id = hash[..20];
        var managedPath = Path.Combine(ComicsFolder, id + ".cbz");
        if (!File.Exists(managedPath)) File.Copy(sourcePath, managedPath);

        using var archive = ZipFile.OpenRead(managedPath);
        var entries = GetImageEntries(archive);
        if (entries.Count == 0) throw new InvalidDataException("This CBZ does not contain any supported images.");

        var bookCache = Path.Combine(CacheFolder, id);
        Directory.CreateDirectory(bookCache);
        var coverPath = Path.Combine(bookCache, "cover" + Path.GetExtension(entries[0].Name).ToLowerInvariant());
        if (!File.Exists(coverPath))
        {
            await using var input = entries[0].Open();
            await using var output = File.Create(coverPath);
            await input.CopyToAsync(output);
        }

        var book = new ComicBook
        {
            Id = id,
            Title = CleanTitle(Path.GetFileNameWithoutExtension(sourcePath)),
            FilePath = managedPath,
            CoverPath = coverPath,
            PageCount = entries.Count
        };
        ApplyComicInfo(archive, book);
        return book;
    }

    public async Task<IReadOnlyList<string>> ExtractPagesAsync(ComicBook book)
    {
        var pagesFolder = Path.Combine(CacheFolder, book.Id, "pages");
        Directory.CreateDirectory(pagesFolder);
        using var archive = ZipFile.OpenRead(book.FilePath);
        var entries = GetImageEntries(archive);
        if (entries.Count == 0) throw new InvalidDataException("No readable pages were found.");

        long extractedBytes = 0;
        var pages = new List<string>(entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (entry.Length > 120 * 1024 * 1024) throw new InvalidDataException("A page is too large to extract safely.");
            extractedBytes += entry.Length;
            if (extractedBytes > 3L * 1024 * 1024 * 1024) throw new InvalidDataException("This comic is too large to extract safely.");
            var path = Path.Combine(pagesFolder, $"{i:D5}{Path.GetExtension(entry.Name).ToLowerInvariant()}");
            if (!File.Exists(path) || new FileInfo(path).Length != entry.Length)
            {
                await using var input = entry.Open();
                await using var output = File.Create(path);
                await input.CopyToAsync(output);
            }
            pages.Add(path);
        }
        return pages;
    }

    private static List<ZipArchiveEntry> GetImageEntries(ZipArchive archive) => archive.Entries
        .Where(e => e.Length > 0 && ImageExtensions.Contains(Path.GetExtension(e.Name)))
        .OrderBy(e => e.FullName, NaturalStringComparer.Instance)
        .ToList();

    private static string CleanTitle(string value) => value.Replace('_', ' ').Replace('.', ' ').Trim();

    private static void ApplyComicInfo(ZipArchive archive, ComicBook book)
    {
        try
        {
            var entry = archive.Entries.FirstOrDefault(e => string.Equals(e.Name, "ComicInfo.xml", StringComparison.OrdinalIgnoreCase));
            if (entry is null || entry.Length > 1024 * 1024) return;
            using var stream = entry.Open();
            var document = XDocument.Load(stream, LoadOptions.None);
            var root = document.Root;
            if (root is null) return;
            var series = root.Element("Series")?.Value.Trim();
            var title = root.Element("Title")?.Value.Trim();
            var language = root.Element("LanguageISO")?.Value.Trim();
            if (!string.IsNullOrWhiteSpace(series)) book.SeriesTitle = series;
            if (!string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(series)) book.Title = title;
            if (!string.IsNullOrWhiteSpace(language)) book.Language = language;
            if (TryPositiveInt(root.Element("Number")?.Value, out var chapter)) book.ChapterStart = book.ChapterEnd = chapter;
            if (TryPositiveInt(root.Element("Volume")?.Value, out var volume)) book.VolumeNumber = volume;
        }
        catch { }
    }

    private static bool TryPositiveInt(string? value, out int number)
    {
        number = 0;
        if (string.IsNullOrWhiteSpace(value)) return false;
        var whole = value.Split('.', 2)[0];
        return int.TryParse(whole, out number) && number > 0;
    }
}
