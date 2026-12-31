using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace AutoPack;

/// <summary>
/// 本地明文 TSV（UTF-8 BOM）。一个成品一行，字段用制表符分隔。
/// “明文”逐字保留，包括首尾空格、百分号和引号。“JSON”仅用于含控制字符的
/// 密码，按 JSON 字符串解码一次。“无密码”对应空栏。成员字段以双竖线分组。
/// </summary>
public sealed class PasswordLedger(string root)
{
    private const string Header = "状态\t记录时间\t成品路径\t主RJ\t特典RJ\t外层密码\t密码格式\t密码来源\t原包成员（路径|字节|UTC修改时间）\t成品字节\t成品UTC修改时间";
    private const string Pending = "待提交", Committed = "已提交";
    private static readonly UTF8Encoding Utf8 = new(true, true);
    private static readonly JsonSerializerOptions JsonOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public string FilePath { get; } = Path.Combine(Path.GetFullPath(root), "密码记录", "打包密码.tsv");

    // Keep only the lookup columns in memory. Reuse the index across jobs in a batch.
    private sealed record Entry(string Output, long Bytes, string ModifiedUtc, bool NoPassword = false);
    private readonly Dictionary<string, Entry> index = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();
    private (long Length, DateTime ModifiedUtc)? indexed;

    private static string Utc(DateTime time) => time.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static string Members(PackJob job) => string.Join(" || ", job.Inputs
        .Select(x => $"{Path.GetFullPath(x.Path)}|{x.Size.ToString(CultureInfo.InvariantCulture)}|{Utc(x.ModifiedUtc)}")
        .Order(StringComparer.OrdinalIgnoreCase));

    private static IOException InvalidLedger() => new("密码记录格式不完整或已改变。请检查“密码记录”目录中的打包密码.tsv。");

    private static byte[] BuildRow(PackJob job, string members, Entry entry, PasswordChoice password)
    {
        string value = password.Value ?? "";
        bool json = value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');
        string[] fields =
        [
            Pending, DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture), entry.Output,
            job.MainRj ?? "", string.Join(", ", job.BonusRjs),
            json ? JsonSerializer.Serialize(value, JsonOptions) : value,
            password.Value == null ? "无密码" : json ? "JSON" : "明文",
            password.Description, members, entry.Bytes.ToString(CultureInfo.InvariantCulture), entry.ModifiedUtc
        ];
        if (fields.Any(x => x.IndexOfAny(['\r', '\n', '\t']) >= 0))
            throw new IOException("密码记录字段含有无法保存的分隔符。");
        return Utf8.GetBytes(string.Join('\t', fields) + "\r\n");
    }

    private static string? ReadPassword(byte[] row)
    {
        var fields = Utf8.GetString(row).Split('\t');
        return fields[6] switch
        {
            "明文" => fields[5],
            "JSON" => JsonSerializer.Deserialize<string>(fields[5]),
            "无密码" => null,
            _ => throw InvalidLedger()
        };
    }

    private void LoadIndex()
    {
        var info = new FileInfo(FilePath);
        var version = (Length: info.Exists ? info.Length : 0, info.LastWriteTimeUtc);
        if (indexed == version) return;
        indexed = null;
        index.Clear();
        if (version.Length != 0)
        {
            using var file = File.OpenRead(FilePath);
            Span<byte> bom = stackalloc byte[3];
            file.ReadExactly(bom);
            if (!bom.SequenceEqual(Utf8.Preamble)) throw InvalidLedger();
            using var reader = new StreamReader(file, Utf8, detectEncodingFromByteOrderMarks: false);
            try
            {
                if (reader.ReadLine() != Header) throw InvalidLedger();
                while (reader.ReadLine() is { } line)
                {
                    var fields = line.Split('\t');
                    if (fields.Length != 11 || fields[0] is not (Pending or Committed)
                        || !long.TryParse(fields[9], NumberStyles.None, CultureInfo.InvariantCulture, out long size))
                        throw InvalidLedger();
                    // A move can succeed immediately before a crash. Pending rows still
                    // require the same output path, byte count and precise write time.
                    index[fields[8]] = new(fields[2], size, fields[10], fields[6] == "无密码");
                }
            }
            catch (DecoderFallbackException) { throw InvalidLedger(); }
        }
        indexed = version;
    }

    private static bool Busy(IOException error) => (error.HResult & 0xffff) is 32 or 33;

    public PackResult? FindExisting(PackJob job)
    {
        // A second instance may be flushing its row. The definitive check is under
        // the writer lease in CommitAsync, so a busy file needn't fail a job here.
        try { return Lookup(job); }
        catch (IOException error) when (Busy(error)) { return null; }
    }

    private PackResult? Lookup(PackJob job)
    {
        lock (gate)
        {
            LoadIndex();
            if (!index.TryGetValue(Members(job), out var entry)) return null;
            var output = new FileInfo(entry.Output);
            if (!output.Exists || output.Length != entry.Bytes || Utc(output.LastWriteTimeUtc) != entry.ModifiedUtc)
                return null;
            return new(entry.Output, entry.NoPassword ? "旧成品未加密，已保留原样" : "沿用旧成品和原密码，未重新加密",
                entry.Bytes, job.Inputs.Count, true);
        }
    }

    // No thread affinity across await. Only the lock file stays exclusively open,
    // so the TSV can still be read in a text editor during a long verification.
    private async Task<FileStream> AcquireAsync(CancellationToken token)
    {
        string folder = Path.GetDirectoryName(FilePath)!;
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "打包密码.lock");
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try { return File.Open(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException e) when (Busy(e))
            {
                await Task.Delay(100, token).ConfigureAwait(false);
            }
        }
    }

    private long Append(byte[] row, CancellationToken token)
    {
        lock (gate)
        {
            LoadIndex();
            using var file = OpenForAppend(token);
            long original = file.Length;
            if (indexed?.Length != original) throw InvalidLedger();
            try
            {
                if (original == 0)
                {
                    file.Write(Utf8.Preamble);
                    file.Write(Utf8.GetBytes(Header + "\r\n"));
                }
                else
                {
                    file.Position = original - 1;
                    if (file.ReadByte() != '\n') throw InvalidLedger();
                }
                long offset = file.Position;
                file.Write(row);
                file.Flush(flushToDisk: true);
                return offset;
            }
            catch
            {
                file.SetLength(original);
                file.Flush(flushToDisk: true);
                throw;
            }
        }
    }

    private FileStream OpenForAppend(CancellationToken token)
    {
        // A read from another instance's index can briefly overlap the append.
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return File.Open(FilePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read); }
            catch (IOException error) when (Busy(error) && attempt < 10) { token.WaitHandle.WaitOne(50); }
        }
    }

    private static byte[] ReadBack(FileStream file, long offset, byte[] expected)
    {
        if (file.Length != offset + expected.Length) throw InvalidLedger();
        file.Position = offset;
        var actual = new byte[expected.Length];
        file.ReadExactly(actual);
        if (!actual.AsSpan().SequenceEqual(expected)) throw InvalidLedger();
        return actual;
    }

    private bool Finish(long offset, byte[] row, string members, Entry entry, bool moved)
    {
        lock (gate)
        {
            indexed = null;
            try
            {
                using (var file = File.Open(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
                {
                    ReadBack(file, offset, row);
                    if (moved)
                    {
                        // Equal UTF-8 widths. Never rewrite the password or previous records.
                        file.Position = offset;
                        file.Write(Utf8.GetBytes(Committed));
                    }
                    else file.SetLength(offset);
                    file.Flush(flushToDisk: true);
                }
                if (moved)
                {
                    index[members] = entry;
                    var info = new FileInfo(FilePath);
                    indexed = (info.Length, info.LastWriteTimeUtc);
                }
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The flushed pending row remains the recovery record if the output was moved.
                // A failed move has no matching output and cannot normally suppress a retry.
                return false;
            }
        }
    }

    public async Task<PackResult> CommitAsync(PackJob job, string partial, string outputDir,
        PasswordChoice password, Func<string?, Task> verify, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var lease = await AcquireAsync(token).ConfigureAwait(false);
        // Another process may have completed this same job while we were packing.
        if (Lookup(job) is { } existing) return existing;
        var source = new FileInfo(partial);
        string members = Members(job);
        outputDir = Path.GetFullPath(outputDir);
        for (int suffix = 1; suffix <= 10000; suffix++)
        {
            token.ThrowIfCancellationRequested();
            string output = Path.Combine(outputDir, job.Stem + (suffix == 1 ? "" : $" ({suffix})") + ".7z");
            if (File.Exists(output) || Directory.Exists(output)) continue;
            var entry = new Entry(output, source.Length, Utc(source.LastWriteTimeUtc), password.Value == null);
            byte[] row = BuildRow(job, members, entry, password);
            long offset = Append(row, token);
            bool moved = false, updated;
            try
            {
                using var guard = File.OpenRead(FilePath);
                string? recorded = ReadPassword(ReadBack(guard, offset, row));
                if (recorded != password.Value) throw InvalidLedger();
                token.ThrowIfCancellationRequested();
                await verify(recorded).ConfigureAwait(false);
                source.Refresh();
                if (!source.Exists || source.Length != entry.Bytes || Utc(source.LastWriteTimeUtc) != entry.ModifiedUtc)
                    throw new IOException("校验期间临时成品发生变化，未提交。");
                token.ThrowIfCancellationRequested();
                try { File.Move(partial, output, overwrite: false); }
                catch (IOException) when (File.Exists(output) || Directory.Exists(output)) { continue; }
                moved = true;
            }
            finally { updated = Finish(offset, row, members, entry, moved); }
            return new(output, updated ? password.Description : "密码记录已保存，提交状态待确认", entry.Bytes, job.Inputs.Count);
        }
        throw new IOException("输出目录同名文件过多，请更换目录。");
    }
}
