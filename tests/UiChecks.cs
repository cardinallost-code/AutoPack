using AutoPack;
using System.Reflection;

internal static class UiChecks
{
    private const string BonusCode = "RJ01889992";

    private static Task<RjInfo> Lookup(string code, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult(code == BonusCode
            ? new RjInfo(code, "【早期購入特典】测试本篇", "RG1", "「测试本篇」の早期購入特典です。", RjKind.Bonus)
            : new RjInfo(code, "测试本篇", "RG1", "", RjKind.Main));
    }

    public static Task Run(string targetRoot, string outputDirectory, string[] fixtures, bool live = false)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                var isolatedRoot = Directory.CreateDirectory(Path.Combine(outputDirectory, "ui-app")).FullName;
                // Old installations can still have the former automatic-start setting enabled.
                File.WriteAllText(Path.Combine(isolatedRoot, "settings.json"), """{"AutoStart":true}""");
                int lookups = 0;
                using var form = new MainForm([], isolatedRoot, (code, token) =>
                {
                    Interlocked.Increment(ref lookups);
                    return Lookup(code, token);
                });
                form.ShowInTaskbar = false;
                form.StartPosition = FormStartPosition.Manual;
                form.Location = new Point(-3000, 0);
                Exception? failure = null;
                form.Shown += async (_, _) =>
                {
                    try
                    {
                        await Exercise(form, outputDirectory, fixtures, () => Volatile.Read(ref lookups));
                        if (live) await LiveConnection(form, targetRoot, outputDirectory);
                    }
                    catch (Exception e) { failure = e; }
                    finally { form.Close(); }
                };
                Application.Run(form);
                if (failure != null) done.SetException(failure);
                else done.SetResult();
            }
            catch (Exception e) { done.SetException(e); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static async Task Exercise(MainForm form, string directory, string[] fixtures, Func<int> lookupCount)
    {
        var list = Field<ListView>(form, "list");
        var identify = Field<Button>(form, "identify");
        var start = Field<Button>(form, "start");
        var retry = Field<Button>(form, "retry");
        var stop = Field<Button>(form, "stop");
        var output = Field<TextBox>(form, "output");
        string config = Path.Combine(directory, "ui-app");
        var log = Field<RichTextBox>(form, "log");
        var status = Field<Label>(form, "statusLabel");
        const string manualPassword = "ui-test-only 密码 #17";
        int plannedLookups = -1;

        // Each scenario owns its sources, except when deliberately testing repeat drops.
        string Source(string scenario, int index, string? name = null)
        {
            string folder = Directory.CreateDirectory(Path.Combine(directory, "ui-sources", scenario)).FullName;
            string copy = Path.Combine(folder, name ?? Path.GetFileName(fixtures[index]));
            File.Copy(fixtures[index], copy);
            return copy;
        }

        async Task SelectRow(int index)
        {
            list.SelectedIndices.Clear();
            list.Items[index].Selected = true;
            await Task.Yield();
        }

        static (string Path, long Size, DateTime Modified)[] LogSnapshot(string root) =>
            Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(path => Path.GetExtension(path) is ".log" or ".tsv")
                .Order().Select(path => (path, new FileInfo(path).Length, File.GetLastWriteTimeUtc(path))).ToArray();

        string[] Column(int index) => list.Items.Cast<ListViewItem>().Select(row => row.SubItems[index].Text).ToArray();

        async Task DropAndWait(string[] added, params string[] expected)
        {
            int calls = lookupCount();
            string previousLog = log.Text;
            var previousFiles = LogSnapshot(config);
            Drop(form, added);
            // Keep pumping WinForms messages past the old 2.2-second timer.
            await Task.Delay(2600);
            if (!identify.Enabled || start.Enabled || stop.Enabled ||
                !Column(0).SequenceEqual(expected.Select(Path.GetFileName)) || Column(2).Any(text => text != "等待"))
                throw new Exception("Dropped archives did not stay queued for identification: " + status.Text);
            if (lookupCount() != calls || Directory.Exists(output.Text) || (log.TextLength != 0 && log.Text != previousLog) ||
                !LogSnapshot(config).SequenceEqual(previousFiles))
                throw new Exception("Lookup, output or logging started before clicking 识别");
        }

        async Task WaitForIdle()
        {
            var deadline = DateTime.UtcNow.AddSeconds(30);
            // Stop is disabled immediately on click, before the operation unwinds.
            while (stop.Enabled || Field<CancellationTokenSource?>(form, "cancellation") != null)
            {
                if (DateTime.UtcNow >= deadline)
                    throw new TimeoutException($"UI stalled: {status.Text} ({string.Join(", ", Column(2))})");
                await Task.Delay(20);
            }
        }

        async Task Identify(bool deferred = false, bool waitAfter = false)
        {
            if (!identify.Enabled || start.Enabled || stop.Enabled)
                throw new Exception("Identification must be available before packing a new selection");
            var previousFiles = LogSnapshot(config);
            identify.PerformClick();
            await WaitForIdle();
            plannedLookups = lookupCount();
            if (waitAfter) await Task.Delay(2600);
            string expected = deferred ? "暂缓" : "待打包";
            if (list.Items.Count == 0 || Column(2).Any(text => text != expected) || start.Enabled == deferred ||
                (!deferred && start.Text != "立即打包"))
                throw new Exception($"Expected {expected} after identification: {status.Text} ({string.Join(", ", Column(2))})");
            if (stop.Enabled || lookupCount() != plannedLookups || Directory.Exists(output.Text) ||
                !LogSnapshot(config).SequenceEqual(previousFiles))
                throw new Exception("Identification started processing or persisted output, logs or passwords");
        }

        async Task CheckResults(string[] states, params string[] originals)
        {
            await WaitForIdle();
            if (!Column(2).SequenceEqual(states))
                throw new Exception($"Unexpected UI results: {status.Text} ({string.Join(", ", Column(2))})");
            if (lookupCount() != plannedLookups)
                throw new Exception("Packing, retry or resume repeated the lookup instead of using the displayed plan");
            int failures = states.Count(s => s == "失败");
            if (!status.Text.Contains($"成功 {states.Length - failures}") || !status.Text.Contains($"失败 {failures}"))
                throw new Exception("Wrong UI summary: " + status.Text);
            if (start.Enabled || (retry.Visible && retry.Enabled) != (failures > 0))
                throw new Exception("Only failed rows should be eligible for another attempt");
            int finalProgress = states[^1] == "失败" ? 0 : 100;
            if (Field<ProgressBar>(form, "batchProgress").Value != 100 || Field<ProgressBar>(form, "progress").Value != finalProgress)
                throw new Exception("UI progress incomplete");
            var expected = originals.Select(path => Path.GetFileNameWithoutExtension(path) + ".7z").Order().ToArray();
            var actual = (Directory.Exists(output.Text) ? Directory.GetFiles(output.Text, "*.7z") : []).Select(Path.GetFileName).Order();
            if (!actual.SequenceEqual(expected)) throw new Exception("Unexpected UI output filenames");
            if (log.Text.Contains("rj01880001") || log.Text.Contains(manualPassword)) throw new Exception("Password leaked to GUI log");
        }

        await Task.Yield();
        var mode = Field<ComboBox>(form, "passwordMode");
        var password = Field<TextBox>(form, "password");
        const string fixedValue = "ui-fixed-test 临时 419";
        Capture(form, Path.Combine(directory, "ui-empty.png"));
        output.Text = Path.Combine(directory, "ui-result");
        string[] independent = [Source("independent", 0), Source("independent", 1)];
        await DropAndWait(independent, independent);
        await Identify();
        if (!Column(3).SequenceEqual(["本篇", "普通"])) throw new Exception("Wrong independent archive roles");
        foreach (var index in new[] { 1, 0 })
        {
            await SelectRow(index);
            if (!Field<Label>(form, "sourceLabel").Text.Contains(Path.GetFileName(fixtures[index])) ||
                !Field<Label>(form, "nameLabel").Text.Contains(Path.GetFileNameWithoutExtension(fixtures[index]) + ".7z"))
                throw new Exception("UI preview does not follow the selected archive");
        }
        var originalSize = form.Size;
        form.Size = form.MinimumSize;
        await Task.Yield();
        Capture(form, Path.Combine(directory, "ui-minimum.png"));
        if (Field<Label>(form, "ruleLabel").Height < 40) throw new Exception("UI password rule clipped at minimum size");
        form.Size = originalSize;
        mode.SelectedIndex = 2;
        password.Text = fixedValue;
        start.PerformClick();
        await CheckResults(["成功", "成功"], independent);
        mode.SelectedIndex = 0;
        if (password.Enabled || password.Text.Length != 0) throw new Exception("Fixed input leaked to auto mode");
        await Task.Delay(500); // Let the Windows progress controls finish their animation before capturing.
        Capture(form, Path.Combine(directory, "ui-complete.png"));

        // Single archives also require identification and a separate packing click.
        output.Text = Path.Combine(directory, "ui-single");
        string single = Source("single", 1, "RJ01889995.zip");
        int beforeSingle = lookupCount();
        await DropAndWait([single], single);
        await Identify();
        if (lookupCount() != beforeSingle + 1) throw new Exception("The queued RJ was not looked up during identification");
        start.PerformClick();
        await CheckResults(["成功"], single);

        output.Text = Path.Combine(directory, "ui-repeat");
        Drop(form, [single]);
        await Identify();
        start.PerformClick();
        await CheckResults(["已跳过"]);

        // The encrypted input has an identifiable RJ but needs a fixed password.
        // Recognition must succeed before the first password check at pack time.
        output.Text = Path.Combine(directory, "ui-partial");
        string valid = Source("partial", 1, "RJ01889990.zip");
        string needsPassword = Source("partial", 0, "RJ01889993 需要密码.7z");
        Drop(form, [needsPassword, valid]);
        await Identify();
        await SelectRow(0);
        start.PerformClick();
        await CheckResults(["失败", "成功"], valid);
        if (Field<Label>(form, "ruleTitle").Text != "失败原因" || Field<Label>(form, "nameLabel").Text != "未生成成品")
            throw new Exception("Selected failure is missing its explanation");
        await Task.Delay(500);
        Capture(form, Path.Combine(directory, "ui-partial.png"));

        string saved = Directory.GetFiles(output.Text, "*.7z").Single();
        var before = File.ReadAllBytes(saved);
        var savedAt = File.GetLastWriteTimeUtc(saved);
        File.WriteAllText(Path.Combine(config, "解压密码.txt"), "rj01880001");
        retry.PerformClick();
        await CheckResults(["成功", "成功"], needsPassword, valid);
        if (savedAt != File.GetLastWriteTimeUtc(saved) || !before.SequenceEqual(File.ReadAllBytes(saved)))
            throw new Exception("Retry changed an earlier successful result");
        if (Field<Label>(form, "nameLabel").Text != Path.GetFileName(needsPassword))
            throw new Exception("Retry did not update the failed row preview");

        output.Text = Path.Combine(directory, "ui-resume");
        string pending = Source("resume", 1, "RJ01889996.zip");
        Drop(form, [pending]);
        await Identify();
        start.PerformClick();
        stop.PerformClick();
        var timeout = DateTime.UtcNow.AddSeconds(10);
        while (!start.Enabled && DateTime.UtcNow < timeout) await Task.Delay(20);
        if (!start.Enabled || !start.Text.Contains("继续") || list.Items[0].SubItems[2].Text != "未完成")
            throw new Exception("Stopped batch did not offer to continue unfinished rows");
        start.PerformClick();
        await CheckResults(["成功"], pending);

        output.Text = Path.Combine(directory, "ui-pair");
        string bonus = Source("pair", 1, BonusCode + ".zip");
        string main = Source("pair", 0);
        string[] pair = [bonus, main];
        int beforePair = lookupCount();
        await DropAndWait([bonus], bonus);
        await Identify(deferred: true);
        if (lookupCount() != beforePair + 1 || Column(3).Single() != "特典")
            throw new Exception("An unmatched bonus was not identified and held for its main work");
        Capture(form, Path.Combine(directory, "ui-unmatched.png"));
        await DropAndWait([main], pair);
        Capture(form, Path.Combine(directory, "ui-pair-queued.png"));
        await Identify(waitAfter: true);
        if (lookupCount() < beforePair + 2 || !Column(3).SequenceEqual(["特典", "本篇"]) ||
            Column(4).Any(text => !text.Contains("RJ01880001")))
            throw new Exception("The displayed pairing does not identify the main work on both rows");
        await SelectRow(0);
        if (Field<Label>(form, "nameLabel").Text != Path.GetFileName(main))
            throw new Exception("The selected bonus does not preview its main archive before packing");
        var pairText = Field<Label>(form, "ruleLabel").Text;
        if (!pairText.Contains(BonusCode) || !pairText.Contains("RJ01880001"))
            throw new Exception("Pair preview should show both RJ codes");
        Capture(form, Path.Combine(directory, "ui-pair-identified.png"));
        start.PerformClick();
        await CheckResults(["成功", "成功"], main);
        for (int index = 0; index < pair.Length; index++)
        {
            await SelectRow(index);
            if (!list.Items[index].Text.Contains(Path.GetFileName(pair[index])) ||
                Field<Label>(form, "nameLabel").Text != Path.GetFileNameWithoutExtension(main) + ".7z")
                throw new Exception("A paired row lost its source order or did not point to the main archive");
        }
        await Task.Delay(500);
        Capture(form, Path.Combine(directory, "ui-pair.png"));

        // One row represents a whole volume set, including when the parts arrive out of order.
        var volumes = Directory.GetFiles(directory, "RJ01880009.7z.*").OrderDescending().ToArray();
        output.Text = Path.Combine(directory, "ui-volumes");
        string standalone = Source("volumes", 1);
        Drop(form, [volumes[0], standalone, .. volumes.Skip(1)]);
        if (list.Items.Count != 2 || !list.Items[0].Text.Contains(".001") || !list.Items[0].Text.Contains("卷"))
            throw new Exception("UI did not group volumes by first volume");
        await Identify();
        await SelectRow(0);
        var remove = typeof(MainForm).GetMethod("RemoveSelected", BindingFlags.NonPublic | BindingFlags.Instance)!;
        remove.Invoke(form, null);
        if (list.Items.Count != 1 || list.Items[0].Text != Path.GetFileName(fixtures[1]))
            throw new Exception("UI failed to remove the entire volume set");
        await Identify();
        mode.SelectedIndex = 2;
        if (password.Text != fixedValue) throw new Exception("Fixed password was lost during this session");
        start.PerformClick();
        await CheckResults(["成功"], standalone);

        output.Text = Path.Combine(directory, "ui-manual");
        Field<ComboBox>(form, "passwordMode").SelectedIndex = 1;
        Field<TextBox>(form, "password").Text = manualPassword;
        string[] manual = [Source("manual", 0), Source("manual", 1)];
        Drop(form, manual);
        await Identify();
        start.PerformClick();
        await CheckResults(["成功", "成功"], manual);

        // No output may be committed without a password. Retry only the held row.
        output.Text = Path.Combine(directory, "ui-no-password");
        mode.SelectedIndex = 0;
        string plain = Source("no-password", 1);
        Drop(form, [plain]);
        await Identify();
        var noNet = Field<Button>(form, "offline");
        noNet.PerformClick();
        await WaitForIdle();
        if (!noNet.Enabled || noNet.Text != "切回联网") throw new Exception("No RJ prevented switching back");
        start.PerformClick();
        await WaitForIdle();
        if (Column(2).Single() != "暂缓" || Directory.Exists(output.Text) || !retry.Enabled)
            throw new Exception("Missing password not held for retry");
        mode.SelectedIndex = 2;
        retry.PerformClick();
        await CheckResults(["成功"], plain);
        noNet.PerformClick();
        await WaitForIdle();
        if (noNet.Text != "离线识别" || start.Enabled || Column(2).Single() != "成功" || lookupCount() != plannedLookups)
            throw new Exception("Switching back after completing offline batch reopened completed jobs");

        output.Text = Path.Combine(directory, "ui-offline");
        string[] local = [Source("local", 1, BonusCode + ".zip"), Source("local", 0),
                          Source("local", 1, "RJ01889996.zip")];
        int callsBeforeLocal = lookupCount();
        Drop(form, local);
        var recheck = Field<Button>(form, "recheck");
        var adjust = Field<Button>(form, "adjust");
        var menu = Field<ContextMenuStrip>(form, "pairMenu");
        if (adjust.Enabled || !noNet.Enabled) throw new Exception("Offline identification was not available");
        noNet.PerformClick();
        await WaitForIdle();
        if (lookupCount() != callsBeforeLocal || !recheck.Enabled || start.Enabled || !adjust.Enabled)
            throw new Exception("Offline recognition went online or did not allow manual adjustments");
        async Task Choose(int index, string command, int? target = null)
        {
            await SelectRow(index);
            var e = new System.ComponentModel.CancelEventArgs();
            typeof(ToolStripDropDown).GetMethod("OnOpening", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(menu, [e]);
            if (e.Cancel || menu.Items[command] is not ToolStripMenuItem action || !action.Enabled)
                throw new Exception("Pair menu command unavailable: " + command);
            if (target is int m)
                action = action.DropDownItems.Cast<ToolStripMenuItem>().Single(t => t.Tag is int i && i == m);
            action.PerformClick();
            await Task.Yield();
        }
        await Choose(1, "Main");
        await Choose(0, "Bonus");
        await Choose(0, "Assign", 1);
        if (Column(4)[0] != "RJ01880001" || !Column(3)[0].Contains("手动") || !start.Enabled ||
            !recheck.Enabled || lookupCount() != callsBeforeLocal || Directory.Exists(output.Text))
            throw new Exception("Failed to pair local archives without network or packing side effects");
        await Choose(0, "Unpair");
        if (Column(2)[0] != "暂缓" || Column(4)[1] != "独立打包") throw new Exception("Failed to dissolve pair");
        await Choose(0, "Independent");
        if (Column(4)[0] != "独立打包") throw new Exception("Independent action did not clear the pair");
        await Choose(0, "Reset");
        if (Column(2)[0] != "暂缓") throw new Exception("Reset did not restore offline classification");
        await Choose(0, "Assign", 1);
        recheck.PerformClick();
        await WaitForIdle();
        plannedLookups = lookupCount();
        if (plannedLookups != callsBeforeLocal + 1 || recheck.Enabled || Column(4)[0] != "RJ01880001" ||
            Column(3)[2] != "本篇" || !Column(3)[0].Contains("手动"))
            throw new Exception("Recheck should preserve manual edits and only query the unknown row");
        await Choose(0, "Assign", 2);
        if (Column(4)[0] != "RJ01889996" || Column(4)[1] != "独立打包") throw new Exception("Changing main failed");
        await Choose(0, "Assign", 1);
        await Choose(2, "Independent");
        if (noNet.Text != "离线识别") throw new Exception("Unknown-only online recheck left stale mode");
        noNet.PerformClick();
        await WaitForIdle();
        var modeLabel = Field<Label>(form, "countLabel");
        if (noNet.Text != "切回联网" || !noNet.Enabled || recheck.Enabled || identify.Text != "重读本地" ||
            !modeLabel.Text.Contains("离线识别") || lookupCount() != plannedLookups)
            throw new Exception("All-manual offline selection has no explicit online switch");
        identify.PerformClick();
        await WaitForIdle();
        if (lookupCount() != plannedLookups || !noNet.Enabled || noNet.Text != "切回联网")
            throw new Exception("Local refresh contacted the network or lost online switch");
        Capture(form, Path.Combine(directory, "ui-switch-offline.png"));
        noNet.PerformClick();
        stop.PerformClick();
        await WaitForIdle();
        if (!noNet.Enabled || noNet.Text != "切回联网" || Column(4)[0] != "RJ01880001" ||
            !Column(3).All(t => t.Contains("手动")) || !start.Enabled || !Column(2).All(t => t == "待打包"))
            throw new Exception($"Cancelled switch: {status.Text}, {noNet.Text}/{noNet.Enabled}, {string.Join(",", Column(2))}");
        int beforeSwitch = lookupCount();
        noNet.PerformClick();
        await WaitForIdle();
        plannedLookups = lookupCount();
        if (plannedLookups != beforeSwitch + 3 || noNet.Text != "离线识别" || !modeLabel.Text.Contains("联网识别") ||
            !Column(3).All(t => t.Contains("手动")) || Column(4)[0] != "RJ01880001" || Directory.Exists(output.Text))
            throw new Exception("Full switch failed to refresh all RJ numbers and preserve manual assignment");
        await Choose(0, "Reset");
        if (Column(3)[0] != "特典" || Column(4)[0] != "RJ01880001" || lookupCount() != plannedLookups)
            throw new Exception("Restoring automatic pairing after switch requires another lookup");
        Capture(form, Path.Combine(directory, "ui-adjusted.png"));
        start.PerformClick();
        await CheckResults(["成功","成功","成功"], local[1], local[2]);
        if (adjust.Enabled || log.Text.Contains(fixedValue)) throw new Exception("A finished group stayed editable or leaked the password");

        // Exercise the actual modal save path in an isolated settings directory.
        Exception? dialogError = null;
        form.BeginInvoke(() =>
        {
            var dialog = Application.OpenForms.OfType<ProxyDialog>().Single();
            try
            {
                var getMode = (ComboBox)dialog.Controls.Find("mode", true).Single();
                var address = (TextBox)dialog.Controls.Find("address", true).Single();
                var save = (Button)dialog.Controls.Find("save", true).Single();
                getMode.SelectedIndex = 1;
                if (address.Enabled) throw new Exception("Direct mode did not disable custom proxy field");
                getMode.SelectedIndex = 2;
                address.Text = "http://example.invalid:1080";
                save.PerformClick();
                if (dialog.DialogResult == DialogResult.OK) throw new Exception("A nonlocal proxy was accepted");
                address.Text = "socks5://127.0.0.1:1080";
                Capture(dialog, Path.Combine(directory, "ui-proxy.png"));
                save.PerformClick();
            }
            catch (Exception e) { dialogError = e; dialog.Close(); }
        });
        Field<Button>(form, "configureProxy").PerformClick();
        if (dialogError != null) throw dialogError;
        using (var reopened = new MainForm([], config, Lookup))
        {
            var restored = Field<UserSettings>(reopened, "settings");
            if (restored.Proxy != new ProxySettings("custom", "socks5://127.0.0.1:1080") ||
                Field<ComboBox>(reopened, "passwordMode").SelectedIndex != 0 || Field<TextBox>(reopened, "password").Text != "")
                throw new Exception("Proxy should persist, fixed password and mode should not");
            Field<ComboBox>(reopened, "passwordMode").SelectedIndex = 2;
            if (Field<TextBox>(reopened, "password").Text.Length != 0) throw new Exception("Fixed password restored after restart");
        }

        output.Text = Path.Combine(directory, "ui-incomplete");
        Drop(form, [volumes[0]]);
        await Identify(deferred: true);
        noNet.PerformClick();
        await WaitForIdle();
        noNet.PerformClick();
        await WaitForIdle();
        if (start.Enabled || noNet.Text != "离线识别" || Column(2).Single() != "暂缓")
            throw new Exception("Switching to online bypassed missing-volume protection");

        string record = File.ReadAllText(Path.Combine(config, "密码记录", "打包密码.tsv"));
        if (!record.Contains("rj01880001") || !record.Contains(manualPassword) || !record.Contains(fixedValue))
            throw new Exception("Missing inherited or manual password in isolated password records");
        var settings = File.ReadAllText(Path.Combine(config, "settings.json"));
        if (settings.Contains("ui-test-only") || settings.Contains("rj01880001") || settings.Contains("ui-fixed-test") ||
            Directory.GetFiles(Path.Combine(config, "logs"), "*.log").Select(File.ReadAllText)
                .Any(text => text.Contains("rj01880001") || text.Contains(manualPassword) || text.Contains(fixedValue)))
            throw new Exception("Password persisted in test settings or log files");
    }

    private static async Task LiveConnection(MainForm form, string root, string directory)
    {
        using var dialog = new ProxyDialog(root, new ProxySettings())
        {
            StartPosition = FormStartPosition.Manual, Location = new Point(-3000, 0)
        };
        dialog.Show(form);
        var test = (Button)dialog.Controls.Find("test", true).Single();
        var status = (Label)dialog.Controls.Find("status", true).Single();
        test.PerformClick();
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (test.Text == "停止测试" && DateTime.UtcNow < deadline) await Task.Delay(20);
        Capture(dialog, Path.Combine(directory, "ui-proxy-connected.png"));
        if (!status.Text.Contains("连接成功")) throw new Exception("代理测试连接失败 " + status.Text);
        dialog.Close();
    }

    private static T Field<T>(MainForm form, string name) => (T)typeof(MainForm).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(form)!;
    private static void Drop(MainForm form, string[] paths)
    {
        var data = new DataObject(DataFormats.FileDrop, paths);
        typeof(Control).GetMethod("OnDragDrop", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(form, [new DragEventArgs(data, 0, 0, 0, DragDropEffects.Copy, DragDropEffects.Copy)]);
    }
    private static void Capture(Form form, string file)
    {
        using var bitmap = new Bitmap(form.Width, form.Height);
        form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
        bitmap.Save(file);
    }
}
