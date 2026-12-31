using AutoPack;
using System.Security.Cryptography;
using System.Text.Json;

internal static class Program
{
    private static string root = "";
    private static string run = "";
    private static PackEngine engine = null!;
    private static readonly List<string> passed = [];
    private static readonly CancellationToken none = CancellationToken.None;

    private static async Task<int> Main(string[] args)
    {
        root = args.Length > 0 ? Path.GetFullPath(args[0]) : Directory.GetCurrentDirectory();
        run = Path.Combine(root, "outputs", "verification-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff"));
        Directory.CreateDirectory(run);
        engine = TestEngine("mixed");
        try
        {
            Check(ArchiveRules.RjCodes(@"samples\作品\00000114.7zkkk").First() == "RJ00000114", "纯数字伪装后缀 RJ");
            Check(ArchiveRules.RjCodes(@"samples\作品\1000007.99").First() == "RJ01000007", "7 位数字补零");
            Check(ArchiveRules.RjCodes(@"samples\RJ01999999\RJ01888888 作品.7z").First() == "RJ01888888", "文件名优先于父目录");
            Check(ArchiveRules.RjCodes(@"samples\作品\2026 作品 00000114.7z").Count == 0, "标题零散数字不猜 RJ");
            Check(ArchiveRules.OutputStem("标题.part02.rar") == "标题" && ArchiveRules.OutputStem("标题.7z.002") == "标题", "分卷名称主体");
            string[] partNames = [
                "a/作品.r00", "a/作品.part02.rar", "a/作品.z01", "a/作品.zip.002", "b/作品.r00",
                "a/作品.rar", "a/作品.part01.rar", "a/作品.zip", "a/作品.zip.001", "b/作品.rar"
            ];
            var planned = ArchiveRules.Plan(partNames.Select(name => new InputArchive(Path.GetFullPath(name, run), 1, default)));
            Check(planned.All(job => job.Inputs.Count == 2) &&
                  planned.Select(job => job.Source.Name).SequenceEqual(["作品.rar", "作品.part01.rar", "作品.zip", "作品.zip.001", "作品.rar"]),
                  "同名分卷按目录和格式区分，并分别选择入口卷");

            string large = await MakeArchive("RJ01880001 主作品.7z", 250_000, "rj01880001", true);
            string small = await MakeArchive("附加 特典.zip", 3_000, null);
            string sameRj = await MakeArchive("RJ01880001 附件.zip", 4_000, null);
            string noPassRj = await MakeArchive("1000007.7z", 60_000, null);
            string noPass = await MakeArchive("普通作品.7z", 70_000, null);
            string visible = await MakeArchive("可见目录.zip", 80_000, "rj01880004", false, "RJ01880004 数据.bin");
            string disguised = Path.Combine(run, "00000114.7zkkk");
            File.Copy(noPass, disguised);
            Check(ArchiveRules.IsArchive(disguised), "伪装后缀识别");
            var files = new[] { small, large, sameRj, noPassRj, noPass, visible, disguised };
            var originalHashes = files.ToDictionary(x => x, Hash);
            var outputDir = Path.Combine(run, "mixed");
            var completed = new List<int>();
            var progress = new ImmediateProgress(p => { if (p.Outcome != null) completed.Add(p.JobIndex); });
            var batch = await engine.PackBatchAsync(new(Read(files), outputDir), progress, none);
            Check(batch.Select(x => x.Job.Source.Path).SequenceEqual(files), "独立任务按加入顺序执行，同一 RJ 也不合并");
            Check(completed.SequenceEqual(Enumerable.Range(0, files.Length)), "每个任务只汇报一次完成状态");
            Check(Directory.GetFiles(outputDir, "*.7z").Length == files.Length - 2, "自动模式仅生成有可用密码的外层 7z");
            Check(new[] { 0, 4 }.All(i => Failed(batch[i]) && batch[i].NeedsPassword &&
                      batch[i].Completion(i).Stage == "暂缓" && batch[i].Error!.Contains("密码") &&
                      !File.Exists(Path.Combine(outputDir, batch[i].Job.Stem + ".7z"))),
                  "无原密码且无 RJ 的原包暂缓，不影响同批其他原包");
            var mixedRows = File.ReadAllLines(new PasswordLedger(engine.AppDirectory).FilePath).Skip(1).ToArray();
            Check(mixedRows.Length == files.Length - 2 && mixedRows.All(x => x.Split('\t')[5].Length > 0 &&
                  !x.Contains(small) && !x.Contains(noPass)), "无密码的暂缓项不登记成品，其他记录均包含外层密码");
            await VerifyOutput(batch[1], Path.Combine(outputDir, "RJ01880001 主作品.7z"), "rj01880001", large);
            await VerifyOutput(batch[2], Path.Combine(outputDir, "RJ01880001 附件.7z"), "RJ01880001", sameRj);
            await VerifyOutput(batch[3], Path.Combine(outputDir, "1000007.7z"), "RJ01000007", noPassRj);
            await VerifyOutput(batch[5], Path.Combine(outputDir, "可见目录.7z"), "rj01880004", visible);
            await VerifyOutput(batch[6], Path.Combine(outputDir, "00000114.7z"), "RJ00000114", disguised);
            Check(originalHashes.All(x => Hash(x.Key) == x.Value), "源文件字节不变");

            string firstPath = batch[1].Result!.OutputPath;
            string firstHash = Hash(firstPath);
            var repeated = await engine.PackBatchAsync(new(Read(large), outputDir), null, none);
            Check(repeated.Single().Result is { Skipped: true } existing && existing.OutputPath == firstPath &&
                  Hash(firstPath) == firstHash && Directory.GetFiles(outputDir).Length == files.Length - 2, "已打包原包直接跳过，已有成品不变");
            await ExpectFailure(() => engine.PackBatchAsync(new([], outputDir), null, none), "拒绝空列表");
            await ExpectFailure(() => engine.PackBatchAsync(new(Read(small, small), outputDir), null, none), "拒绝重复路径");
            await ExpectFailure(() => engine.PackBatchAsync(new(Read(small), outputDir, true, ""), null, none), "拒绝空手动密码");
            await ExpectFailure(() => engine.PackBatchAsync(new(Read(small), outputDir, Password: "", FixedPassword: true), null, none),
                "固定模式未填密码时拒绝打包，禁止回退至自动继承");

            const string fixedPassword = "Test-固定密码-001";
            string sameA = await MakeArchive("a/同名.7z", 15_000, null);
            string sameB = await MakeArchive("b/同名.7z", 10_000, null);
            var names = new PackRequest(Read(sameA, sameB), "", Password: fixedPassword, FixedPassword: true);
            var separate = await engine.PackBatchAsync(names, null, none);
            await VerifyOutput(separate[0], Path.Combine(run, "a", "已打包", "同名.7z"), fixedPassword, sameA);
            await VerifyOutput(separate[1], Path.Combine(run, "b", "已打包", "同名.7z"), fixedPassword, sameB);
            var shared = Path.Combine(run, "duplicates");
            var duplicate = await TestEngine("duplicates").PackBatchAsync(names with { OutputDirectory = shared }, null, none);
            await VerifyOutput(duplicate[0], Path.Combine(shared, "同名.7z"), fixedPassword, sameA);
            await VerifyOutput(duplicate[1], Path.Combine(shared, "同名 (2).7z"), fixedPassword, sameB);

            string unknown = await MakeArchive("RJ01880006 未知密码.zip", 90_000, "secret-not-rj", false);
            string manualDir = Path.Combine(run, "manual");
            const string password = "密码 空格 $`&\"'[]";
            var manual = await TestEngine("manual").PackBatchAsync(new(Read(unknown, small), manualDir, true, password), null, none);
            await VerifyOutput(manual[0], Path.Combine(manualDir, "RJ01880006 未知密码.7z"), password, unknown);
            await VerifyOutput(manual[1], Path.Combine(manualDir, "附加 特典.7z"), password, small);
            passed.Add("整批共用含特殊字符的手动外层密码，跳过内层判密");
            var knownEngine = TestEngine("fixed", ["secret-not-rj"]);
            var knownResult = await knownEngine.PackBatchAsync(new(Read(unknown), Path.Combine(run, "fixed")), null, none);
            await VerifyOutput(knownResult.Single(), Path.Combine(run, "fixed", "RJ01880006 未知密码.7z"), "secret-not-rj", unknown);

            string corrupt = Path.Combine(run, "损坏.7z");
            File.WriteAllBytes(corrupt, RandomNumberGenerator.GetBytes(100_000));
            var faulty = Read(noPassRj, unknown, corrupt, noPass, sameRj);
            faulty[3] = faulty[3] with { Size = faulty[3].Size + 1 };
            var failuresDir = Path.Combine(run, "failures");
            completed.Clear();
            var failures = await TestEngine("failure").PackBatchAsync(new(faulty, failuresDir), progress, none);
            Check(completed.SequenceEqual(Enumerable.Range(0, faulty.Length)), "单包失败后仍按顺序汇报每项结果");
            await VerifyOutput(failures[0], Path.Combine(failuresDir, "1000007.7z"), "RJ01000007", noPassRj);
            Check(Failed(failures[1]), "未知密码即使能读取目录也标记失败");
            Check(Failed(failures[2]), "损坏包单独失败");
            Check(Failed(failures[3]), "加入后发生变化的原包单独失败");
            await VerifyOutput(failures[4], Path.Combine(failuresDir, "RJ01880001 附件.7z"), "RJ01880001", sameRj);
            Check(Directory.GetFiles(failuresDir).Length == 2, "失败项不生成成品，保留前后成功项");

            var cancelDir = Path.Combine(run, "cancelled");
            using (var cts = new CancellationTokenSource())
            {
                var report = new ImmediateProgress(p => { if (p.JobIndex == 1 && p.Stage == "正在打包") cts.Cancel(); });
                try { await TestEngine("cancel").PackBatchAsync(new(Read(noPass, small, large), cancelDir,
                    Password: fixedPassword, FixedPassword: true), report, cts.Token); throw new Exception("取消未生效"); }
                catch (OperationCanceledException) { }
                string preserved = Path.Combine(cancelDir, "普通作品.7z");
                Check(Directory.EnumerateFileSystemEntries(cancelDir).Single() == preserved, "取消第二项后仅保留已完成的第一项");
                await VerifyContent(preserved, fixedPassword, noPass);
            }

            string volumeSource = Path.Combine(run, "volume-source");
            Directory.CreateDirectory(volumeSource);
            File.WriteAllBytes(Path.Combine(volumeSource, "data.bin"), RandomNumberGenerator.GetBytes(36_000));
            string volumeArchive = Path.Combine(run, "RJ01880009.7z");
            await Require7Zip(["a", "-t7z", "-mx=0", "-v10k", "-pRJ01880009", "-mhe=on", "--", volumeArchive, ".\\*"], volumeSource);
            var volumes = Directory.GetFiles(run, "RJ01880009.7z.*").Order().ToArray();
            Check(volumes.Length >= 3, "生成真实 7z 分卷");
            var volumeDir = Path.Combine(run, "volumes");
            string[] shuffled = [large, volumes[^1], noPassRj, .. volumes.SkipLast(1).Reverse()];
            var volumeResult = await TestEngine("volumes").PackBatchAsync(new(Read(shuffled), volumeDir), null, none);
            Check(volumeResult.Count == 3 && volumeResult[1].Job.Source.Path == volumes[0], "乱序分卷按首次加入位置排队，首卷用于验证");
            await VerifyOutput(volumeResult[0], Path.Combine(volumeDir, "RJ01880001 主作品.7z"), "rj01880001", large);
            await VerifyOutput(volumeResult[1], Path.Combine(volumeDir, "RJ01880009.7z"), "RJ01880009", volumes);
            await VerifyOutput(volumeResult[2], Path.Combine(volumeDir, "1000007.7z"), "RJ01000007", noPassRj);
            var missingDir = Path.Combine(run, "missing-volume");
            var missing = await TestEngine("missing").PackBatchAsync(new(Read(volumes.Skip(1).Append(noPassRj).ToArray()), missingDir), null, none);
            Check(missing.Count == 2 && Failed(missing[0]) && Directory.GetFiles(missingDir).Length == 1, "漏选首卷只导致该组失败一次");
            await VerifyOutput(missing[1], Path.Combine(missingDir, "1000007.7z"), "RJ01000007", noPassRj);
            var omitted = await engine.PackBatchAsync(new(Read(volumes[..^1]), missingDir, true, password), null, none);
            Check(Failed(omitted.Single()), "组内末卷存在于磁盘但未选中时拒绝封装");
            var gapDir = Directory.CreateDirectory(Path.Combine(run, "gap")).FullName;
            string first = Path.Combine(gapDir, Path.GetFileName(volumes[0]));
            string third = Path.Combine(gapDir, Path.GetFileName(volumes[2]));
            File.Copy(volumes[0], first);
            File.Copy(volumes[2], third);
            var gap = await engine.PackBatchAsync(new(Read(first, third), volumeDir, true, password), null, none);
            Check(Failed(gap.Single()), "手动密码模式也拒绝磁盘上编号不连续的分卷");
            var bareDir = Directory.CreateDirectory(Path.Combine(run, "bare")).FullName;
            var bare = volumes.Select(path => Path.Combine(bareDir, "RJ01880009" + Path.GetExtension(path))).ToArray();
            for (int i = 0; i < volumes.Length; i++) File.Copy(volumes[i], bare[i]);
            Check(bare.All(ArchiveRules.IsArchive), "识别省略压缩格式的 .001 及后续卷");
            var bareBatch = await engine.PackBatchAsync(new(Read(bare.Reverse().ToArray()), ""), null, none);
            await VerifyOutput(bareBatch.Single(), Path.Combine(bareDir, "已打包", "RJ01880009.7z"), "RJ01880009", bare);
            string[] disguisedPair = [Path.Combine(bareDir, "其他.123"), Path.Combine(bareDir, "其他.456")];
            File.Copy(small, disguisedPair[0]);
            File.Copy(noPass, disguisedPair[1]);
            Check(disguisedPair.All(ArchiveRules.IsArchive) && ArchiveRules.Plan(Read(disguisedPair)).Count == 2,
                "没有同名 .001 的数字伪装后缀仍各自独立");
            string crossRoot = Path.Combine(Path.GetTempPath(), "AutoPack-verification-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(crossRoot);
            try
            {
                string crossSource = Path.Combine(crossRoot, Path.GetFileName(noPass));
                File.Copy(noPass, crossSource);
                bool copiedAcross = false;
                var crossDir = Path.Combine(run, "cross-drive");
                var cross = await engine.PackBatchAsync(new(Read(crossSource), crossDir, Password: fixedPassword, Compression: 1, FixedPassword: true),
                    new ImmediateProgress(p => { if (p.Stage == "暂存文件") copiedAcross = true; }), none);
                if (!string.Equals(Path.GetPathRoot(crossSource), Path.GetPathRoot(crossDir), StringComparison.OrdinalIgnoreCase))
                    Check(copiedAcross, "跨盘输入实际走暂存复制");
                await VerifyOutput(cross.Single(), Path.Combine(crossDir, "普通作品.7z"), fixedPassword, crossSource);
                passed.Add("轻量压缩后字节一致");
            }
            finally
            {
                if (Path.GetDirectoryName(Path.GetFullPath(crossRoot)) == Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar) && Path.GetFileName(crossRoot).StartsWith("AutoPack-verification-")) Directory.Delete(crossRoot, true);
            }
            using (var runningCts = new CancellationTokenSource())
            {
                // Cancel after 7-Zip actually reports progress, not merely before process startup.
                bool sawProgress = false;
                string activeOutput = Path.Combine(run, "cancel-active.7z");
                string larger = Path.Combine(run, "cancel-source.bin");
                File.WriteAllBytes(larger, RandomNumberGenerator.GetBytes(12_000_000));
                try
                {
                    await engine.Run7ZipAsync(["a", "-t7z", "-mx=9", "-bsp1", "--", activeOutput, larger], null, runningCts.Token, p => { sawProgress = true; runningCts.Cancel(); });
                    throw new Exception("Running 7-Zip was not cancelled");
                }
                catch (OperationCanceledException) { }
                Check(sawProgress, "运行中的 7-Zip 子进程可取消并退出");
            }
            await TestBonusAndLedger(volumes, args.Contains("--live"));
            passed.AddRange(await PlanChecks.Run(run, large, small));
            passed.AddRange(await ProxyChecks.Run(run));
            passed.AddRange(await ManualChecks.Run(run, large, small));
            await UiChecks.Run(root, run, [large, small], args.Contains("--live"));
            passed.Add("离线识别后同一按钮可切回联网，全部手动时仍可发起全量查询，取消不丢原预览");
            passed.Add("切回联网后恢复自动判断沿用新查到的结果，不自动打包，不放行缺卷");
            if (args.Contains("--live")) passed.Add("实际点击代理窗口的测试连接按钮，自动代理通过 DLsite 商品与详情接口检查");
            passed.Add("界面离线分类、手动指定与更换本篇、解除、独立、恢复、仅联网重查未确认的原包");
            passed.Add("缺少密码时界面暂缓，改为固定密码后可重试，仅本次运行有效，重启不恢复密码和模式");
            passed.Add("代理窗口拒绝外部地址，可保存本机 SOCKS5，重新打开后保留代理配置");
            passed.Add("旧设置 AutoStart=true 时拖入单包和多包等待 2.6 秒，识别前不查询且无法直接打包");
            passed.Add("识别仅展示配对，未匹配的特典和缺卷任务暂缓，不产生成品、日志文件或密码记录");
            passed.Add("分次加入特典和本篇、移除分卷后需重新识别，确认配对后再点击立即打包，按预览合为一个成品");
            passed.Add("窗口预览、密码验证失败后补充密码重试、停止继续、跳过已有成品和日志保护，打包全程不重复查询");
            Check(!Directory.EnumerateDirectories(run, ".autopack-*", SearchOption.AllDirectories).Any(), "所有测试均无临时目录残留");
            var reportPath = Path.Combine(run, "report.json");
            File.WriteAllText(reportPath, JsonSerializer.Serialize(new { status = "passed", assertions = passed.Count, checks = passed, path = run }, new JsonSerializerOptions { WriteIndented = true }));
            Console.WriteLine($"PASS {passed.Count} checks\nREPORT: {reportPath}");
            return 0;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"FAILED after {passed.Count} checks: {e}");
            Console.Error.WriteLine("Artifacts: " + run);
            return 1;
        }
    }

    private static PackEngine TestEngine(string scenario, IReadOnlyList<string>? candidates = null,
        Func<string,CancellationToken,Task<RjInfo>>? lookup = null)
    {
        var folder = Directory.CreateDirectory(Path.Combine(run, "isolated", scenario)).FullName;
        return new PackEngine(folder, candidates: candidates ?? [], lookup: lookup ??
            ((code, _) => Task.FromResult(new RjInfo(code, code, "RG123", "", RjKind.Main))));
    }

    private static async Task TestBonusAndLedger(string[] volumes, bool live)
    {
        const string title = "同一作品的完整标题";
        var main = await MakeArchive("本篇/RJ01703541.7z", 2048, "rj01703541", true);
        var bonus = await MakeArchive("附属/RJ01703609.zip", 9000, "bonus-only");
        var bonus2 = await MakeArchive("附属/RJ01703610.7z", 1200, null);
        var titled = new RjInfo("RJ01703541", title, "RG005", "", RjKind.Main);
        var gift = RjLookup.Parse("RJ01703609",
            """[{"workno":"RJ01703609","work_name":"【早期購入特典】同一作品的完整标题","maker_id":"RG005","intro_s":"「同一作品的完整标题」の早期購入特典です。","price":0,"is_bonus_work":false}]""",
            """{"RJ01703609":{"is_sale":false}}""");
        Check(gift.Kind == RjKind.Bonus && RjLookup.Matches(gift,titled), "官方未设置特典标志仍可确认早期特典");
        Check(!RjLookup.Matches(gift,titled with { Maker="other" }) && !RjLookup.Matches(gift with { ParentCode="RJ01703542" },titled),
            "社团不同或官方父编号冲突时不合并");
        Check(!RjLookup.Matches(gift with { Title="【早期購入特典】同一作品的完整标题续篇", Intro="「同一作品的完整标题续篇」の購入特典です。" }, titled)
              && !RjLookup.Matches(gift with { Title="【早期購入特典】星空物语续篇", Intro="" },titled with { Title="星空物语" })
              && !RjLookup.Matches(gift with { Title="【特典】Vol.10", Intro="" },titled with { Title="Vol.1" }),
              "区分中日文续篇和编号相似的作品");
        Check(RjLookup.Parse("RJ01700446","""[{"workno":"RJ01700446","work_name":"特典付き","price":1000}]""",
              """{"RJ01700446":{"is_sale":true,"bonuses":[{}]}}""").Kind == RjKind.Main, "附带赠品的本篇不会被误判为特典");
        Check(RjLookup.Parse("RJ01700446","""[{"workno":"RJ01700446","work_name":"普通","price":0}]""",
              """{"RJ01700446":{"is_sale":false}}""").Kind == RjKind.Unknown, "仅免费且未售不判定特典");
        await ExpectFailure(() => Task.FromResult(RjLookup.Parse("RJ01700446","[]","[]")), "拒绝空查询结果");

        Task<RjInfo> Lookup(string code, CancellationToken _) => Task.FromResult(code switch {
            "RJ01703609" => gift, "RJ01703610" => gift with { Code=code, ParentCode=titled.Code },
            _ => titled with { Code=code }
        });
        var test = TestEngine("combined", lookup: Lookup);
        var output = Path.Combine(run, "combined");
        var merged = await test.PackBatchAsync(new(Read(bonus, main, bonus2), output, true, "wrong-manual"), null, none);
        Check(merged.Count == 3 && merged.All(x=>x == merged[0]) && Directory.GetFiles(output).Length == 1,
            "特典在前且大于本篇，三项只生成一个成品");
        await VerifyOutput(merged[0], Path.Combine(output,"RJ01703541.7z"), "rj01703541", main,bonus,bonus2);
        var ledger = new PasswordLedger(test.AppDirectory);
        var rows = File.ReadAllLines(ledger.FilePath);
        Check(rows.Length == 2 && rows[1].StartsWith("已提交\t") && rows[1].Split('\t')[5] == "rj01703541"
            && rows[1].Contains("RJ01703609") && !rows[1].Contains("wrong-manual"), "明文密码表只记录成品实际继承的本篇密码");
        var skipped = await TestEngine("combined", lookup: Lookup).PackBatchAsync(new(Read(main,bonus2,bonus),output),null,none);
        Check(skipped.All(x=>x.Result?.Skipped==true) && File.ReadAllLines(ledger.FilePath).Length==2,
            "重启并换顺序后仍跳过同组成功项，无重复记录");
        var alone = await test.PackBatchAsync(new(Read(bonus), output), null, none);
        Check(Failed(alone[0]) && Directory.GetFiles(output).Length == 1, "只有特典时暂缓打包");
        int retries = 0;
        var unstable = TestEngine("retry", lookup: (code, token) =>
        {
            if (code == gift.Code && retries++ == 0) throw new IOException("模拟特典查询超时");
            return Lookup(code,token);
        });
        string retryDir = Path.Combine(run, "retry");
        var offline = await unstable.PackBatchAsync(new(Read(bonus), retryDir), null, none);
        Check(Failed(offline.Single()) && !Directory.Exists(retryDir), "查询失败不对特典误设密码或单独打包");
        var recovered = await unstable.PackBatchAsync(new(Read(bonus,main), retryDir), null, none);
        Check(recovered[0]==recovered[1] && recovered[0].Result?.Count==2 && retries==2, "网络恢复后重查特典并正确合包");
        var lockedMain = await MakeArchive("独立密码/RJ01703541.7z", 3000, "Manual-Pair-Only", true);
        var rejected = await unstable.PackBatchAsync(new(Read(lockedMain,bonus), retryDir,true,"wrong"),null,none);
        Check(rejected.All(Failed) && Directory.GetFiles(retryDir).Length==1, "错误的手动密码不能绕过本篇验证");
        var retried = await unstable.PackBatchAsync(new(Read(lockedMain,bonus),retryDir,true,"Manual-Pair-Only"),null,none);
        await VerifyOutput(retried[0],Path.Combine(retryDir,"RJ01703541 (2).7z"),"Manual-Pair-Only",lockedMain,bonus);
        string[] retryRecords = File.ReadAllLines(new PasswordLedger(unstable.AppDirectory).FilePath);
        Check(retryRecords.Length==3 && retryRecords[2].Split('\t')[2]==retried[0].Result!.OutputPath &&
              retryRecords[2].Split('\t')[5]=="Manual-Pair-Only","失败重试后重名成品的实际路径和实际密码配套");

        // The inner password of lockedMain cannot be inferred from the work number.
        // Fixed mode must still encrypt both a merged group and a plain independent item.
        const string sessionPassword = "测试 Fixed-$&2027";
        var ordinary = await MakeArchive("固定模式/无编号.zip", 1234, null);
        var session = TestEngine("session", lookup: Lookup);
        var sessionDir = Path.Combine(run, "session");
        var fixedRequest = new PackRequest(Read(bonus, ordinary, lockedMain, bonus2), sessionDir,
            Password: sessionPassword, FixedPassword: true);
        var fixedPlan = await session.IdentifyBatchAsync(fixedRequest.Inputs, null, none);
        var messages = new List<PackProgress>();
        var fixedResults = await session.PackReviewedAsync(fixedPlan, fixedRequest, new ImmediateProgress(messages.Add), none);
        Check(fixedResults.Count == 4 && fixedResults[0] == fixedResults[2] && fixedResults[2] == fixedResults[3] &&
            fixedResults[0].Result?.Count == 3 && fixedResults[1].Result?.Count == 1,
            "固定密码同时用于本篇与多个特典的合包及无编号独立包");
        Check(messages.All(p => p.Stage is not ("识别密码" or "验证密码") &&
                !p.Message.Contains(sessionPassword) && p.Outcome?.Result?.PasswordDescription.Contains(sessionPassword) != true),
            "固定模式跳过内层密码探测，进度文本和成品说明不泄露密码");
        var fixedPair = Path.Combine(sessionDir, "RJ01703541.7z");
        await VerifyOutput(fixedResults[0], fixedPair, sessionPassword, lockedMain, bonus, bonus2);
        await VerifyOutput(fixedResults[1], Path.Combine(sessionDir, "无编号.7z"), sessionPassword, ordinary);
        Check((await engine.Run7ZipAsync(["l", "-pManual-Pair-Only", "--", fixedPair], null, none)).ExitCode != 0,
            "本篇内层密码不能打开固定密码模式的合包");
        var sessionLedger = new PasswordLedger(session.AppDirectory).FilePath;
        var fixedRows = File.ReadLines(sessionLedger).Skip(1).Select(x => x.Split('\t')).ToArray();
        Check(fixedRows.Length == 2 && fixedRows.All(x => x[0] == "已提交" && x[5] == sessionPassword && x[6] == "明文") &&
            fixedRows.Select(x => x[2]).Order().SequenceEqual(Directory.GetFiles(sessionDir).Order()),
            "明文密码表按成品保存实际使用的固定密码和路径");
        var savedFiles = Directory.GetFiles(sessionDir).Append(sessionLedger)
            .ToDictionary(path => path, path => (Hash(path), File.GetLastWriteTimeUtc(path)));
        var repeat = await session.PackReviewedAsync(fixedPlan, fixedRequest with { Password = "changed-session-password" }, null, none);
        Check(repeat.All(r => r.Result?.Skipped == true) && Directory.GetFiles(sessionDir).Length == 2 &&
            savedFiles.All(kv => kv.Value == (Hash(kv.Key), File.GetLastWriteTimeUtc(kv.Key))),
            "切换固定密码后跳过成功组，成品和原密码记录不被改写");
        var afterRestart = await MakeArchive("固定模式/新任务.zip", 1280, null);
        var newEngine = TestEngine("session", lookup: Lookup);
        var defaultRequest = await newEngine.PackBatchAsync(new(Read(afterRestart), sessionDir), null, none);
        Check(defaultRequest.Single() is { Result: null, NeedsPassword: true } &&
            Directory.GetFiles(sessionDir).Length == 2 && Hash(sessionLedger) == savedFiles[sessionLedger].Item1,
            "同一配置目录重新创建引擎，自动模式不会借用上一批明文密码表里的固定密码");

        var sameNameMain = Path.Combine(Directory.CreateDirectory(Path.Combine(run, "RJ01703541")).FullName, "同名.7z");
        var sameNameBonus = Path.Combine(Directory.CreateDirectory(Path.Combine(run, "RJ01703610")).FullName, "同名.7z");
        File.Copy(main, sameNameMain);
        File.Copy(bonus2, sameNameBonus);
        var nested = await session.PackBatchAsync(fixedRequest with { Inputs = Read(sameNameMain, sameNameBonus) }, null, none);
        Check(nested[0] == nested[1] && nested[0].Result?.Count == 2, "不同父目录下的同名本篇和特典合包时保留两个原包");
        var nestedPath = nested[0].Result!.OutputPath;
        var hidden = await engine.Run7ZipAsync(["l", "-slt", "-ba", "-p", "--", nestedPath], null, none);
        var opened = await engine.Run7ZipAsync(["l", "-slt", "-ba", "-p" + sessionPassword, "--", nestedPath], null, none);
        var manifest = opened.Output.Replace('\\', '/');
        Check(hidden.ExitCode != 0 && !hidden.Output.Contains("本篇") && !hidden.Output.Contains("特典_01") &&
            opened.ExitCode == 0 && manifest.Contains("本篇/同名.7z") && manifest.Contains("特典_01/同名.7z"),
            "同名合包产生的本篇、特典子目录及文件名仅在输入正确密码后可见");

        var plain = await MakeArchive("另一本篇/RJ01703541.zip", 1800, null);
        var ambiguous = await test.PackBatchAsync(new(Read(bonus,main,plain), Path.Combine(run,"ambiguous")),null,none);
        Check(Failed(ambiguous[0]) && ambiguous.Skip(1).All(x=>x.Result?.Count==1), "同一作品有多个本篇候选时不猜特典归属");
        var pair = await test.PackBatchAsync(new(Read(plain,bonus), ""),null,none);
        await VerifyOutput(pair[0],Path.Combine(run,"另一本篇","已打包","RJ01703541.7z"),"RJ01703541",plain,bonus);
        var volumePair = await test.PackBatchAsync(new(Read([bonus, ..volumes.Reverse()]),output),null,none);
        await VerifyOutput(volumePair[1],Path.Combine(output,"RJ01880009.7z"),"RJ01880009",[..volumes,bonus]);
        var incomplete = await test.PackBatchAsync(new(Read([bonus,..volumes.Skip(1)]),output),null,none);
        Check(incomplete.All(Failed), "合包中任一分卷缺失整组失败");

        var isolated = TestEngine("write-blocked",lookup: Lookup);
        var blocked = Path.Combine(isolated.AppDirectory,"密码记录");
        File.WriteAllText(blocked,"fixture");
        var blockedDir = Path.Combine(run,"blocked");
        var refused = await isolated.PackBatchAsync(new(Read(main,bonus),blockedDir),null,none);
        Check(refused.All(Failed) && !Directory.EnumerateFiles(blockedDir).Any(), "密码记录路径不可写时不提交成品");
        var failedVerify = TestEngine("guard");
        var guard = new PasswordLedger(failedVerify.AppDirectory);
        var sample = Path.Combine(failedVerify.AppDirectory, "partial.7z");
        File.Copy(main,sample);
        const string tricky = "  复杂%09%25 密码  ";
        bool readBack = false;
        await ExpectFailure(()=>guard.CommitAsync(new(Read(main)),sample,failedVerify.AppDirectory,new(tricky,"手动"),
            value=>{readBack=value==tricky;throw new IOException("模拟校验失败");},none), "密码回读后的校验失败会阻止提交");
        Check(readBack && File.Exists(sample) && File.ReadAllLines(guard.FilePath).Length==1,"首尾空格及百分号原样保存，失败记录已回滚");
        if (live)
        {
            using var online = new RjLookup(root);
            var liveQueries = new List<string>();
            var actual = TestEngine("live", lookup: (code, token) =>
            {
                liveQueries.Add(code);
                return online.LookupAsync(code, token);
            });
            var liveRequest = new PackRequest(Read(bonus,main),Path.Combine(run,"live"));
            var localPlan = await actual.IdentifyBatchAsync(liveRequest.Inputs, null, none, offline: true);
            Check(liveQueries.Count == 0 && localPlan.Groups.All(g => g.Error != null), "离线时没有访问真实接口");
            var localPair = localPlan.Adjust(1, PairAction.Main).Adjust(0, PairAction.Assign, 1);
            var onlinePair = await actual.IdentifyBatchAsync(liveRequest.Inputs, null, none, previous: localPair);
            Check(liveQueries.Count == 2 && onlinePair.IsManual(0) && onlinePair.IsManual(1),
                "从全手动切回联网，真实查询本篇和特典并保留人工决定");
            var livePlan = onlinePair.Adjust(0, PairAction.Reset).Adjust(1, PairAction.Reset);
            Check(livePlan.Groups.Count == 1 && livePlan.Groups[0].Error == null &&
                livePlan.Groups[0].Job.MainRj == "RJ01703541" && livePlan.Groups[0].Job.BonusRjs.SequenceEqual(["RJ01703609"]) &&
                livePlan.Identities[0]?.Kind == RjKind.Bonus && livePlan.Identities[1]?.Kind == RjKind.Main,
                "在线预览先加入的特典 RJ01703609 与本篇 RJ01703541 配成一组");
            Check(!Directory.Exists(liveRequest.OutputDirectory) && !File.Exists(new PasswordLedger(actual.AppDirectory).FilePath),
                "在线识别完成后尚未生成输出目录或密码表");
            var real = await actual.PackReviewedAsync(livePlan, liveRequest, null, none);
            Check(liveQueries.SequenceEqual(["RJ01703609","RJ01703541"]), "在线识别每个编号只查一次，确认打包时沿用预览");
            await VerifyOutput(real[0],Path.Combine(run,"live","RJ01703541.7z"),"rj01703541",main,bonus);
            Check(real[0] == real[1] && (await online.LookupAsync("RJ01700446",none)).Kind == RjKind.Main, "在线真实 RJ 查询与本机 7-Zip 合包联测成功");
        }
    }

    private static string Hash(string path) { using var file = File.OpenRead(path); return Convert.ToHexString(SHA256.HashData(file)); }
    private static InputArchive[] Read(params string[] files) => files.Select(InputArchive.Read).ToArray();
    private static void Check(bool condition, string description) { if (!condition) throw new Exception(description); passed.Add(description); }
    private static bool Failed(PackOutcome outcome) => outcome.Result == null && !string.IsNullOrWhiteSpace(outcome.Error);
    private static async Task ExpectFailure(Func<Task> action, string description)
    {
        try { await action(); } catch (IOException) { passed.Add(description); return; }
        throw new Exception("未阻止：" + description);
    }
    private static async Task Require7Zip(string[] args, string? cwd = null)
    {
        var result = await engine.Run7ZipAsync(args, cwd, none);
        if (result.ExitCode != 0) throw new Exception("7-Zip fixture error: " + result.Output);
    }
    private static async Task<string> MakeArchive(string relative, int size, string? password, bool header = false, string entry = "日本語 数据.bin")
    {
        string target = Path.Combine(run, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        string payload = Path.Combine(run, "payload-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(payload);
        File.WriteAllBytes(Path.Combine(payload, entry), RandomNumberGenerator.GetBytes(size));
        var args = new List<string> { "a", target.EndsWith(".zip") ? "-tzip" : "-t7z", "-mx=0" };
        if (password != null) args.Add("-p" + password);
        if (header) args.Add("-mhe=on");
        args.AddRange(["--", target, ".\\*"]);
        await Require7Zip(args.ToArray(), payload);
        return target;
    }
    private static async Task VerifyOutput(PackOutcome outcome, string expectedPath, string password, params string[] expected)
    {
        var result = outcome.Result ?? throw new Exception($"打包失败 {outcome.Job.Source.Name} {outcome.Error}");
        Check(outcome.Error == null && result.OutputPath == expectedPath && result.Count == expected.Length, "成品路径与原包数 " + Path.GetRelativePath(run, expectedPath));
        foreach (var attempt in new[] { "", "wrong" })
        {
            var listing = await engine.Run7ZipAsync(["l", "-slt", "-ba", "-p" + attempt, "--", result.OutputPath], null, none);
            Check(listing.ExitCode != 0 && !listing.Output.Split('\n').Any(line => line.StartsWith("Path = ", StringComparison.Ordinal)),
                (attempt.Length == 0 ? "空密码无法查看文件名 " : "错误密码无法查看文件名 ") + Path.GetRelativePath(run, expectedPath));
        }
        await VerifyContent(result.OutputPath, password, expected);
    }
    private static async Task VerifyContent(string archive, string password, params string[] expected)
    {
        string extracted = Path.Combine(run, "inspect-" + Guid.NewGuid().ToString("N"));
        await Require7Zip(["x", "-y", "-p" + password, "-o" + extracted, "--", archive]);
        var files = Directory.EnumerateFiles(extracted, "*", SearchOption.AllDirectories).ToArray();
        Check(files.Length == expected.Length, "成品实际原包数量 " + expected.Length);
        foreach (string source in expected)
            Check(Hash(Path.Combine(extracted, Path.GetFileName(source))) == Hash(source), "原包 SHA256 一致 " + Path.GetFileName(source));
    }
    private sealed class ImmediateProgress(Action<PackProgress> action) : IProgress<PackProgress> { public void Report(PackProgress value) => action(value); }
}
