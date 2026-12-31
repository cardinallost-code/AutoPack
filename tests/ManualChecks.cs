using AutoPack;

public static class ManualChecks
{
    public static async Task<List<string>> Run(string directory, string large, string small)
    {
        var passed = new List<string>();
        void Check(bool ok, string name)
        {
            if (!ok) throw new InvalidOperationException("手动配对检查失败：" + name);
            passed.Add(name);
        }
        var root = Directory.CreateDirectory(Path.Combine(directory, "手动配对-" + Guid.NewGuid().ToString("N"))).FullName;
        var output = Path.Combine(root, "成品");
        InputArchive Copy(string source, string filename)
        {
            var path = Path.Combine(root, filename);
            File.Copy(source, path);
            return InputArchive.Read(path);
        }
        const string a = "RJ01880001", b = "RJ01880102", gift = "RJ01880103", extra = "RJ01880104";
        var mainA = Copy(large, a + ".7z");
        var mainB = Copy(small, b + ".zip");
        var bonus = Copy(small, gift + ".zip");
        var another = Copy(small, extra + ".zip");
        InputArchive[] files = [bonus, mainA, another, mainB];
        var queries = new List<string>();
        bool online = true;
        Task<RjInfo> Lookup(string code, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            queries.Add(code);
            if (!online) throw new HttpRequestException("模拟网络不可用");
            return Task.FromResult(code is gift or extra
                ? new RjInfo(code, "赠品", "RG1", "", RjKind.Bonus, a)
                : new RjInfo(code, "作品", "RG1", "", RjKind.Main));
        }
        var engine = new PackEngine(root, candidates: [], lookup: Lookup);
        static bool Group(PackPlan plan, int main, params int[] bonuses)
        {
            var group = plan.ByRow[main];
            return group.Error == null && group.Rows[0] == main &&
                group.Rows.Skip(1).Order().SequenceEqual(bonuses.Order()) &&
                group.Job.Source == plan.Jobs[main].Source &&
                bonuses.All(row => ReferenceEquals(group, plan.ByRow[row]));
        }

        var offline = await engine.IdentifyBatchAsync(files, null, default, offline: true);
        Check(queries.Count == 0 && offline.Identities.Select(info => info?.Code).SequenceEqual([gift, a, extra, b]) &&
              offline.Identities.All(info => info?.Kind == RjKind.Unknown) && offline.ByRow.All(g => g.Error != null),
              "离线识别不请求网络，保留本地 RJ 并暂缓未确认的类型");
        var manual = offline.Adjust(1, PairAction.Main).Adjust(0, PairAction.Bonus).Adjust(0, PairAction.Assign, 1)
            .Adjust(2, PairAction.Assign, 1);
        Check(Group(manual, 1, 0, 2) && manual.ByRow[3].Error != null && queries.Count == 0 &&
              offline.ByRow.All(g => g.Error != null), "离线指定本篇和多个特典，保留其他暂缓项与原始配对快照");
        bool rejected = false;
        try { manual.SelectRows([0, 1]); }
        catch (IOException) { rejected = true; }
        Check(rejected && Group(manual.SelectRows([2, 0, 1]), 2, 0, 1),
              "手动多特典合包禁止拆分，整组选择仍按本篇命名");
        var recovered = await engine.IdentifyBatchAsync(files, null, default, previous: manual, retryUnknownOnly: true);
        Check(queries.SequenceEqual([b]) && Group(recovered, 1, 0, 2) && Group(recovered, 3),
              "恢复网络后只查未手动确认的编号，手动配对保持不变");
        queries.Clear();
        var allManual = manual.Adjust(3, PairAction.Independent).Adjust(0, PairAction.Independent);
        var switchedOnline = await engine.IdentifyBatchAsync(files, null, default, previous: allManual);
        Check(queries.SequenceEqual([gift, a, extra, b]) && Group(switchedOnline, 0) && Group(switchedOnline, 1, 2)
              && Group(switchedOnline.Adjust(0, PairAction.Reset), 1, 0, 2),
              "离线全手动后主动联网刷新每个 RJ，保留人工修改，恢复自动判断能直接采用最新官方结果");

        var auto = await engine.IdentifyBatchAsync(files, null, default);
        var unpaired = auto.Adjust(0, PairAction.Unpair);
        Check(Group(auto, 1, 0, 2) && Group(unpaired, 1, 2) && unpaired.ByRow[0].Error != null &&
              unpaired.ByRow[0].Rows.Length == 1, "解除一个特典只暂缓该特典，其他特典仍与原本篇合包");
        var single = unpaired.Adjust(0, PairAction.Independent);
        Check(Group(single, 0) && Group(single, 1, 2) && Group(single.Adjust(0, PairAction.Reset), 1, 0, 2),
              "解除后可明确独立打包，也可恢复原来的自动关系");
        var switched = unpaired.Adjust(0, PairAction.Assign, 3);
        Check(Group(switched, 3, 0) && Group(switched, 1, 2), "允许手动改配到另一本篇，覆盖官方自动判断");
        var duplicate = Copy(small, b + " 另一份.zip");
        var reordered = await engine.IdentifyBatchAsync([duplicate, mainB, mainA, bonus], null, default, previous: switched);
        Check(Group(reordered, 1, 3) && Group(reordered, 0) && Group(reordered, 2),
              "列表增删和重排后按原文件保留指定关系，不误配同 RJ 的另一本篇");
        var removed = await engine.IdentifyBatchAsync([duplicate, bonus, mainA], null, default, previous: reordered);
        Check(removed.ByRow[1].Error != null && removed.ByRow[1].Rows.Length == 1,
              "指定本篇被移除后特典暂缓，不自动转给同 RJ 副本或原自动匹配的本篇");

        online = false;
        var failed = await engine.IdentifyBatchAsync([bonus, mainA], null, default);
        Check(failed.ByRow.All(g => g.Error != null) &&
              Group(failed.Adjust(1, PairAction.Main).Adjust(0, PairAction.Assign, 1), 1, 0),
              "在线查询失败后可以直接手动分类配对");
        var incomplete = Copy(large, extra + ".7z.002");
        var broken = await engine.IdentifyBatchAsync([mainA, incomplete], null, default, offline: true);
        bool blocked;
        try
        {
            var forced = broken.Adjust(0, PairAction.Main).Adjust(1, PairAction.Assign, 0);
            blocked = forced.ByRow[1].Error?.Contains("卷") == true;
        }
        catch (IOException ex) { blocked = ex.Message.Contains("卷"); }
        Check(blocked && !Directory.Exists(output) && !File.Exists(new PasswordLedger(root).FilePath),
              "缺少首卷不能通过强行指定配对放行，调整阶段不建成品和密码表");

        queries.Clear();
        InputArchive[] noRj = [Copy(small, "资料.zip"), Copy(large, "正文.7z")];
        var local = await engine.IdentifyBatchAsync(noRj, null, default, offline: true);
        var pair = local.Adjust(1, PairAction.Main).Adjust(0, PairAction.Assign, 1);
        const string password = "local-test-only-987";
        var results = await engine.PackReviewedAsync(pair,
            new PackRequest(noRj, output, Password: password, FixedPassword: true), null, default);
        var expected = Path.Combine(output, "正文.7z");
        Check(queries.Count == 0 && Group(pair, 1, 0) && results.Count == 2 &&
              results.All(r => r.Result is { Count: 2, Skipped: false } saved && saved.OutputPath == expected) &&
              Directory.GetFiles(output, "*.7z").Single() == expected,
              "两个无 RJ 原包可离线指定本篇并以固定密码合成一个成品");
        var listing = await engine.Run7ZipAsync(["l", "-slt", "-ba", "-p" + password, "--", expected], null, default);
        var denied = await engine.Run7ZipAsync(["l", "-slt", "-ba", "-pwrong", "--", expected], null, default);
        Check(listing.ExitCode == 0 && noRj.All(input => listing.Output.Contains(input.Name)) &&
              denied.ExitCode != 0 && !denied.Output.Contains(noRj[0].Name),
              "手动配对的成品用固定密码能看到全组成员，错误密码看不到特典文件名");
        return passed;
    }
}
