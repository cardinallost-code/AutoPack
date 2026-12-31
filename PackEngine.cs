using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AutoPack;

public record InputArchive(string Path, long Size, DateTime ModifiedUtc)
{
    public string Name => System.IO.Path.GetFileName(Path);
    // Keep the same grouping in the preview and at run time even if a sibling disappears.
    internal ArchiveRules.VolumePart Part { get; } = ArchiveRules.Volume(Path);
    public static InputArchive Read(string path)
    {
        var info = new FileInfo(System.IO.Path.GetFullPath(path));
        if (!info.Exists) throw new IOException($"文件不存在：{path}");
        return new(info.FullName, info.Length, info.LastWriteTimeUtc);
    }
}

public record PackJob(IReadOnlyList<InputArchive> Inputs)
{
    public string? MainRj { get; init; }
    public IReadOnlyList<string> BonusRjs { get; init; } = [];
    public int BonusCount { get; init; }
    public InputArchive Source => Inputs[0];
    public string Stem => ArchiveRules.OutputStem(Source.Name);
    public string OutputDirectory(string configured) => string.IsNullOrWhiteSpace(configured)
        ? Path.Combine(Path.GetDirectoryName(Source.Path)!, "已打包")
        : Path.GetFullPath(configured.Trim());
}

public record PackOutcome(PackJob Job, PackResult? Result, string? Error, bool NeedsPassword = false)
{
    public PackProgress Completion(int index) => Result is { } saved
        ? new("已完成", (saved.Skipped ? $"已跳过 · {saved.PasswordDescription}  " : "已记录密码并通过校验：") + saved.OutputPath, 100, index, this)
        : new(NeedsPassword ? "暂缓" : "失败", $"{Job.Source.Name}：{Error}", 0, index, this);
}
public record PackProgress(string Stage, string Message, int? Percent = null, int JobIndex = 0, PackOutcome? Outcome = null, RjInfo? Identity = null);
public record PasswordChoice(string? Value, string Description);
public record PackResult(string OutputPath, string PasswordDescription, long Bytes, int Count, bool Skipped = false);
public record PackRequest(IReadOnlyList<InputArchive> Inputs, string OutputDirectory, bool ManualPassword = false, string? Password = null, int Compression = 0, bool FixedPassword = false);
public record PackGroup(PackJob Job, int[] Rows, string? Error);

public record ProcessResult(int ExitCode, string Output);

public static class ArchiveRules
{
    private static readonly Regex FullRj = new(@"(?i)RJ\D{0,3}([0-9]{8})(?![0-9])");
    private static readonly Regex BareRj = new(@"^([0-9]{7,8})(?:\s*\([0-9]+\))?(?:\.[^\\/]*)?$");
    private static readonly Regex KnownArchive = new(@"(?i)\.(?:7z(?:kkk)?|zip|rar|tar|gz|bz2|xz|zst|tgz|tbz2|txz|iso|cab|001|r\d\d|z\d\d)$");

    public static IReadOnlyList<string> RjCodes(string path)
    {
        var text = path.Normalize(NormalizationForm.FormKC);
        var leaf = text.TrimEnd('\\', '/').Split('\\', '/').Last();
        var result = new List<string>();
        void Add(string code) { if (!result.Contains(code, StringComparer.Ordinal)) result.Add(code); }
        foreach (Match m in FullRj.Matches(leaf)) Add("RJ" + m.Groups[1].Value);
        var bare = BareRj.Match(leaf);
        if (result.Count == 0 && bare.Success) Add("RJ" + bare.Groups[1].Value.PadLeft(8, '0'));
        foreach (Match m in FullRj.Matches(text)) Add("RJ" + m.Groups[1].Value);
        return result;
    }

    public static bool IsArchive(string path)
    {
        if (!File.Exists(path)) return false;
        if (KnownArchive.IsMatch(path) || IsNumericVolume(path)) return true;
        try
        {
            using var stream = File.OpenRead(path);
            Span<byte> b = stackalloc byte[8];
            int n = stream.Read(b);
            return n >= 6 && (b[..6].SequenceEqual(new byte[] { 0x37, 0x7a, 0xbc, 0xaf, 0x27, 0x1c })
                || b[..4].SequenceEqual(new byte[] { 0x52, 0x61, 0x72, 0x21 })
                || b[..2].SequenceEqual(new byte[] { 0x50, 0x4b })
                || b[..2].SequenceEqual(new byte[] { 0x1f, 0x8b }));
        }
        catch (IOException) { return false; }
    }

    public static string OutputStem(string name)
    {
        var stem = Regex.Replace(name, @"(?i)(\.part\d+\.rar|\.(7z|zip)\.\d{3,}|\.[rz]\d\d)$", "");
        if (stem == name) stem = System.IO.Path.GetFileNameWithoutExtension(name);
        return string.IsNullOrWhiteSpace(stem) ? "完整压缩包" : stem.TrimEnd(' ', '.');
    }

    public static string FormatSize(long size)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = size;
        int i = 0;
        while (value >= 1024 && i < units.Length - 1) { value /= 1024; i++; }
        return $"{value:0.##} {units[i]}";
    }

    // Group by the full path of the logical archive, never by RJ or by the output name.
    // Do no directory I/O here. A missing volume must fail only its own job at run time.
    public static IReadOnlyList<PackJob> Plan(IEnumerable<InputArchive> inputs) =>
        inputs.GroupBy(x => x.Part.Key, StringComparer.OrdinalIgnoreCase)
            .Select(group => new PackJob(group.OrderBy(x => x.Part.Index).ToArray()))
            .ToArray();

    internal readonly record struct VolumePart(string Key, int Index, string? SearchPattern);

    private static bool IsNumericVolume(string path) =>
        Regex.IsMatch(path, @"(?i)\.(7z|zip)\.[0-9]{3,}$") ||
        path.EndsWith(".001", StringComparison.Ordinal) ||
        (Regex.IsMatch(path, @"\.[0-9]{3}$") && File.Exists(Path.ChangeExtension(path, ".001")));

    internal static VolumePart Volume(string path)
    {
        // Index zero is the entry point used by 7-Zip, including the .zip of a .z01 set.
        bool numeric = IsNumericVolume(path);
        var part = Regex.Match(path, @"(?i)\.part([0-9]+)\.rar$");
        if (numeric || part.Success)
        {
            var stem = path[..(numeric ? path.LastIndexOf('.') : part.Index)];
            var digits = numeric ? Path.GetExtension(path)[1..] : part.Groups[1].Value;
            int index = int.TryParse(digits, out int number) ? number - 1 : -1;
            return new(stem + (numeric ? ".001" : ".part1.rar"), index,
                Path.GetFileName(stem) + (numeric ? ".*" : ".part*.rar"));
        }
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".rar" or ".zip" || Regex.IsMatch(ext, @"^\.[rz][0-9]{2}$"))
        {
            bool rar = ext[1] == 'r';
            int index = ext is ".rar" or ".zip" ? 0 : int.Parse(ext[2..], CultureInfo.InvariantCulture) + (rar ? 1 : 0);
            if (ext == ".z00") index = -1;
            return new(Path.ChangeExtension(path, rar ? ".rar" : ".zip"), index,
                Path.GetFileNameWithoutExtension(path) + (rar ? ".r??" : ".z??"));
        }
        return new(path, 0, null);
    }

    public static void ValidateVolumes(PackJob job)
    {
        var first = job.Source.Part;
        if (first.SearchPattern == null) return;
        if (first.Index != 0) throw new IOException($"分卷缺少首卷或编号无效：{job.Source.Name}");
        for (int i = 1; i < job.Inputs.Count; i++)
            if (job.Inputs[i].Part.Index != i)
                throw new IOException($"分卷编号不连续或重复：{job.Source.Name}");

        string folder = Path.GetDirectoryName(job.Source.Path)!;
        var selected = job.Inputs.Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(folder, first.SearchPattern))
            if (!selected.Contains(path) && string.Equals(Volume(path).Key, first.Key, StringComparison.OrdinalIgnoreCase))
                throw new IOException($"请将同组分卷全部拖入，尚缺：{Path.GetFileName(path)}");
    }
}

public sealed class PackEngine
{
    public string SevenZip { get; }
    public string AppDirectory { get; }
    private readonly IReadOnlyList<string>? extraCandidates;
    private readonly Func<string, CancellationToken, Task<RjInfo>>? lookup;
    private readonly ProxySettings? proxy;
    private sealed class MissingPasswordException(string message) : IOException(message);
    private readonly PasswordLedger ledger;
    public PackEngine(string appDirectory, string? sevenZip = null, IReadOnlyList<string>? candidates = null,
        Func<string, CancellationToken, Task<RjInfo>>? lookup = null, ProxySettings? proxy = null)
    {
        AppDirectory = appDirectory;
        extraCandidates = candidates;
        this.lookup = lookup;
        this.proxy = proxy;
        ledger = new PasswordLedger(appDirectory);
        SevenZip = sevenZip ?? FindSevenZip() ?? throw new IOException("未找到 7-Zip。请安装 7-Zip，或在 settings.json 中设置 SevenZipPath。");
    }

    public static string? FindSevenZip()
    {
        var paths = new[] { System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "7-Zip", "7z.exe"), System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "7-Zip", "7z.exe") };
        return paths.Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(';').Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => System.IO.Path.Combine(x.Trim('"'), "7z.exe"))).FirstOrDefault(File.Exists);
    }

    public async Task<ProcessResult> Run7ZipAsync(IEnumerable<string> args, string? cwd, CancellationToken token, Action<int>? progress = null)
    {
        token.ThrowIfCancellationRequested();
        var info = new ProcessStartInfo(SevenZip) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = cwd ?? AppDirectory };
        var argumentArray = args.ToArray();
        info.ArgumentList.Add(argumentArray[0]);
        info.ArgumentList.Add("-sccUTF-8");
        string? inputPassword = null;
        bool switches = true;
        foreach (var arg in argumentArray.Skip(1))
        {
            if (arg == "--") switches = false;
            if (switches && arg.StartsWith("-p", StringComparison.Ordinal))
            {
                inputPassword = arg[2..];
                if (inputPassword.IndexOfAny(['\r', '\n', '\0']) >= 0) throw new IOException("密码不能包含换行或空字符。");
                // For read/test commands an empty -p means an empty password, so let the
                // archive reader request it. Creation requires -p to enable encryption.
                if (argumentArray[0] == "a") info.ArgumentList.Add("-p");
            }
            else info.ArgumentList.Add(arg);
        }
        using var process = new Process { StartInfo = info };
        process.Start();
        using var registration = token.Register(() => { try { if (!process.HasExited) process.Kill(true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { } });
        bool outputTooLarge = false;
        async Task<string> ReadAsync(StreamReader reader, bool report)
        {
            var buffer = new char[2048];
            var output = new StringBuilder();
            string tail = "";
            int count;
            while ((count = await reader.ReadAsync(buffer)) > 0)
            {
                var chunk = new string(buffer, 0, count);
                output.Append(chunk);
                // Keep draining to avoid pipe deadlocks, but never interpret a truncated listing.
                if (output.Length > 16_000_000) { outputTooLarge = true; output.Remove(0, output.Length - 16_000_000); }
                if (report && progress != null)
                {
                    var text = tail + chunk;
                    foreach (Match m in Regex.Matches(text, @"(?<!\d)(\d{1,3})%")) progress(Math.Clamp(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), 0, 100));
                    tail = text.Length > 8 ? text[^8..] : text;
                }
            }
            return output.ToString();
        }
        var stdout = ReadAsync(process.StandardOutput, true);
        var stderr = ReadAsync(process.StandardError, false);
        try
        {
            if (inputPassword != null)
            {
                process.StandardInput.NewLine = "\n";
                await process.StandardInput.WriteLineAsync(inputPassword);
                await process.StandardInput.WriteLineAsync(inputPassword);
                await process.StandardInput.FlushAsync();
            }
        }
        catch (IOException) { /* An early 7-Zip error can close stdin; its exit code is handled below. */ }
        finally { try { process.StandardInput.Close(); } catch (IOException) { } }
        await process.WaitForExitAsync(CancellationToken.None);
        string output = await stdout + "\n" + await stderr;
        token.ThrowIfCancellationRequested();
        if (outputTooLarge) throw new IOException("压缩包目录清单过大，自动分析已停止；可使用手动外层密码。");
        return new(process.ExitCode, output);
    }

    private IEnumerable<string> FixedCandidates()
    {
        if (extraCandidates != null) return extraCandidates;
        var result = new List<string>();
        var local = System.IO.Path.Combine(AppDirectory, "解压密码.txt");
        var existingRoot = System.IO.Path.Combine(Directory.GetParent(AppDirectory)?.FullName ?? "", "自动解压处理工具");
        var files = new List<string> { local };
        var configPath = System.IO.Path.Combine(existingRoot, "config.json");
        if (File.Exists(configPath))
        {
            try
            {
                using var config = JsonDocument.Parse(File.ReadAllText(configPath));
                var configured = config.RootElement.GetProperty("extraction").GetProperty("password_file").GetString();
                if (!string.IsNullOrWhiteSpace(configured)) files.Add(System.IO.Path.GetFullPath(configured, existingRoot));
            }
            catch (JsonException) { }
            catch (KeyNotFoundException) { }
        }
        foreach (var file in files.Distinct(StringComparer.OrdinalIgnoreCase).Where(File.Exists))
            foreach (var line in File.ReadLines(file, Encoding.UTF8))
                if (!string.IsNullOrWhiteSpace(line) && !line.TrimStart().StartsWith('#')) { result.Add(line); result.Add(line.Trim()); }
        return result.Distinct(StringComparer.Ordinal);
    }

    private async Task<PasswordChoice> DetectPasswordAsync(PackJob job, string? manualCandidate, IProgress<PackProgress>? progress, CancellationToken token)
    {
        string probe = job.Source.Path;
        string source = job.BonusCount > 0 ? "本篇" : "原包";
        progress?.Report(new("识别密码", "正在读取原包的加密信息…"));
        string sentinel = "autopack-no-password-" + Guid.NewGuid().ToString("N");
        var listing = await Run7ZipAsync(["l", "-slt", "-bd", "-p" + sentinel, "--", probe], null, token);
        bool encrypted = Regex.IsMatch(listing.Output, @"(?m)^Encrypted = \+\s*$");
        if (listing.ExitCode == 0 && !encrypted)
        {
            string? rj = job.MainRj;
            if (string.IsNullOrEmpty(rj)) throw new MissingPasswordException($"{source}无密码且没有唯一的 RJ，已暂缓。请设置固定密码后重试。");
            return new(rj, $"{source}无密码，外层采用{source}大写 RJ 号");
        }
        var codes = ArchiveRules.RjCodes(probe).Concat(VisibleRj(listing.Output)).Distinct(StringComparer.Ordinal).ToArray();
        var candidates = codes.SelectMany(x => new[] { x, x.ToLowerInvariant() })
            .Concat(manualCandidate == null ? [] : new[] { manualCandidate }).Concat(FixedCandidates()).Distinct(StringComparer.Ordinal).ToArray();
        for (int index = 0; index < candidates.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            string password = candidates[index];
            progress?.Report(new("验证密码", $"正在验证密码候选 {index + 1}/{candidates.Length}（仅校验，不解压）…"));
            var read = await Run7ZipAsync(["l", "-slt", "-bd", "-p" + password, "--", probe], null, token);
            if (read.ExitCode != 0) continue;
            var test = await Run7ZipAsync(["t", "-bsp1", "-p" + password, "--", probe], null, token, p => progress?.Report(new("验证密码", "正在校验原包的加密内容…", p)));
            if (test.ExitCode == 0) return new(password, $"已验证并继承{source}的实际密码");
        }
        throw new IOException($"{source}密码验证失败。请检查文件和分卷是否完整，或补充固定密码后重试。");
    }

    private static IEnumerable<string> VisibleRj(string listing)
    {
        foreach (var line in listing.Split('\n'))
            if (line.StartsWith("Path = ", StringComparison.Ordinal))
                foreach (var code in ArchiveRules.RjCodes(line[7..].TrimEnd('\r'))) yield return code;
    }

    private sealed class JobProgress(IProgress<PackProgress> target, int index) : IProgress<PackProgress>
    {
        public void Report(PackProgress value) => target.Report(value with { JobIndex = index });
    }

    private async Task<string?> IdentifyAsync(PackJob job, CancellationToken token)
    {
        // Do not infer a relationship from surrounding files or a local title.
        var codes = ArchiveRules.RjCodes(job.Source.Name);
        if (codes.Count == 0)
        {
            var listing = await Run7ZipAsync(["l", "-slt", "-ba", "-bd", "-p" + Guid.NewGuid().ToString("N"), "--", job.Source.Path], null, token);
            if (listing.ExitCode == 0) codes = VisibleRj(listing.Output).Distinct(StringComparer.Ordinal).ToArray();
            if (codes.Count == 0) codes = ArchiveRules.RjCodes(job.Source.Path);
        }
        if (codes.Count > 1) throw new IOException("发现多个 RJ，无法确认原包身份。请在原包文件名中保留一个明确的 RJ。");
        return codes.FirstOrDefault();
    }

    public async Task<PackPlan> IdentifyBatchAsync(IReadOnlyList<InputArchive> inputs, IProgress<PackProgress>? progress,
        CancellationToken token, bool offline = false, PackPlan? previous = null, bool retryUnknownOnly = false)
    {
        token.ThrowIfCancellationRequested();
        if (inputs.Count == 0) throw new IOException("请加入至少一个压缩包。");
        if (inputs.Select(x => x.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != inputs.Count) throw new IOException("输入列表包含重复路径。");
        var jobs = ArchiveRules.Plan(inputs);
        using var online = !offline && lookup == null ? new RjLookup(AppDirectory, proxy) : null;
        var facts = new RowFacts[jobs.Count];
        var edits = new PairEdit?[jobs.Count];
        var cache = new Dictionary<string, RjInfo>(StringComparer.Ordinal);
        var unchanged = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        if (previous != null)
        {
            var oldRows = Enumerable.Range(0, previous.Jobs.Count).ToDictionary(i => previous.Jobs[i].Source.Path, StringComparer.OrdinalIgnoreCase);
            foreach (var job in jobs)
                if (oldRows.TryGetValue(job.Source.Path, out int old) && job.Inputs.SequenceEqual(previous.Jobs[old].Inputs))
                    unchanged.Add(job.Source.Path, old);
        }
        for (int i = 0; i < jobs.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var job = jobs[i];
            progress?.Report(new("识别原包", job.Source.Name, i * 100 / jobs.Count, i));
            string? fileError = null;
            try
            {
                foreach (var input in job.Inputs)
                    if (!File.Exists(input.Path)) throw new IOException($"原包不存在或无法读取：{input.Name}");
                ArchiveRules.ValidateVolumes(job);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { fileError = ex.Message; }

            if (previous != null && unchanged.TryGetValue(job.Source.Path, out int old))
            {
                var edit = previous.Edits[old];
                if (edit?.MainPath is { } path && !unchanged.ContainsKey(path)) edit = new(PairAction.Unpair);
                edits[i] = edit;
                // A full online pass refreshes the underlying facts even for manually
                // paired rows. The edit stays in force until the user resets it.
                if ((offline && edit != null) || (retryUnknownOnly && !previous.NeedsLookup(old)))
                {
                    facts[i] = previous.Facts[old] with { FileError = fileError };
                    continue;
                }
            }

            string? code = null, queryError = null;
            RjInfo? info = null;
            try
            {
                code = await IdentifyAsync(job, token);
                if (code != null && offline)
                {
                    info = new(code, "", "", "", RjKind.Unknown);
                    queryError = $"已离线读取 {code}。请手动指定类型或本篇，也可联网重查。";
                }
                else if (code != null)
                {
                    progress?.Report(new("查询作品", $"正在查询 DLsite 作品 {code}…", JobIndex: i));
                    if (!cache.TryGetValue(code, out var entry))
                    {
                        entry = lookup != null ? await lookup(code, token) : await online!.LookupAsync(code, token);
                        if (entry.Code != code) throw new IOException($"官方返回的编号与 {code} 不符。");
                        cache.Add(code, entry);
                    }
                    info = entry;
                    string type = info.Kind switch { RjKind.Main => "本篇", RjKind.Bonus => "特典", _ => "待确认" };
                    progress?.Report(new("识别作品", $"{code} · {type}", JobIndex: i, Identity: info));
                    if (info.Kind == RjKind.Unknown) queryError = $"{code} 的官方资料不足，请手动指定类型或稍后重查。";
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { queryError = "查询超时，请检查网络或手动配对。"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidOperationException or HttpRequestException or JsonException or System.ComponentModel.Win32Exception)
            {
                token.ThrowIfCancellationRequested();
                queryError = ex.Message;
            }
            facts[i] = new(code, info, queryError, fileError);
        }
        token.ThrowIfCancellationRequested();
        return PackPlan.Create(jobs, facts, edits);
    }

    public async Task<IReadOnlyList<PackOutcome>> PackBatchAsync(PackRequest request, IProgress<PackProgress>? progress, CancellationToken token)
    {
        var plan = await IdentifyBatchAsync(request.Inputs, progress, token);
        return await PackReviewedAsync(plan, request, progress, token);
    }

    public async Task<IReadOnlyList<PackOutcome>> PackReviewedAsync(PackPlan plan, PackRequest request, IProgress<PackProgress>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var jobs = plan.Jobs;
        if (jobs.Count == 0 || !ArchiveRules.Plan(request.Inputs).SelectMany(x => x.Inputs).SequenceEqual(jobs.SelectMany(x => x.Inputs)))
            throw new IOException("列表与已确认的配对不一致，请重新识别。");
        if ((request.ManualPassword || request.FixedPassword) && string.IsNullOrEmpty(request.Password))
            throw new IOException("请填写有效的外层密码，或切换为自动规则。");
        var outcomes = new PackOutcome[jobs.Count];
        foreach (var group in plan.Groups)
        {
            token.ThrowIfCancellationRequested();
            var job = group.Job;
            var report = progress == null ? null : new JobProgress(progress, group.Rows[0]);
            foreach (int row in group.Rows) progress?.Report(new("开始任务", jobs[row].Source.Name, 0, row));
            PackOutcome outcome;
            try
            {
                if (group.Error != null) throw new IOException(group.Error);
                var result = await PackOneAsync(job, request, report, token);
                outcome = new(job, result, null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception)
            {
                token.ThrowIfCancellationRequested();
                outcome = new(job, null, e.Message, e is MissingPasswordException);
            }
            foreach (int row in group.Rows)
            {
                outcomes[row] = outcome;
                progress?.Report(outcome.Completion(row));
            }
        }
        return outcomes;
    }

    private async Task<PackResult> PackOneAsync(PackJob job, PackRequest request, IProgress<PackProgress>? progress, CancellationToken token)
    {
        var handles = new List<FileStream>();
        string? work = null;
        string outputDir = job.OutputDirectory(request.OutputDirectory);
        try
        {
            // Deny writes and deletion while probing, staging, packing and checking the result.
            foreach (var input in job.Inputs)
            {
                token.ThrowIfCancellationRequested();
                handles.Add(new FileStream(input.Path, FileMode.Open, FileAccess.Read, FileShare.Read));
                var current = InputArchive.Read(input.Path);
                if (current.Size != input.Size || current.ModifiedUtc != input.ModifiedUtc) throw new IOException($"识别后原包发生变化，请重新识别：{input.Name}");
            }
            var archives = ArchiveRules.Plan(job.Inputs);
            foreach (var archive in archives) ArchiveRules.ValidateVolumes(archive);
            if (ledger.FindExisting(job) is { } existing) return existing;
            PasswordChoice password = request.FixedPassword ? new(request.Password, "本次运行的固定密码")
                : request.ManualPassword && job.BonusCount == 0 ? new(request.Password, "手动指定外层密码")
                : await DetectPasswordAsync(job, request.ManualPassword ? request.Password : null, progress, token);
            if (string.IsNullOrEmpty(password.Value)) throw new MissingPasswordException("文件名加密需要外层密码，请设置后重试。");
            if (password.Value.IndexOfAny(['\r','\n','\0']) >= 0) throw new IOException("外层密码不能包含换行或空字符。");
            progress?.Report(new("准备打包", password.Description));
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(outputDir);
            long total = job.Inputs.Sum(x => x.Size);
            try
            {
                var drive = new DriveInfo(System.IO.Path.GetPathRoot(outputDir)!);
                if (drive.IsReady && drive.AvailableFreeSpace < total + 16 * 1024 * 1024L) throw new IOException("输出磁盘空间不足，无法保存当前成品。");
            }
            catch (ArgumentException) { }
            work = System.IO.Path.Combine(outputDir, ".autopack-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            string stage = System.IO.Path.Combine(work, "内容");
            Directory.CreateDirectory(stage);
            var entries = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            // Keep all volumes of a name-colliding archive together in its own subfolder.
            bool collision = job.Inputs.Select(x => x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != job.Inputs.Count;
            var subfolders = archives.SelectMany((a, index) => a.Inputs.Select(input => (input.Path, Folder: index == 0 ? "本篇" : $"特典_{index:00}")))
                .ToDictionary(x => x.Path, x => x.Folder, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < job.Inputs.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var input = job.Inputs[i];
                string relative = collision ? Path.Combine(subfolders[input.Path], input.Name) : input.Name;
                entries.Add(relative.Replace('\\', '/'), input.Size);
                string destination = Path.Combine(stage, relative);
                if (collision) Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                progress?.Report(new("准备打包", $"准备 {i + 1}/{job.Inputs.Count}：{input.Name}"));
                if (!CreateHardLink(destination, input.Path, IntPtr.Zero))
                {
                    progress?.Report(new("暂存文件", $"正在暂存 {input.Name}（跨磁盘或不支持硬链接）…"));
                    using var source = new FileStream(input.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 1024, true);
                    using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1024 * 1024, true);
                    var buffer = new byte[1024 * 1024];
                    long copied = 0;
                    int n;
                    int last = -1;
                    while ((n = await source.ReadAsync(buffer, token)) != 0)
                    {
                        await target.WriteAsync(buffer.AsMemory(0, n), token);
                        copied += n;
                        int percent = input.Size == 0 ? 100 : (int)(copied * 100 / input.Size);
                        if (percent != last) { last = percent; progress?.Report(new("暂存文件", $"暂存 {i + 1}/{job.Inputs.Count}：{input.Name}", percent)); }
                    }
                }
            }
            string partial = System.IO.Path.Combine(work, "result.7z");
            var arguments = new List<string> { "a", "-t7z", "-mx=" + request.Compression, "-ms=off", "-y", "-bsp1", "-r" };
            arguments.AddRange(["-p" + password.Value, "-mhe=on"]);
            arguments.AddRange(["--", partial, ".\\*"]);
            progress?.Report(new("正在打包", $"正在封装 {job.Source.Name}…", 0));
            var packed = await Run7ZipAsync(arguments, stage, token, p => progress?.Report(new("正在打包", "正在写入完整压缩包…", p)));
            if (packed.ExitCode != 0) throw new IOException($"7-Zip 打包失败（退出码 {packed.ExitCode}）；请检查磁盘空间、文件权限和路径长度。");
            progress?.Report(new("保存密码", "正在写入并回读本地密码记录…"));
            return await ledger.CommitAsync(job, partial, outputDir, password, async stored =>
            {
                if (!string.Equals(stored, password.Value, StringComparison.Ordinal)) throw new IOException("密码记录与实际密码不匹配，未提交成品。");
                progress?.Report(new("校验结果", "使用回读的密码校验成品…", 0));
                string passwordArg = "-p" + stored;
                // A valid data password alone does not prove the archive header is encrypted.
                var locked = await Run7ZipAsync(["l", "-slt", "-ba", "-bd", "-p" + Guid.NewGuid().ToString("N"), "--", partial], null, token);
                if (locked.ExitCode == 0 || Regex.IsMatch(locked.Output, @"(?m)^Path = "))
                    throw new IOException("文件名加密校验失败，未提交成品。");
                var tested = await Run7ZipAsync(["t", "-bsp1", passwordArg, "--", partial], null, token, p => progress?.Report(new("校验结果", "正在校验外层数据完整性…", p)));
                if (tested.ExitCode != 0) throw new IOException("外层压缩包未通过完整性校验，未提交成品。");
                var manifest = await Run7ZipAsync(["l", "-slt", "-bd", passwordArg, "--", partial], null, token);
                if (manifest.ExitCode != 0 || !ManifestMatches(manifest.Output, entries)) throw new IOException("成品文件清单与输入不一致，未提交成品。");
            }, token);
        }
        finally
        {
            foreach (var handle in handles) handle.Dispose();
            if (work != null)
            {
                // Only remove the uniquely created direct child of the chosen output directory.
                string full = System.IO.Path.GetFullPath(work);
                if (string.Equals(System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetDirectoryName(full)!), System.IO.Path.TrimEndingDirectorySeparator(outputDir), StringComparison.OrdinalIgnoreCase) && System.IO.Path.GetFileName(full).StartsWith(".autopack-", StringComparison.Ordinal))
                {
                    try { Directory.Delete(full, true); }
                    catch (IOException) { progress?.Report(new("清理提示", "临时目录未能清理，可关闭占用程序后删除：" + full)); }
                    catch (UnauthorizedAccessException) { progress?.Report(new("清理提示", "临时目录未能清理：" + full)); }
                }
            }
        }
    }

    private static bool ManifestMatches(string listing, Dictionary<string, long> expected)
    {
        int boundary = listing.IndexOf("----------", StringComparison.Ordinal);
        if (boundary < 0) return false;
        var actual = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (string block in Regex.Split(listing[(boundary + 10)..].Trim(), @"\r?\n\r?\n"))
        {
            var fields = block.Split('\n').Select(x => x.TrimEnd('\r').Split(" = ", 2)).Where(x => x.Length == 2).ToDictionary(x => x[0], x => x[1]);
            if (!fields.TryGetValue("Path", out string? path) || fields.GetValueOrDefault("Folder") == "+" || (fields.GetValueOrDefault("Attributes") ?? "").StartsWith('D')) continue;
            if (!long.TryParse(fields.GetValueOrDefault("Size"), out long size) || !actual.TryAdd(path.Replace('\\', '/'), size)) return false;
        }
        return actual.Count == expected.Count && expected.All(x => actual.TryGetValue(x.Key, out long size) && size == x.Value);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateHardLinkW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string fileName, string existingFileName, IntPtr securityAttributes);
}
