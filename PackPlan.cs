namespace AutoPack;

public enum PairAction { Main, Bonus, Independent, Unpair, Assign, Reset }

// Keep local evidence even when the server is unreachable. Only classification errors
// can be overridden. File and volume errors remain attached to the source row.
internal sealed record RowFacts(string? Code, RjInfo? Info, string? QueryError, string? FileError);
internal sealed record PairEdit(PairAction Action, string? MainPath = null);

public sealed class PackPlan
{
    public IReadOnlyList<PackJob> Jobs { get; }
    public IReadOnlyList<RjInfo?> Identities { get; }
    public IReadOnlyList<PackGroup> Groups { get; }
    public IReadOnlyList<PackGroup> ByRow { get; }
    internal IReadOnlyList<RowFacts> Facts { get; }
    internal IReadOnlyList<PairEdit?> Edits { get; }
    public bool IsManual(int row) => Edits[row] != null;
    public string? LocalCode(int row) => Facts[row].Code;
    public bool NeedsLookup(int row) => !IsManual(row) && (Facts[row].QueryError != null || Facts[row].Info?.Kind == RjKind.Unknown);
    public bool CanRecheck => Enumerable.Range(0, Jobs.Count).Any(NeedsLookup);

    private PackPlan(IReadOnlyList<PackJob> jobs, IReadOnlyList<RowFacts> facts, IReadOnlyList<PairEdit?> edits,
        IReadOnlyList<RjInfo?> identities, IReadOnlyList<PackGroup> groups)
    {
        Jobs = jobs;
        Facts = facts;
        Edits = edits;
        Identities = identities;
        Groups = groups;
        var rows = new PackGroup[jobs.Count];
        foreach (var group in groups)
            foreach (int row in group.Rows) rows[row] = group;
        ByRow = rows;
    }

    private static RjInfo? Role(RowFacts fact, PairEdit? edit) => edit?.Action switch
    {
        PairAction.Independent => null,
        PairAction.Main => fact.Info?.Kind == RjKind.Main ? fact.Info : new(fact.Code ?? "", "", "", "", RjKind.Main),
        PairAction.Assign or PairAction.Unpair or PairAction.Bonus => new(fact.Code ?? "", "", "", "", RjKind.Bonus),
        _ => fact.Info
    };

    internal static PackPlan Create(IReadOnlyList<PackJob> jobs, RowFacts[] facts, PairEdit?[] edits)
    {
        var indices = Enumerable.Range(0, jobs.Count).ToArray();
        var infos = indices.Select(i => Role(facts[i], edits[i])).ToArray();
        var errors = indices.Select(i => edits[i] == null ? facts[i].QueryError : null).ToArray();
        var members = indices.Select(i => new List<int> { i }).ToArray();
        var mains = indices.Where(i => infos[i]?.Kind == RjKind.Main).ToArray();
        var mainPaths = mains.ToDictionary(i => jobs[i].Source.Path, StringComparer.OrdinalIgnoreCase);
        foreach (int i in indices)
        {
            if (infos[i] is not { Kind: RjKind.Bonus } bonus) continue;
            int main;
            if (edits[i] is { } edit)
            {
                if (edit.MainPath == null || !mainPaths.TryGetValue(edit.MainPath, out main))
                {
                    errors[i] = edit.MainPath != null ? "原指定本篇已变动，请重新指定本篇。"
                        : "尚未配对。请指定本篇，或选择独立打包。";
                    continue;
                }
            }
            else
            {
                var matches = mains.Where(m => RjLookup.Matches(bonus, infos[m]!)).Take(2).ToArray();
                if (matches.Length != 1)
                {
                    errors[i] = matches.Length == 0
                        ? $"{bonus.Code} 是特典，未找到对应本篇。请补充或手动指定本篇。"
                        : $"{bonus.Code} 匹配到多个本篇。请手动指定本篇。";
                    continue;
                }
                main = matches[0];
            }
            members[main].Add(i);
            members[i].Clear();
        }
        var groups = new List<PackGroup>();
        foreach (var rows in members.Where(x => x.Count != 0).OrderBy(x => x.Min()))
        {
            int main = rows[0];
            var job = new PackJob(rows.SelectMany(row => jobs[row].Inputs).ToArray())
            {
                MainRj = facts[main].Code,
                BonusCount = rows.Count - 1,
                BonusRjs = rows.Skip(1).Select(row => facts[row].Code).OfType<string>().ToArray()
            };
            string? error = rows.Select(i => facts[i].FileError).FirstOrDefault(x => x != null) ?? errors[main];
            groups.Add(new(job, rows.ToArray(), error));
        }
        return new(jobs, facts, edits, infos, groups);
    }

    // Manual edits never trigger a network request or split a multi-volume source.
    public PackPlan Adjust(int row, PairAction action, int? mainRow = null)
    {
        if ((uint)row >= Jobs.Count) throw new ArgumentOutOfRangeException(nameof(row));
        var edits = Edits.ToArray();
        var current = ByRow[row];
        bool wasMain = current.Rows[0] == row && current.Rows.Length > 1;
        if (wasMain && action is PairAction.Unpair or PairAction.Bonus or PairAction.Assign or PairAction.Independent)
        {
            foreach (int child in current.Rows.Skip(1)) edits[child] = new(PairAction.Unpair);
            if (action == PairAction.Unpair) action = PairAction.Main;
        }
        if (action == PairAction.Assign)
        {
            if (mainRow is not int main || (uint)main >= Jobs.Count || main == row || Identities[main]?.Kind != RjKind.Main)
                throw new IOException("请选择另一个已标记为本篇的原包。");
            // Pin the selected main too. Rechecking unknown rows cannot reclassify it.
            edits[main] = new(PairAction.Main);
            edits[row] = new(PairAction.Assign, Jobs[main].Source.Path);
        }
        else
        {
            if (action == PairAction.Unpair && Identities[row]?.Kind != RjKind.Bonus)
                throw new IOException("该原包没有可解除的配对。");
            edits[row] = action == PairAction.Reset ? null : new(action);
        }
        return Create(Jobs, Facts.ToArray(), edits);
    }

    // Keep exactly the reviewed groups and their main/bonus order, including on retry.
    public PackPlan SelectRows(int[] rows)
    {
        var map = rows.Select((row, index) => (row, index)).ToDictionary(x => x.row, x => x.index);
        var groups = new List<PackGroup>();
        foreach (var group in Groups)
        {
            if (!group.Rows.Any(map.ContainsKey)) continue;
            if (!group.Rows.All(map.ContainsKey)) throw new IOException("请按已确认的整组配对处理，不能拆开本篇与特典。");
            groups.Add(group with { Rows = group.Rows.Select(row => map[row]).ToArray() });
        }
        return new(rows.Select(i => Jobs[i]).ToArray(), rows.Select(i => Facts[i]).ToArray(),
            rows.Select(i => Edits[i]).ToArray(), rows.Select(i => Identities[i]).ToArray(), groups);
    }
}
