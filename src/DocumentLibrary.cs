using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace OfflineAnswer;

internal sealed record LibraryStatus(int IndexedFiles, int PassageCount, int FailedFiles, bool Indexing);

internal sealed class DocumentLibrary
{
    private const int ChunkTargetLength = 360;
    private const int ChunkOverlap = 60;
    private const double Bm25K1 = 1.2;
    private const double Bm25B = 0.75;
    private const string OcrCacheVersion = "ppocr-v6-small-v1";
    private const long FullHashLimitBytes = 4L * 1024 * 1024;
    private const int SampleHashChunkBytes = 64 * 1024;

    private readonly string directory;
    private readonly string runtime;
    private readonly ITeacherAuthority authority;
    private readonly IOptionIndependenceOracle independence;
    private readonly Dictionary<string, Document> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FailedFile> failures = new(StringComparer.OrdinalIgnoreCase);
    private Snapshot snapshot = new([], new(), [], 0, new());
    private LibraryStatus status = new(0, 0, 0, false);

    private sealed record Document(long Size, DateTime WriteTime, Passage[] Passages, string? CachePath = null);
    private sealed record FailedFile(long Size, DateTime WriteTime, DateTime RetryAfter);
    internal sealed record Passage(string Source, string Text, bool Quiz = false, string? ContentSha256 = null);
    private sealed record Posting(int DocId, int Freq);
    private sealed record Snapshot(Passage[] Passages, Dictionary<string, Posting[]> Terms, int[] DocLengths, double AvgDocLength,
        Dictionary<string, List<(LibraryQuestions.Question Question, string Source, string? ContentSha256)>> Questions);

    internal LibraryStatus Status => Volatile.Read(ref status);

    internal DocumentLibrary(string directory, string runtime, ITeacherAuthority? authority = null, IOptionIndependenceOracle? independence = null)
    {
        this.directory = directory;
        this.runtime = runtime;
        this.authority = authority ?? DenyAllTeacherAuthority.Instance;
        this.independence = independence ?? DenyRawShuffleOracle.Instance;
    }

    internal async Task WatchAsync(CancellationToken cancellation)
    {
        try
        {
            Directory.CreateDirectory(directory);
            using var signal = new SemaphoreSlim(1, 1);
            using var watcher = new FileSystemWatcher(directory)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite | NotifyFilters.DirectoryName,
                EnableRaisingEvents = true
            };
            void Pulse(object _, FileSystemEventArgs __)
            {
                if (signal.CurrentCount == 0) signal.Release();
            }
            watcher.Created += Pulse;
            watcher.Changed += Pulse;
            watcher.Deleted += Pulse;
            watcher.Renamed += Pulse;

            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    await RefreshAsync(cancellation).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    AppLog.Failure("library_unavailable", error);
                }

                // Wait for FileSystemWatcher event or 30s safety sweep.
                await signal.WaitAsync(TimeSpan.FromSeconds(30), cancellation).ConfigureAwait(false);
                if (cancellation.IsCancellationRequested) break;
                // 1.5s debounce for multi-step Explorer copies.
                await Task.Delay(TimeSpan.FromMilliseconds(1500), cancellation).ConfigureAwait(false);
                while (signal.CurrentCount > 0) await signal.WaitAsync(0, cancellation).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            AppLog.Failure("library_create_failed", error);
        }
    }

    internal async Task RefreshAsync(CancellationToken cancellation)
    {
        var timer = System.Diagnostics.Stopwatch.StartNew();
        bool changed = false;
        Volatile.Write(ref status, Status with { Indexing = true });
        try
        {
            var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true };
            var current = new DirectoryInfo(directory).EnumerateFiles("*", options).Where(file =>
                file.Extension.ToLowerInvariant() is ".txt" or ".md" or ".docx" or ".pdf"
                && !file.Name.StartsWith('~')).ToArray();
            var names = current.Select(file => file.FullName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (string removed in files.Keys.Where(path => !names.Contains(path)).ToArray())
            {
                if (files.TryGetValue(removed, out var oldDoc))
                {
                    changed |= files.Remove(removed);
                    DeleteCacheIfUnused(oldDoc.CachePath);
                }
            }
            foreach (string removed in failures.Keys.Where(path => !names.Contains(path)).ToArray())
                failures.Remove(removed);

            foreach (FileInfo file in current.OrderBy(IsPdf))
            {
                cancellation.ThrowIfCancellationRequested();
                if (changed && IsPdf(file))
                {
                    PublishSnapshot();
                    changed = false;
                }
                long length = file.Length;
                DateTime writeTime = file.LastWriteTimeUtc;
                if (files.TryGetValue(file.FullName, out Document? found)
                    && found.Size == length && found.WriteTime == writeTime)
                    continue;
                if (failures.TryGetValue(file.FullName, out FailedFile? failure)
                    && failure.Size == length && failure.WriteTime == writeTime && failure.RetryAfter > DateTime.UtcNow)
                    continue;

                string? previousCache = null;
                if (files.TryGetValue(file.FullName, out var existing))
                {
                    previousCache = existing.CachePath;
                    changed |= files.Remove(file.FullName);
                }
                if (changed && IsPdf(file))
                {
                    PublishSnapshot();
                    changed = false;
                }
                Passage[] passages;
                string? cachePath = null;
                try
                {
                    (passages, cachePath) = await ReadPassagesAsync(file, cancellation).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException
                    or InvalidDataException or System.Xml.XmlException or System.ComponentModel.Win32Exception)
                {
                    AppLog.Failure("index_failed", error);
                    failures[file.FullName] = new(length, writeTime, DateTime.UtcNow.AddMinutes(2));
                    continue;
                }
                file.Refresh();
                if (!file.Exists || file.Length != length || file.LastWriteTimeUtc != writeTime)
                    continue;
                failures.Remove(file.FullName);
                files[file.FullName] = new(length, writeTime, passages, cachePath);
                if (!string.Equals(previousCache, cachePath, StringComparison.OrdinalIgnoreCase))
                    DeleteCacheIfUnused(previousCache);
                changed = true;
            }
            if (changed)
                PublishSnapshot();
            CleanupOrphanCache();
        }
        finally
        {
            var snap = Volatile.Read(ref snapshot);
            Volatile.Write(ref status, new(files.Count, snap.Passages.Length, failures.Count, false));
            if (changed)
                AppLog.Event("library_indexed", new { indexedFiles = files.Count, passageCount = snap.Passages.Length,
                    failedFiles = failures.Count, elapsedMs = timer.ElapsedMilliseconds });
        }
    }

    private static bool IsPdf(FileInfo file) => file.Extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase);

    private void PublishSnapshot()
    {
        Passage[] all = files.Values.SelectMany(document => document.Passages).ToArray();
        // Index all exact candidates, including duplicates beyond the BM25 top-k.
        var questions = new Dictionary<string, List<(LibraryQuestions.Question, string, string?)>>(StringComparer.Ordinal);
        foreach (var p in all.Where(p => p.Quiz))
        {
            if (LibraryQuestions.Parse(p.Text, document: true) is not { } question) continue;
            if (!questions.TryGetValue(question.Stem, out var list)) questions[question.Stem] = list = [];
            list.Add((question, p.Source, p.ContentSha256));
        }
        var docLengths = new int[all.Length];
        var postings = new Dictionary<string, List<Posting>>(StringComparer.Ordinal);
        long totalLength = 0;

        for (int id = 0; id < all.Length; id++)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string term in NetworkTextbook.Terms(all[id].Source + "\n" + all[id].Text))
            {
                counts[term] = counts.GetValueOrDefault(term) + 1;
                docLengths[id]++;
            }
            totalLength += docLengths[id];
            foreach (var (term, freq) in counts)
            {
                if (!postings.TryGetValue(term, out var list))
                    postings[term] = list = [];
                list.Add(new(id, freq));
            }
        }
        double avgLen = all.Length == 0 ? 1 : Math.Max(1.0, (double)totalLength / all.Length);
        Volatile.Write(ref snapshot, new(
            all,
            postings.ToDictionary(p => p.Key, p => p.Value.ToArray(), StringComparer.Ordinal),
            docLengths,
            avgLen, questions));
    }

    internal (string? Answer, string? Source, bool Conflict, bool TeacherAnswer, bool SameOrder, bool VerifiedIndependent) Resolve(LibraryQuestions.Question query)
    {
        if (query.MissingContext) return default;
        if (!Volatile.Read(ref snapshot).Questions.TryGetValue(query.Stem, out var matches)) return default;
        string[] options = query.Contents;
        string? answer = null, source = null;
        bool teacher = false;
        bool matchedSameOrder = false;
        bool matchedVerifiedIndependent = false;
        foreach (var (candidate, origin, contentSha256) in matches)
        {
            if (candidate.MissingContext || candidate.Options.Length != query.Options.Length) continue;
            bool sameOrder;
            bool certified = false;
            if (candidate.Options.Length > 0)
            {
                sameOrder = query.OrderedContents.SequenceEqual(candidate.OrderedContents);
                certified = query.PositionDependence != LibraryQuestions.OptionPositionDependence.Dependent
                    && candidate.PositionDependence != LibraryQuestions.OptionPositionDependence.Dependent
                    && options.SequenceEqual(candidate.Contents)
                    && independence.IsCertifiedIndependent(query, candidate, origin);
                if (!sameOrder && !certified) continue;
            }
            else
            {
                sameOrder = true;
            }
            if (answer != null && !LibraryQuestions.SameAnswer(answer, candidate.Answer!))
                return (null, null, true, false, false, false);
            matchedSameOrder |= sameOrder;
            matchedVerifiedIndependent |= certified;
            if (teacher) continue;
            teacher = candidate.TeacherLabel
                && !string.IsNullOrEmpty(contentSha256)
                && authority.IsAuthorized(directory, origin, contentSha256);
            if (answer == null || teacher) (answer, source) = (candidate.Answer, origin);
        }
        return (answer, source, false, teacher, answer != null && matchedSameOrder, answer != null && matchedVerifiedIndependent);
    }

    internal (string Answer, string Source)? TeacherAnswer(string text)
    {
        // Never bypass visual verification or option remapping. Only called for selected text.
        if (Status is not { IndexedFiles: > 0, Indexing: false, FailedFiles: 0 } ||
            LibraryQuestions.SplitQuery(text) is not [var part] ||
            LibraryQuestions.Parse(part, document: false) is not { Options.Length: 0 } query) return null;
        var match = Resolve(query);
        return match is { TeacherAnswer: true, Answer: { } answer, Source: { } source } ? (answer, source) : null;
    }

    internal Passage? Find(string question) => FindTop(question, 1).FirstOrDefault();

    internal Passage[] FindTop(string question, int limit = 2)
    {
        Snapshot index = Volatile.Read(ref snapshot);
        if (index.Passages.Length == 0 || limit <= 0) return [];

        var scores = new Dictionary<int, double>();
        var hits = new Dictionary<int, int>();
        int n = index.Passages.Length;

        foreach (string term in NetworkTextbook.Terms(question).Distinct())
        {
            if (!index.Terms.TryGetValue(term, out Posting[]? docs)) continue;
            double idf = Math.Log(1.0 + (n - docs.Length + 0.5) / (docs.Length + 0.5));
            foreach (var posting in docs)
            {
                double tf = posting.Freq;
                double dl = index.DocLengths[posting.DocId];
                double norm = tf * (Bm25K1 + 1.0) / (tf + Bm25K1 * (1.0 - Bm25B + Bm25B * dl / index.AvgDocLength));
                scores[posting.DocId] = scores.GetValueOrDefault(posting.DocId) + idf * norm;
                hits[posting.DocId] = hits.GetValueOrDefault(posting.DocId) + 1;
            }
        }

        return scores
            .Where(pair => hits[pair.Key] >= 3 && pair.Value >= 2.0)
            .OrderByDescending(pair => pair.Value)
            .Take(limit)
            .Select(pair => index.Passages[pair.Key])
            .ToArray();
    }

    private async Task<(Passage[] Passages, string? CachePath)> ReadPassagesAsync(FileInfo file, CancellationToken cancellation)
    {
        if (IsPdf(file))
        {
            if (file.Length == 266774788 && file.Name.Contains("谢希仁", StringComparison.Ordinal)
                && file.Name.Contains("第8版", StringComparison.Ordinal)
                && new FileInfo(Path.Combine(runtime, "knowledge", "network-textbook.json")).Exists)
            {
                return ([], null);
            }
            return await IndexPdfAsync(file, cancellation).ConfigureAwait(false);
        }

        if (file.Length > 20 * 1024 * 1024)
            throw new InvalidOperationException("单份 TXT、MD 或 DOCX 请拆分到 20 MB 以内。");
        string text;
        string? contentSha256 = null;
        if (file.Extension.Equals(".docx", StringComparison.OrdinalIgnoreCase))
        {
            text = ReadWord(file.FullName);
        }
        else
        {
            byte[] bytes = await File.ReadAllBytesAsync(file.FullName, cancellation).ConfigureAwait(false);
            contentSha256 = Convert.ToHexString(SHA256.HashData(bytes));
            using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            text = reader.ReadToEnd();
        }
        string relative = Path.GetRelativePath(directory, file.FullName);
        return (Chunk(relative, text, contentSha256).ToArray(), null);
    }

    private static string ReadWord(string path)
    {
        using ZipArchive word = ZipFile.OpenRead(path);
        var entry = word.GetEntry("word/document.xml");
        if (entry is null || entry.Length > 32 * 1024 * 1024)
            throw new InvalidOperationException("DOCX 正文不存在或过大。");
        using Stream data = entry.Open();
        XNamespace ns = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        return string.Join('\n', XDocument.Load(data).Descendants(ns + "p")
            .Select(paragraph => string.Concat(paragraph.Descendants(ns + "t").Select(span => span.Value))));
    }

    internal static string ComputePdfCacheKey(string rootDir, string filePath, long length)
    {
        string relative = Path.GetRelativePath(rootDir, filePath).Replace('\\', '/').ToLowerInvariant();
        string contentHash;
        using (var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
        using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (length <= FullHashLimitBytes)
            {
                byte[] buf = new byte[81920];
                int read;
                while ((read = stream.Read(buf, 0, buf.Length)) > 0)
                    hasher.AppendData(buf, 0, read);
            }
            else
            {
                byte[] buf = new byte[SampleHashChunkBytes];
                int head = stream.Read(buf, 0, buf.Length);
                if (head > 0) hasher.AppendData(buf, 0, head);
                if (length > SampleHashChunkBytes)
                {
                    stream.Seek(-SampleHashChunkBytes, SeekOrigin.End);
                    int tail = stream.Read(buf, 0, buf.Length);
                    if (tail > 0) hasher.AppendData(buf, 0, tail);
                }
                hasher.AppendData(BitConverter.GetBytes(length));
            }
            contentHash = Convert.ToHexString(hasher.GetHashAndReset());
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{OcrCacheVersion}|{relative}|{length}|{contentHash}")));
    }

    private void DeleteCacheIfUnused(string? cachePath)
    {
        if (string.IsNullOrEmpty(cachePath)) return;
        if (files.Values.Any(doc => string.Equals(doc.CachePath, cachePath, StringComparison.OrdinalIgnoreCase)))
            return;
        try
        {
            if (File.Exists(cachePath)) File.Delete(cachePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal void CleanupOrphanCache()
    {
        try
        {
            string cacheDir = Path.Combine(runtime, "library-cache");
            if (!Directory.Exists(cacheDir)) return;
            var active = files.Values
                .Where(doc => !string.IsNullOrEmpty(doc.CachePath))
                .Select(doc => Path.GetFullPath(doc.CachePath!))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in Directory.EnumerateFiles(cacheDir, "*", SearchOption.TopDirectoryOnly))
            {
                if (!entry.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    && !entry.EndsWith(".partial", StringComparison.OrdinalIgnoreCase))
                    continue;
                string full = Path.GetFullPath(entry);
                if (!active.Contains(full))
                {
                    try { File.Delete(full); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private async Task<(Passage[] Passages, string CachePath)> IndexPdfAsync(FileInfo file, CancellationToken cancellation)
    {
        var cache = Directory.CreateDirectory(Path.Combine(runtime, "library-cache"));
        string id = ComputePdfCacheKey(directory, file.FullName, file.Length);
        string cached = Path.Combine(cache.FullName, id + ".txt");
        if (!File.Exists(cached))
        {
#if WINDOWS10_0_19041_0_OR_GREATER
            string recognized = await WindowsOcr.RecognizePdfAsync(file.FullName, cancellation).ConfigureAwait(false);
            string staging = Path.Combine(cache.FullName, Guid.NewGuid().ToString("N") + ".partial");
            try
            {
                await File.WriteAllTextAsync(staging, recognized, new UTF8Encoding(false), cancellation).ConfigureAwait(false);
                File.Move(staging, cached, overwrite: true);
            }
            finally
            {
                if (File.Exists(staging)) File.Delete(staging);
            }
#else
            throw new InvalidOperationException("当前构建不支持进程内 PDF OCR。");
#endif
        }

        string relative = Path.GetRelativePath(directory, file.FullName);
        string text = await File.ReadAllTextAsync(cached, cancellation).ConfigureAwait(false);
        return (text.Split('\f').SelectMany((page, index) => Chunk($"{relative} 第 {index + 1} 页", page)).ToArray(), cached);
    }

    internal static IEnumerable<Passage> Chunk(string source, string text, string? contentSha256 = null)
    {
        string normalized = Regex.Replace(text.ReplaceLineEndings("\n").Trim(), @"[ \t]+", " ");
        normalized = Regex.Replace(normalized, @"\n{3,}", "\n\n");
        if (normalized.Length == 0) yield break;

        foreach (var (section, quiz) in LibraryQuestions.Sections(normalized))
        {
            if (quiz) yield return new(source, section, true, contentSha256);
            else foreach (var piece in ChunkNotes(source, section)) yield return piece;
        }
    }

    private static IEnumerable<Passage> ChunkNotes(string source, string normalized)
    {
        int start = 0;
        while (start < normalized.Length)
        {
            int end = Math.Min(normalized.Length, start + ChunkTargetLength);
            if (end < normalized.Length)
            {
                int searchFrom = start + ChunkTargetLength / 2;
                int breakAt = -1;
                for (int i = end; i >= searchFrom; i--)
                {
                    char c = normalized[i - 1];
                    if (c is '\n' or '。' or '！' or '？' or '；' or ';')
                    {
                        breakAt = i;
                        break;
                    }
                }
                if (breakAt > start) end = breakAt;
            }

            string piece = normalized[start..end].Trim();
            if (piece.Length > 0)
                yield return new(source, piece);

            if (end >= normalized.Length) break;
            int nextStart = Math.Max(start + 1, end - ChunkOverlap);
            start = nextStart;
        }
    }
}
