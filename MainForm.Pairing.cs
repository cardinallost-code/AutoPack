namespace AutoPack;

public sealed partial class MainForm
{
    private readonly Button offline = new();
    private readonly Button recheck = new();
    private readonly Button configureProxy = new();
    private readonly Button adjust = new();
    private readonly ContextMenuStrip pairMenu = new();
    private PackPlan? lastReview;
    private bool localMode;
    private bool CanAdjust => !Busy && !completed && plan != null && list.SelectedIndices.Count == 1;
    private int previousMode;
    private string manualInput = "", fixedInput = "";

    private void ChangePasswordMode()
    {
        // Session-only values. Keep the manual candidate separate from the fixed output password.
        if (previousMode == 1) manualInput = password.Text;
        if (previousMode == 2) fixedInput = password.Text;
        previousMode = passwordMode.SelectedIndex;
        showPassword.Checked = false;
        password.Text = previousMode switch { 1 => manualInput, 2 => fixedInput, _ => "" };
        password.PlaceholderText = previousMode switch
        {
            1 => "输入手动密码",
            2 => "固定外层密码，重启后清空",
            _ => "手动或固定模式可填写"
        };
        password.Enabled = !Busy && previousMode > 0;
        UpdatePreview();
    }

    private void StyleButton(Button button, string text, int width = 106)
    {
        button.Text = text;
        button.Size = new Size(width, 36);
        button.FlatStyle = FlatStyle.Flat;
        button.BackColor = Color.White;
        button.ForeColor = accent;
        button.FlatAppearance.BorderColor = Color.FromArgb(180, 207, 198);
        button.Margin = new Padding(0, 0, 10, 0);
        button.Cursor = Cursors.Hand;
    }

    private void AddNetworkButtons(Panel header)
    {
        var tools = new FlowLayoutPanel
        {
            Dock = DockStyle.Right, Width = 373, Padding = new Padding(0, 6, 0, 0),
            WrapContents = false, FlowDirection = FlowDirection.RightToLeft
        };
        StyleButton(offline, "离线识别");
        StyleButton(recheck, "重查未识别", 120);
        StyleButton(configureProxy, "代理设置");
        configureProxy.Margin = Padding.Empty;
        configureProxy.Click += (_, _) =>
        {
            using var dialog = new ProxyDialog(root, settings.Proxy ?? new());
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            settings.Proxy = dialog.Settings;
            string mode = settings.Proxy.Mode switch { "direct" => "直连", "custom" => "本地代理", _ => "自动代理" };
            statusLabel.Text = SaveSettings()
                ? $"网络设置已保存（{mode}）。" + (plan?.CanRecheck == true ? "点击“重查未识别”继续。" : "")
                : $"已切换至{mode}，设置文件写入失败，本次运行仍然有效。";
        };
        offline.Click += async (_, _) =>
        {
            if (localMode && !identify.Enabled)
            {
                // An already packed or stopped batch must not be reopened for packing.
                localMode = false;
                UpdateActions();
                statusLabel.Text = "已切回联网，保留本批打包结果。";
                return;
            }
            await Identify(localOnly: !localMode);
        };
        recheck.Click += async (_, _) => await Identify(retryUnknown: true);
        tools.Controls.AddRange([configureProxy, recheck, offline]);
        header.Controls.Add(tools);
        tools.BringToFront();
    }

    private void ConfigurePairMenu()
    {
        StyleButton(adjust, "调整配对 ▾", 111);
        list.ContextMenuStrip = pairMenu;
        pairMenu.ShowImageMargin = false;
        pairMenu.Opening += (_, e) =>
        {
            e.Cancel = !CanAdjust;
            if (!e.Cancel) PopulatePairMenu();
        };
        list.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var hit = list.GetItemAt(e.X, e.Y);
            list.SelectedIndices.Clear();
            if (hit != null) hit.Selected = true;
        };
        list.SelectedIndexChanged += (_, _) => adjust.Enabled = CanAdjust;
        adjust.Click += (_, _) => pairMenu.Show(adjust, new Point(0, adjust.Height));
        FormClosed += (_, _) => pairMenu.Dispose();
    }

    private void PopulatePairMenu()
    {
        if (!CanAdjust || plan == null) return;
        var oldCommands = pairMenu.Items.Cast<ToolStripItem>().ToArray();
        pairMenu.Items.Clear();
        foreach (var command in oldCommands) command.Dispose();
        int row = PreviewIndex;
        var group = plan.ByRow[row];
        bool paired = group.Rows.Length > 1;
        bool isMain = paired && group.Rows[0] == row;
        void Add(string title, PairAction action, bool enabled = true)
        {
            var command = new ToolStripMenuItem(title) { Enabled = enabled, Name = action.ToString() };
            command.Click += (_, _) => AdjustPair(row, action);
            pairMenu.Items.Add(command);
        }

        var choose = new ToolStripMenuItem("指定或更换本篇") { Name = "Assign" };
        foreach (int other in Enumerable.Range(0, jobs.Count).Where(i => i != row && plan.Identities[i]?.Kind == RjKind.Main))
        {
            var source = jobs[other].Source;
            string id = plan.LocalCode(other) ?? "无 RJ";
            var item = new ToolStripMenuItem($"{other + 1}.  {id}    {source.Name.Replace("&", "&&")}")
            {
                ToolTipText = source.Path, Checked = paired && group.Rows[0] == other, Tag = other
            };
            item.Click += (_, _) => AdjustPair(row, PairAction.Assign, other);
            choose.DropDownItems.Add(item);
        }
        if (choose.DropDownItems.Count == 0)
            choose.DropDownItems.Add(new ToolStripMenuItem("请先将另一个原包设为本篇") { Enabled = false });
        pairMenu.Items.Add(choose);
        Add(isMain ? "解除全部特典配对" : "解除配对", PairAction.Unpair, paired);
        pairMenu.Items.Add(new ToolStripSeparator());
        Add("设为本篇", PairAction.Main);
        Add("设为特典（待配对）", PairAction.Bonus);
        Add("独立打包（普通包）", PairAction.Independent);
        pairMenu.Items.Add(new ToolStripSeparator());
        Add("恢复自动判断", PairAction.Reset, plan.IsManual(row));
    }

    private void AdjustPair(int row, PairAction action, int? main = null)
    {
        if (!CanAdjust || plan == null || row != PreviewIndex) return;
        try
        {
            plan = plan.Adjust(row, action, main);
            ShowPlan(plan);
            UpdateBatchMeter();
            UpdateActions();
        }
        catch (IOException e) { statusLabel.Text = e.Message; }
    }
}
