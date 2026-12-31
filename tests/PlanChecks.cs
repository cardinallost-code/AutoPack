using AutoPack;

public static class PlanChecks
{
    public static async Task<List<string>> Run(string directory, string main, string bonus)
    {
        const string mainCode = "RJ01880001", bonusCode = "RJ01880002";
        const string unknown = "RJ01880003", orphan = "RJ01880004", unavailable = "RJ01880005";
        var passed = new List<string>();
        var root = Directory.CreateDirectory(Path.Combine(directory, "配对检查-" + Guid.NewGuid().ToString("N"))).FullName;
        var output = Path.Combine(root, "成品");
        var ledger = new PasswordLedger(root).FilePath;
        InputArchive Copy(string from, string name)
        {
            var path = Path.Combine(root, name);
            File.Copy(from, path);
            return InputArchive.Read(path);
        }
        void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("配对检查失败：" + name);
            passed.Add(name);
        }
        async Task Reject<T>(Func<Task> action, string name) where T : Exception
        {
            try { await action(); }
            catch (T) { passed.Add(name); return; }
            throw new InvalidOperationException("预期拒绝但实际放行：" + name);
        }

        InputArchive[] inputs =
        [
            Copy(bonus, unknown + " 类型未定.zip"),
            Copy(bonus, bonusCode + " 赠品.zip"),
            Copy(bonus, "普通资料.zip"),
            Copy(main, mainCode + " 主作品.7z"),
            Copy(bonus, orphan + " 未配对.zip"),
            Copy(bonus, unavailable + " 查询超时.zip")
        ];
        var calls = new List<string>();
        Task<RjInfo> Lookup(string code, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(code);
            RjInfo info = code switch
            {
                mainCode => new(code, "主作品", "RG1", "", RjKind.Main),
                bonusCode => new(code, "赠品", "RG1", "", RjKind.Bonus, mainCode),
                unknown => new(code, "资料待补", "RG1", "", RjKind.Unknown),
                orphan => new(code, "另一份赠品", "RG1", "", RjKind.Bonus, "RJ01880999"),
                unavailable => throw new TaskCanceledException("模拟查询超时"),
                _ => throw new InvalidOperationException("意外的作品查询：" + code)
            };
            return Task.FromResult(info);
        }
        var engine = new PackEngine(root, candidates: [], lookup: Lookup);
        var cancelled = new CancellationToken(true);
        await Reject<OperationCanceledException>(() => engine.IdentifyBatchAsync(inputs, null, cancelled),
            "取消识别不会继续查询");
        Check(calls.Count == 0, "识别前取消没有查询副作用");
        var plan = await engine.IdentifyBatchAsync(inputs, null, default);
        Check(calls.SequenceEqual([unknown, bonusCode, mainCode, orphan, unavailable]) &&
              plan.Identities[2] == null && plan.ByRow[2].Error == null,
              "无 RJ 原包保留为普通任务，跳过作品查询");
        var pair = plan.ByRow[1];
        Check(plan.Jobs.Count == inputs.Length && plan.Groups.Count == 5 &&
              ReferenceEquals(pair, plan.ByRow[3]) && pair.Error == null &&
              pair.Rows.SequenceEqual([3, 1]) && pair.Job.Inputs.SequenceEqual([inputs[3], inputs[1]]) &&
              pair.Job.MainRj == mainCode && pair.Job.BonusRjs.SequenceEqual([bonusCode]),
              "特典先加入时保留原始行号，配对快照以本篇为首");
        Check(plan.Identities[0]?.Kind == RjKind.Unknown && plan.Identities[4]?.Kind == RjKind.Bonus &&
              (plan.Identities[5]?.Kind is null or RjKind.Unknown) &&
              new[] { 0, 4, 5 }.All(i => !string.IsNullOrWhiteSpace(plan.ByRow[i].Error)),
              "类型未定、缺少本篇和查询超时分别保留待处理原因");
        Check(!Directory.Exists(output) && !File.Exists(ledger) && !Directory.Exists(Path.Combine(root, "已打包")),
              "仅识别配对不生成成品或密码记录");

        foreach (int row in new[] { 1, 3 })
            await Reject<IOException>(() => Task.FromResult(plan.SelectRows([2, row])),
                row == 1 ? "混选普通包和特典时禁止丢下本篇" : "混选普通包和本篇时禁止丢下特典");
        var selected = plan.SelectRows([1, 3]);
        Check(selected.Groups.Count == 1 && selected.Groups[0].Rows.SequenceEqual([1, 0]) &&
              selected.Identities.Select(info => info?.Code).SequenceEqual([bonusCode, mainCode]) &&
              selected.ByRow[0].Job.Inputs.SequenceEqual(pair.Job.Inputs) && pair.Rows.SequenceEqual([3, 1]),
              "选择不连续行时重新映射组内行号，原配对保持不变");

        var request = new PackRequest([inputs[1], inputs[3]], output);
        await Reject<OperationCanceledException>(() => engine.PackReviewedAsync(selected, request, null, cancelled),
            "取消已确认的打包不会提交成品");
        await Reject<IOException>(() => engine.PackReviewedAsync(selected,
            request with { Inputs = [inputs[3], inputs[1]] }, null, default), "拒绝与已确认配对顺序不符的请求");
        await Reject<IOException>(() => engine.PackReviewedAsync(selected,
            request with { Inputs = [inputs[2], inputs[3]] }, null, default), "拒绝确认后替换特典");
        var pending = plan.SelectRows([0, 4, 5]);
        var blocked = await engine.PackReviewedAsync(pending,
            new([inputs[0], inputs[4], inputs[5]], output), null, default);
        Check(blocked.Count == 3 && blocked.Select((result, i) => result.Result == null &&
              result.Error == pending.ByRow[i].Error).All(x => x) && !File.Exists(ledger) && !Directory.Exists(output),
              "待处理项沿用识别阶段的原因，不单独生成特典或密码记录");

        var results = await engine.PackReviewedAsync(selected, request, null, default);
        var expected = Path.Combine(output, mainCode + " 主作品.7z");
        Check(results.Count == 2 && results.All(r => r.Result is { Count: 2, Skipped: false } saved &&
              saved.OutputPath == expected) && Directory.GetFiles(output).Single() == expected,
              "只执行确认过的配对，两个原包共用一个以本篇命名的成品");
        var listing = await engine.Run7ZipAsync(["l", "-slt", "-ba", "-p" + mainCode.ToLowerInvariant(), "--", expected],
            null, default);
        Check(listing.ExitCode == 0 && listing.Output.Contains(inputs[1].Name) && listing.Output.Contains(inputs[3].Name) &&
              !listing.Output.Contains(inputs[2].Name), "合包继承本篇小写密码且只包含所选成员");
        var independent = plan.SelectRows([2]);
        var noPassword = await engine.PackReviewedAsync(independent, new([inputs[2]], output), null, default);
        Check(noPassword.Single().Result == null && noPassword[0].Error?.Contains("密码") == true &&
              File.ReadLines(ledger).Count() == 2 && Directory.GetFiles(output).Length == 1,
              "无 RJ 的普通原包在自动模式下无密码则暂缓，无明文成品或额外密码记录");
        var plain = await engine.PackReviewedAsync(independent,
            new([inputs[2]], output, Password: "test-ordinary", FixedPassword: true), null, default);
        Check(plain.Single().Result is { Count: 1, Skipped: false } single &&
              single.OutputPath == Path.Combine(output, "普通资料.7z") && File.Exists(single.OutputPath),
              "同一快照中原先无密码的普通包可切换固定密码后安全重试");

        // Changing a member must invalidate even a pair already present in the ledger.
        File.SetLastWriteTimeUtc(inputs[1].Path, inputs[1].ModifiedUtc.AddMinutes(-2));
        var changed = await engine.PackReviewedAsync(selected, request, null, default);
        Check(changed.Count == 2 && changed.All(r => r.Result == null && r.Error?.Contains("变化") == true) &&
              Directory.GetFiles(output).Length == 2 && File.ReadLines(ledger).Count() == 3,
              "识别后特典时间变化即拒绝整组，不跳过、不重复写入记录");
        Check(calls.Count == 5, "确认后分批执行、重试与拒绝请求均不重新查询或配对");
        return passed;
    }
}
