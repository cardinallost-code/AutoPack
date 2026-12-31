using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AutoPack;

public sealed class UserSettings
{
    public string OutputDirectory { get; set; } = "";
    public int Compression { get; set; }
    public string SevenZipPath { get; set; } = "";
    public ProxySettings Proxy { get; set; } = new();
}

public sealed partial class MainForm : Form
{
    private readonly Color ink = Color.FromArgb(30, 46, 53);
    private readonly Color muted = Color.FromArgb(100, 116, 125);
    private readonly Color accent = Color.FromArgb(23, 119, 102);
    private readonly List<InputArchive> inputs = [];
    private IReadOnlyList<PackJob> jobs = [];
    private PackPlan? plan;
    private PackOutcome?[] outcomes = [];
    private readonly ListView list = new();
    private readonly Label countLabel = new();
    private readonly Label sourceLabel = new();
    private readonly Label nameLabel = new();
    private readonly Label ruleTitle = new();
    private readonly Label ruleLabel = new();
    private readonly Label statusLabel = new();
    private readonly Label dropHint = new();
    private readonly TextBox output = new();
    private readonly TextBox password = new();
    private readonly ComboBox passwordMode = new();
    private readonly ComboBox compression = new();
    private readonly CheckBox showPassword = new();
    private readonly RichTextBox log = new();
    private readonly ProgressBar progress = new();
    private readonly ProgressBar batchProgress = new();
    private readonly Label batchLabel = new();
    private readonly Button identify = new();
    private readonly Button start = new();
    private readonly Button retry = new();
    private readonly Button stop = new();
    private readonly Button openOutput = new();
    private readonly List<Control> editable = [];
    private readonly string root;
    private readonly Func<string, CancellationToken, Task<RjInfo>>? lookup;
    private readonly UserSettings settings;
    private CancellationTokenSource? cancellation;
    private bool completed;
    private bool closeAfterCancel;
    private string? logPath;
    private string lastProgressMessage = "";
    private int succeeded;
    private int failed;
    private bool Busy => cancellation != null;

    public MainForm(string[] paths, string? applicationRoot = null, Func<string, CancellationToken, Task<RjInfo>>? lookup = null)
    {
        root = applicationRoot ?? FindRoot();
        this.lookup = lookup;
        settings = LoadSettings();
        Text = "自动打包 · 本篇与特典";
        Font = new Font("Microsoft YaHei UI", 10F);
        BackColor = Color.FromArgb(243, 247, 246);
        ForeColor = ink;
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(1160, 830);
        MinimumSize = new Size(1000, 850);
        StartPosition = FormStartPosition.CenterScreen;
        Icon = SystemIcons.Application;
        BuildLayout();
        WireDrop(this);
        FormClosing += OnClosing;
        Shown += (_, _) => { if (paths.Length > 0) AddPaths(paths); };
        RefreshJobs();
    }

    private static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "AutoPack.csproj"))) return directory.FullName;
            directory = directory.Parent;
        }
        return AppContext.BaseDirectory;
    }

    private UserSettings LoadSettings()
    {
        try { return JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(Path.Combine(root, "settings.json"))) ?? new(); }
        catch { return new(); }
    }

    private bool SaveSettings()
    {
        settings.OutputDirectory = output.Text.Trim();
        settings.Compression = compression.SelectedIndex == 1 ? 1 : 0;
        try
        {
            File.WriteAllText(Path.Combine(root, "settings.json"), JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }), Encoding.UTF8);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    private Label LabelText(string text, float size = 10, bool bold = false, Color? color = null)
        => new() { Text = text, AutoSize = true, ForeColor = color ?? ink, Font = new Font(Font.FontFamily, size, bold ? FontStyle.Bold : FontStyle.Regular), Margin = new Padding(0, 0, 0, 8) };

    private Button ButtonText(string text, int width = 100)
    {
        var button = new Button { Text = text, Width = width, Height = 36, FlatStyle = FlatStyle.Flat, BackColor = Color.White, Margin = new Padding(0, 0, 10, 0), Cursor = Cursors.Hand };
        button.FlatAppearance.BorderColor = Color.FromArgb(212, 222, 219);
        return button;
    }

    private void BuildLayout()
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(24), BackColor = BackColor };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 150));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 138));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 48));
        Controls.Add(layout);
        var header = new Panel { Dock = DockStyle.Fill };
        var title = LabelText("自动打包", 23, true);
        title.Location = new Point(0, 0);
        var subtitle = LabelText("添加原包，点击“识别”。核对本篇与特典后，再点“立即打包”。", 10, false, muted);
        subtitle.Location = new Point(2, 47);
        header.Controls.AddRange([title, subtitle]);
        AddNetworkButtons(header);
        layout.Controls.Add(header, 0, 0);

        var columns = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 4, 0, 14) };
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 67));
        columns.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 33));
        layout.Controls.Add(columns, 0, 1);
        var inputPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4, BackColor = Color.White, Padding = new Padding(16), Margin = new Padding(0, 0, 12, 0) };
        inputPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 31));
        inputPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 28));
        inputPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        inputPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        countLabel.Dock = DockStyle.Fill;
        countLabel.Font = new Font(Font, FontStyle.Bold);
        inputPanel.Controls.Add(countLabel, 0, 0);
        dropHint.Text = "可分次拖入原包。识别后右键调整配对，断网时可选“离线识别”。";
        dropHint.Dock = DockStyle.Fill;
        dropHint.ForeColor = accent;
        inputPanel.Controls.Add(dropHint, 0, 1);
        list.Dock = DockStyle.Fill;
        list.View = View.Details;
        list.FullRowSelect = true;
        list.HideSelection = false;
        list.BorderStyle = BorderStyle.None;
        list.ShowItemToolTips = true;
        list.Columns.Add("压缩包名称", 320);
        list.Columns.Add("大小", 80);
        list.Columns.Add("任务状态", 90);
        list.Columns.Add("类型", 65);
        list.Columns.Add("配对结果", 146);
        list.Resize += (_, _) =>
        {
            if (list.Width <= 200) return;
            int sizeWidth = LogicalToDeviceUnits(77);
            int stateWidth = LogicalToDeviceUnits(72);
            int typeWidth = LogicalToDeviceUnits(76);
            int pairWidth = LogicalToDeviceUnits(106);
            int reserve = SystemInformation.VerticalScrollBarWidth + LogicalToDeviceUnits(8);
            list.Columns[0].Width = Math.Max(135, list.Width - sizeWidth - stateWidth - typeWidth - pairWidth - reserve);
            list.Columns[1].Width = sizeWidth;
            list.Columns[2].Width = stateWidth;
            list.Columns[3].Width = typeWidth;
            list.Columns[4].Width = pairWidth;
        };
        list.KeyDown += (_, e) => { if (e.KeyCode == Keys.Delete && !Busy) RemoveSelected(); };
        list.SelectedIndexChanged += (_, _) => UpdatePreview();
        inputPanel.Controls.Add(list, 0, 2);
        var inputButtons = new FlowLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(0, 8, 0, 0), Margin = new Padding(3, 0, 3, 0), WrapContents = false };
        var add = ButtonText("添加文件");
        var remove = ButtonText("移除所选");
        var clear = ButtonText("清空", 75);
        var passwordsFile = ButtonText("密码记录", 100);
        passwordsFile.Click += (_, _) => OpenLedger();
        add.Click += (_, _) => AddDialog();
        remove.Click += (_, _) => RemoveSelected();
        clear.Click += (_, _) => { inputs.Clear(); RefreshJobs(); };
        ConfigurePairMenu();
        inputButtons.Controls.AddRange([add, remove, clear, adjust, passwordsFile]);
        inputPanel.Controls.Add(inputButtons, 0, 3);
        editable.AddRange([add, remove, clear]);
        columns.Controls.Add(inputPanel, 0, 0);

        var preview = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.FromArgb(231, 241, 236), Padding = new Padding(18), ColumnCount = 1, RowCount = 7, Margin = new Padding(0) };
        foreach (int height in new[] { 31, 23, 42, 23, 42, 23 }) preview.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        preview.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        preview.Controls.Add(LabelText("所选任务", 13, true), 0, 0);
        preview.Controls.Add(LabelText("原包 / 首卷", 9, false, muted), 0, 1);
        sourceLabel.Dock = DockStyle.Fill;
        sourceLabel.UseMnemonic = false;
        sourceLabel.AutoEllipsis = true;
        preview.Controls.Add(sourceLabel, 0, 2);
        preview.Controls.Add(LabelText("成品名称", 9, false, muted), 0, 3);
        nameLabel.Dock = DockStyle.Fill;
        nameLabel.UseMnemonic = false;
        nameLabel.AutoEllipsis = true;
        nameLabel.Font = new Font(Font, FontStyle.Bold);
        preview.Controls.Add(nameLabel, 0, 4);
        ruleTitle.Font = new Font(Font.FontFamily, 9);
        ruleTitle.ForeColor = muted;
        ruleTitle.AutoSize = true;
        preview.Controls.Add(ruleTitle, 0, 5);
        ruleLabel.Dock = DockStyle.Fill;
        ruleLabel.UseMnemonic = false;
        ruleLabel.AutoEllipsis = true;
        ruleLabel.Font = new Font(Font.FontFamily, 9);
        preview.Controls.Add(ruleLabel, 0, 6);
        columns.Controls.Add(preview, 1, 0);

        var options = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 3, Padding = new Padding(0, 2, 0, 6), Margin = new Padding(0) };
        options.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 90));
        options.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        options.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115));
        options.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 125));
        options.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        options.RowStyles.Add(new RowStyle(SizeType.Absolute, 46));
        options.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        options.Controls.Add(LabelText("保存到"), 0, 0);
        output.Text = settings.OutputDirectory;
        output.PlaceholderText = "留空时分别保存到各自原包所在目录下的“已打包”";
        output.Dock = DockStyle.Fill;
        output.Margin = new Padding(0, 0, 12, 0);
        options.Controls.Add(output, 1, 0);
        var browse = ButtonText("选择目录", 105);
        browse.Click += (_, _) => { using var dialog = new FolderBrowserDialog { Description = "选择成品输出目录", UseDescriptionForTitle = true }; if (dialog.ShowDialog(this) == DialogResult.OK) output.Text = dialog.SelectedPath; };
        options.Controls.Add(browse, 2, 0);
        openOutput.Text = "打开目录";
        openOutput.Dock = DockStyle.Top;
        openOutput.Height = 34;
        openOutput.Click += (_, _) => OpenResult();
        options.Controls.Add(openOutput, 3, 0);
        options.Controls.Add(LabelText("密码规则"), 0, 1);
        var passwords = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0, 0, 12, 0) };
        passwords.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
        passwords.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
        passwordMode.DropDownStyle = ComboBoxStyle.DropDownList;
        passwordMode.Items.AddRange(["自动继承，无密码时用大写 RJ", "手动密码（合包时验证本篇）", "固定密码（仅本次运行，全部成品）"]);
        passwordMode.SelectedIndex = 0;
        passwordMode.Dock = DockStyle.Fill;
        password.Dock = DockStyle.Fill;
        password.UseSystemPasswordChar = true;
        password.PlaceholderText = "手动或固定模式可填写";
        password.Enabled = false;
        passwords.Controls.Add(passwordMode, 0, 0);
        passwords.Controls.Add(password, 1, 0);
        options.Controls.Add(passwords, 1, 1);
        showPassword.Text = "显示输入";
        showPassword.AutoSize = true;
        showPassword.CheckedChanged += (_, _) => password.UseSystemPasswordChar = !showPassword.Checked;
        options.Controls.Add(showPassword, 2, 1);
        var rules = ButtonText("查看规则", 120);
        rules.Click += (_, _) =>
        {
            MessageBox.Show(this, """
                • 点击“识别”按 RJ 查询，或选“离线识别”。原按钮变为“切回联网”，可随时重新查询。
                • 切回联网会刷新全部 RJ 并保留手动配对。要采用联网结果，右键选“恢复自动判断”。
                • 右键可指定或更换本篇、解除配对、标记类型。断网时先标记本篇，再为特典指定本篇。
                • “重查未识别”保留手动配对。缺卷不能手动放行，补齐后需重新识别。
                • 自动模式继承原密码。合包以本篇为准，无密码时使用大写 RJ。
                • 手动模式可指定独立包外层密码，合包时只作为本篇的验证候选。
                • 固定模式统一加密所有新成品，原包内部密码不变。重启恢复自动模式。
                • 强制加密内容与文件名。无可用密码时暂缓，可填写固定密码后重试。
                • 密码记录为本地明文，请勿分享。外层密码写入并回读校验后才保存成品。
                • 重试仅处理失败项。已完成且原包和成品均未变化的同组任务将跳过。
                • 合包默认保存到本篇目录下的“已打包”。重名加序号，不覆盖。
                """, "打包规则", MessageBoxButtons.OK, MessageBoxIcon.Information);
        };
        options.Controls.Add(rules, 3, 1);
        options.Controls.Add(LabelText("压缩方式"), 0, 2);
        compression.DropDownStyle = ComboBoxStyle.DropDownList;
        compression.Width = 220;
        compression.Items.AddRange(["快速封装（推荐）", "轻量压缩"]);
        compression.SelectedIndex = settings.Compression == 1 ? 1 : 0;
        var methods = new FlowLayoutPanel { Dock = DockStyle.Fill, Margin = new Padding(0), WrapContents = false };
        var specification = LabelText("7-Zip  ·  7z  ·  非固实  ·  不分卷  ·  强制加密文件名", 9, false, muted);
        specification.Margin = new Padding(12, 6, 0, 0);
        methods.Controls.AddRange([compression, specification]);
        options.Controls.Add(methods, 1, 2);
        options.SetColumnSpan(methods, 3);
        layout.Controls.Add(options, 0, 2);
        editable.AddRange([output, browse, passwordMode, password, compression]);
        output.TextChanged += (_, _) => UpdatePreview();
        passwordMode.SelectedIndexChanged += (_, _) => ChangePasswordMode();

        var logPanel = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0, 2, 0, 8) };
        logPanel.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        logPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        logPanel.Controls.Add(LabelText("运行记录", 10, true), 0, 0);
        log.Dock = DockStyle.Fill;
        log.ReadOnly = true;
        log.BackColor = Color.White;
        log.BorderStyle = BorderStyle.None;
        log.Font = new Font("Microsoft YaHei UI", 9);
        logPanel.Controls.Add(log, 0, 1);
        layout.Controls.Add(logPanel, 0, 3);
        var meters = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = new Padding(0) };
        meters.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        meters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        meters.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        meters.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        meters.Controls.Add(LabelText("当前任务", 9, false, muted), 0, 0);
        batchLabel.AutoSize = true;
        batchLabel.Font = new Font(Font.FontFamily, 9);
        batchLabel.ForeColor = muted;
        batchLabel.Margin = new Padding(16, 0, 0, 0);
        meters.Controls.Add(batchLabel, 2, 0);
        foreach (var meter in new[] { progress, batchProgress })
        {
            meter.Dock = DockStyle.Top;
            meter.Height = 11;
            meter.Margin = new Padding(10, 4, 3, 0);
        }
        meters.Controls.Add(progress, 1, 0);
        meters.Controls.Add(batchProgress, 3, 0);
        layout.Controls.Add(meters, 0, 4);
        var actions = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1, Margin = new Padding(0) };
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 135));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 86));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 116));
        actions.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 136));
        statusLabel.Dock = DockStyle.Fill;
        statusLabel.TextAlign = ContentAlignment.MiddleLeft;
        statusLabel.UseMnemonic = false;
        statusLabel.ForeColor = muted;
        statusLabel.AutoEllipsis = true;
        stop.Text = "停止";
        stop.Dock = DockStyle.Fill;
        stop.Enabled = false;
        stop.Click += (_, _) => { cancellation?.Cancel(); stop.Enabled = false; statusLabel.Text = "正在停止当前操作…"; };
        retry.Text = "重试失败";
        retry.Dock = DockStyle.Fill;
        retry.Enabled = false;
        retry.Click += async (_, _) => await StartPack(true);
        identify.Text = "识别";
        identify.Dock = DockStyle.Fill;
        identify.FlatStyle = FlatStyle.Flat;
        identify.FlatAppearance.BorderColor = accent;
        identify.Font = new Font(Font, FontStyle.Bold);
        identify.Click += async (_, _) => await Identify(localOnly: localMode);
        start.Text = "立即打包";
        start.Dock = DockStyle.Fill;
        start.FlatStyle = FlatStyle.Flat;
        start.FlatAppearance.BorderSize = 0;
        start.BackColor = accent;
        start.ForeColor = Color.White;
        start.Font = new Font(Font, FontStyle.Bold);
        start.Click += async (_, _) => await StartPack();
        actions.Controls.Add(statusLabel, 0, 0);
        actions.Controls.Add(retry, 1, 0);
        actions.Controls.Add(stop, 2, 0);
        actions.Controls.Add(identify, 3, 0);
        actions.Controls.Add(start, 4, 0);
        layout.Controls.Add(actions, 0, 5);
    }

    private void WireDrop(Control control)
    {
        control.AllowDrop = true;
        control.DragEnter += (_, e) => e.Effect = !Busy && e.Data?.GetDataPresent(DataFormats.FileDrop) == true ? DragDropEffects.Copy : DragDropEffects.None;
        control.DragDrop += (_, e) => { if (!Busy && e.Data?.GetData(DataFormats.FileDrop) is string[] paths) AddPaths(paths); };
        foreach (Control child in control.Controls) WireDrop(child);
    }

    private void AddDialog()
    {
        using var dialog = new OpenFileDialog { Title = "选择本篇与特典，同组分卷请选全", Multiselect = true, Filter = "所有文件（含伪装后缀、分卷）|*.*|常用压缩包|*.7z;*.zip;*.rar;*.001;*.7zkkk" };
        if (dialog.ShowDialog(this) == DialogResult.OK) AddPaths(dialog.FileNames);
    }

    private void AddPaths(IEnumerable<string> paths)
    {
        if (Busy) return;
        var incoming = new List<InputArchive>();
        var rejected = new List<string>();
        var known = completed ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : inputs.Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            try
            {
                if (!ArchiveRules.IsArchive(path)) { rejected.Add(Path.GetFileName(path)); continue; }
                var item = InputArchive.Read(path);
                if (known.Add(item.Path)) incoming.Add(item);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { rejected.Add(Path.GetFileName(path)); }
        }
        if (incoming.Count > 0)
        {
            if (completed) { inputs.Clear(); plan = lastReview = null; localMode = false; }
            inputs.AddRange(incoming);
            RefreshJobs();
        }
        if (rejected.Count > 0)
        {
            AppendLog("未加入非压缩包、文件夹或不可读文件：" + string.Join("、", rejected));
            statusLabel.Text = "部分文件未加入，请核对列表后点击“识别”。";
            return;
        }
    }

    private void RemoveSelected()
    {
        var paths = list.SelectedIndices.Cast<int>().SelectMany(index => jobs[index].Inputs)
            .Select(x => x.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (paths.Count == 0) return;
        inputs.RemoveAll(x => paths.Contains(x.Path));
        RefreshJobs();
    }

    private void RefreshJobs()
    {
        if (inputs.Count == 0) { lastReview = null; localMode = false; }
        else if (plan != null) lastReview = plan;
        plan = null;
        logPath = null;
        log.Clear();
        completed = false;
        succeeded = failed = 0;
        progress.Value = 0;
        jobs = ArchiveRules.Plan(inputs);
        outcomes = new PackOutcome?[jobs.Count];
        list.BeginUpdate();
        list.Items.Clear();
        foreach (var job in jobs)
        {
            string title = job.Inputs.Count > 1 ? $"{job.Source.Name}（共 {job.Inputs.Count} 卷）" : job.Source.Name;
            var item = new ListViewItem([title, ArchiveRules.FormatSize(job.Inputs.Sum(x => x.Size)), "等待", "待识别", "—"])
            { ToolTipText = string.Join(Environment.NewLine, job.Inputs.Select(x => x.Path)) };
            list.Items.Add(item);
        }
        list.EndUpdate();
        if (jobs.Count > 0) list.Items[0].Selected = true;
        countLabel.Text = $"原包  ·  {jobs.Count} 个  /  {inputs.Count} 个文件  /  {ArchiveRules.FormatSize(inputs.Sum(x => x.Size))}";
        UpdateBatchMeter();
        UpdatePreview();
        UpdateActions();
        statusLabel.Text = jobs.Count == 0 ? "请先添加原包。外层密码会保存在本地明文密码表。" :
            localMode ? "当前离线，点击“重读本地”或“切回联网”。" : $"已加入 {jobs.Count} 个原包，选齐后点击“识别”。";
    }

    private int PreviewIndex => list.SelectedIndices.Count > 0 ? list.SelectedIndices[0] : 0;

    private int HeldCount => plan?.ByRow.Count(g => g.Error != null) ?? 0;

    private void UpdateActions()
    {
        bool hasPending = plan != null && Enumerable.Range(0, jobs.Count).Any(i => outcomes[i] == null && plan.ByRow[i].Error == null);
        identify.Enabled = !Busy && jobs.Count > 0 && (!completed || failed > 0 || HeldCount > 0);
        identify.Text = localMode ? "重读本地" : plan == null ? "识别" : "联网重查";
        bool highlight = identify.Enabled && !hasPending && !completed;
        identify.BackColor = highlight ? accent : Color.White;
        identify.ForeColor = highlight ? Color.White : accent;
        start.Enabled = !Busy && hasPending;
        start.BackColor = start.Enabled ? accent : Color.FromArgb(217, 228, 224);
        start.Text = !completed ? "立即打包" : hasPending ? "继续未完成" : "本批已结束";
        retry.Enabled = !Busy && failed > 0;
        retry.Text = failed > 0 ? $"重试失败 ({failed})" : "重试失败";
        stop.Enabled = Busy;
        foreach (var control in editable) control.Enabled = !Busy;
        password.Enabled = !Busy && passwordMode.SelectedIndex > 0;
        offline.Enabled = !Busy && (localMode || identify.Enabled);
        offline.Text = localMode ? "切回联网" : "离线识别";
        offline.BackColor = localMode ? accent : Color.White;
        offline.ForeColor = localMode ? Color.White : accent;
        dropHint.Text = localMode ? "当前离线。点击右上角“切回联网”查询全部 RJ，保留手动配对。"
            : plan?.Edits.Any(e => e != null) == true ? "已保留手动配对。要采用联网结果，右键选择“恢复自动判断”。"
            : "可分次拖入原包。识别后右键调整配对，断网时可选“离线识别”。";
        recheck.Enabled = identify.Enabled && plan?.CanRecheck == true;
        configureProxy.Enabled = !Busy;
        adjust.Enabled = CanAdjust;
    }

    private PackEngine CreateEngine() => new(root,
        string.IsNullOrWhiteSpace(settings.SevenZipPath) ? null : settings.SevenZipPath, lookup: lookup, proxy: settings.Proxy);

    private async Task Identify(bool localOnly = false, bool retryUnknown = false)
    {
        if (Busy || jobs.Count == 0) return;
        var files = inputs.ToArray();
        var previous = plan ?? lastReview;
        int focus = PreviewIndex;
        // Keep the reviewed list intact until the replacement is ready. Cancelling a
        // network request must not discard the offline preview or user decisions.
        var priorStates = list.Items.Cast<ListViewItem>().Select(item => item.SubItems[2].Text).ToArray();
        int priorProgress = progress.Value;
        bool applied = false;
        var current = cancellation = new CancellationTokenSource();
        UpdateActions();
        statusLabel.Text = localOnly ? "正在离线读取 RJ 并核对分卷…" : "正在联网查询作品并核对分卷…";
        progress.Style = ProgressBarStyle.Marquee;
        try
        {
            var report = new Progress<PackProgress>(p =>
            {
                if (cancellation != current || current.IsCancellationRequested) return;
                statusLabel.Text = $"[{p.JobIndex + 1}/{jobs.Count}] {p.Message}";
                if (p.JobIndex < list.Items.Count) list.Items[p.JobIndex].SubItems[2].Text = "识别中";
                if (p.Percent.HasValue) batchProgress.Value = p.Percent.Value;
                batchLabel.Text = $"识别进度  {p.JobIndex + 1}/{jobs.Count}";
            });
            var engine = CreateEngine();
            var reviewed = await Task.Run(async () =>
            {
                // Re-read repaired files when the user explicitly requests a fresh preview.
                for (int i = 0; i < files.Length; i++)
                {
                    current.Token.ThrowIfCancellationRequested();
                    try { files[i] = InputArchive.Read(files[i].Path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Held by group below. */ }
                }
                return await engine.IdentifyBatchAsync(files, report, current.Token, localOnly, previous, retryUnknown);
            });
            current.Token.ThrowIfCancellationRequested();
            inputs.Clear();
            inputs.AddRange(files);
            localMode = localOnly;
            RefreshJobs();
            plan = reviewed;
            applied = true;
            if (focus > 0 && focus < list.Items.Count)
            {
                list.SelectedIndices.Clear();
                list.Items[focus].Selected = true;
                list.Items[focus].EnsureVisible();
            }
            ShowPlan(reviewed);
        }
        catch (OperationCanceledException)
        {
            statusLabel.Text = plan == null ? "已停止识别，原包仍在列表中。" : "已停止识别，保留上次的配对结果。";
        }
        catch (Exception ex)
        {
            statusLabel.Text = "识别未完成，请检查原因后重新识别。";
            AppendLog(ex.Message);
        }
        finally
        {
            cancellation = null;
            current.Dispose();
            progress.Style = ProgressBarStyle.Continuous;
            if (!applied)
            {
                for (int i = 0; i < priorStates.Length && i < list.Items.Count; i++)
                    list.Items[i].SubItems[2].Text = priorStates[i];
                progress.Value = priorProgress;
            }
            UpdateBatchMeter();
            UpdateActions();
            if (closeAfterCancel) Close();
        }
    }

    private void ShowPlan(PackPlan reviewed)
    {
        var summary = new StringBuilder();
        int pairs = 0, separate = 0;
        foreach (var group in reviewed.Groups)
        {
            var job = group.Job;
            bool paired = job.BonusCount > 0;
            if (group.Rows.Any(reviewed.IsManual)) summary.Append("【手动】");
            if (group.Error != null)
                summary.AppendLine($"暂缓  {job.Source.Name}  ·  {group.Error}");
            else if (paired)
            {
                pairs++;
                summary.AppendLine($"合包  {DescribeGroup(reviewed, group)}  →  {job.Stem}.7z");
            }
            else
            {
                separate++;
                summary.AppendLine($"独立  {job.Source.Name}  →  {job.Stem}.7z");
            }
            foreach (int i in group.Rows)
            {
                var row = list.Items[i];
                var info = reviewed.Identities[i];
                row.SubItems[2].Text = group.Error == null ? "待打包" : "暂缓";
                var role = info?.Kind switch
                {
                    RjKind.Main => "本篇", RjKind.Bonus => "特典",
                    _ => group.Error != null ? "待确认" : "普通"
                };
                row.SubItems[3].Text = reviewed.IsManual(i) ? role + "·手动" : role;
                row.SubItems[4].Text = paired ? job.MainRj ?? $"第 {group.Rows[0] + 1} 行本篇" : group.Error != null ? "需核对" : "独立打包";
                row.ForeColor = group.Error != null ? Color.Firebrick : paired ? accent : ink;
                row.ToolTipText = string.Join(Environment.NewLine, jobs[i].Inputs.Select(x => x.Path));
                if (reviewed.LocalCode(i) is { } code)
                {
                    var fact = reviewed.Facts[i];
                    row.ToolTipText += $"\n{code}  {fact.Info?.Title}";
                    if (!localMode && reviewed.IsManual(i))
                    {
                        string actual = fact.Info?.Kind switch { RjKind.Main => "本篇", RjKind.Bonus => "特典", _ => "未确认" };
                        row.ToolTipText += $"\n联网结果：{actual}。当前保留手动设置。";
                        if (fact.Info?.Kind != RjKind.Unknown && fact.QueryError != null)
                            summary.AppendLine($"  {code} 查询失败，保留手动设置。{fact.QueryError}");
                    }
                }
                if (paired) row.ToolTipText += "\n" + DescribeGroup(reviewed, group);
                row.ToolTipText += "\n" + (group.Error ?? $"预计成品：{job.Stem}.7z");
            }
        }
        log.Text = summary.ToString();
        log.Select(0, 0);
        log.ScrollToCaret();
        countLabel.Text = $"{(localMode ? "离线识别" : "联网识别")}  ·  合包 {pairs} 组  /  独立 {separate} 个  /  暂缓 {HeldCount} 个原包";
        statusLabel.Text = pairs + separate > 0
            ? $"请核对 {pairs + separate} 组成品，确认后点击“立即打包”。" + (HeldCount > 0 ? "暂缓项将跳过。" : "")
            : "暂无可打包项，请调整配对或重查未识别项。";
        UpdatePreview();
    }

    private static string DescribeGroup(PackPlan plan, PackGroup group)
    {
        string Label(int row) => plan.LocalCode(row) ?? plan.Jobs[row].Source.Name;
        return $"本篇 {Label(group.Rows[0])} + 特典 {string.Join("、", group.Rows.Skip(1).Select(Label))}";
    }

    private void UpdatePreview()
    {
        int index = PreviewIndex;
        var job = index < jobs.Count ? jobs[index] : null;
        var outcome = job == null ? null : outcomes[index];
        var group = job == null ? null : plan?.ByRow[index];
        var target = group?.Job ?? job;
        sourceLabel.Text = job?.Source.Name ?? "选中任务后查看原包";
        nameLabel.Text = outcome?.Result is { } result ? Path.GetFileName(result.OutputPath)
            : outcome?.Error != null ? "未生成成品"
            : group?.Error != null ? "暂缓打包"
            : job == null ? "等待加入文件" : group == null ? "等待识别" : target!.Stem + ".7z";
        string? rj = target?.MainRj;
        ruleTitle.Text = outcome?.Error != null ? "失败原因" : group?.Error != null ? "暂缓原因" : "外层密码";
        ruleLabel.ForeColor = outcome?.Error != null || group?.Error != null ? Color.Firebrick : ink;
        string? description = outcome?.Result?.PasswordDescription ?? (passwordMode.SelectedIndex == 2 ? "固定密码（仅本次运行）" : null);
        if (target?.BonusCount > 0)
        {
            ruleTitle.Text = "配对结果与外层密码";
            description = DescribeGroup(plan!, group!) + "\n" +
                (description ?? (rj != null ? "继承本篇密码，无密码时用本篇大写 RJ" : "继承本篇密码，无法取得时请用固定密码"));
            if (outcome?.Error != null) ruleTitle.Text = "失败原因";
            if (group?.Error != null) ruleTitle.Text = "暂缓原因";
        }
        if (outcome?.NeedsPassword == true) ruleTitle.Text = "暂缓原因";
        ruleLabel.Text = outcome?.Error ?? group?.Error ?? description ?? (group == null
            ? "点击“识别”后可查看配对和密码规则。"
            : passwordMode.SelectedIndex == 1 ? "使用手动指定的外层密码"
            : rj != null ? $"有密码时验证后继承\n无密码时使用 {rj}" : "有密码时验证后继承\n无密码且无 RJ 时暂缓，请设置密码");
        openOutput.Enabled = job != null || !string.IsNullOrWhiteSpace(output.Text);
    }

    private void UpdateBatchMeter()
    {
        int done = succeeded + failed;
        int total = jobs.Count - HeldCount;
        batchLabel.Text = $"整批进度  {done}/{total}";
        batchProgress.Value = total == 0 ? 0 : (int)(done * 100L / total);
    }

    private void ShowProgress(PackProgress p)
    {
        int index = p.JobIndex;
        if (outcomes[index] != null) return;
        var row = list.Items[index];
        if (p.Stage == "开始任务")
        {
            row.SubItems[2].Text = "处理中";
            row.ForeColor = accent;
            row.EnsureVisible();
        }
        if (p.Outcome is { } outcome)
        {
            outcomes[index] = outcome;
            if (outcome.Result != null)
            {
                succeeded++;
                row.SubItems[2].Text = outcome.Result.Skipped ? "已跳过" : "成功";
                row.ForeColor = accent;
                row.ToolTipText += Environment.NewLine + outcome.Result.OutputPath;
            }
            else
            {
                failed++;
                row.SubItems[2].Text = outcome.NeedsPassword ? "暂缓" : "失败";
                row.ForeColor = Color.Firebrick;
                row.ToolTipText += Environment.NewLine + outcome.Error;
            }
            UpdateBatchMeter();
            if (PreviewIndex == index) UpdatePreview();
        }
        string prefix = $"[{index + 1}/{jobs.Count}]";
        if (cancellation?.IsCancellationRequested != true)
            statusLabel.Text = $"{prefix} {p.Stage}  ·  成功 {succeeded}  ·  失败 {failed}  ·  {jobs[index].Source.Name}";
        progress.Style = p.Percent.HasValue ? ProgressBarStyle.Continuous : ProgressBarStyle.Marquee;
        if (p.Percent.HasValue) progress.Value = Math.Clamp(p.Percent.Value, 0, 100);
        string message = $"{prefix} {p.Message}";
        if (lastProgressMessage != message) { AppendLog(message); lastProgressMessage = message; }
    }

    private async Task StartPack(bool retryFailures = false)
    {
        if (Busy || plan == null || jobs.Count == 0) return;
        // Packing consumes the rows the user just reviewed. No network calls or regrouping.
        int[] rows = Enumerable.Range(0, jobs.Count)
            .Where(i => plan.ByRow[i].Error == null && (retryFailures ? outcomes[i]?.Error != null : outcomes[i] == null)).ToArray();
        if (rows.Length == 0) return;
        if (passwordMode.SelectedIndex > 0 && password.Text.Length == 0)
        {
            statusLabel.Text = "请填写外层密码，或切换为自动规则。";
            password.Focus();
            return;
        }
        SaveSettings();
        if (!completed) log.Clear();
        foreach (var i in rows)
        {
            outcomes[i] = null;
            var row = list.Items[i];
            row.SubItems[2].Text = "等待";
            row.ForeColor = ink;
        }
        failed = outcomes.Count(x => x?.Error != null);
        UpdateBatchMeter();
        UpdatePreview();
        lastProgressMessage = "";
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "logs"));
            logPath = Path.Combine(root, "logs", DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".log");
        }
        catch { logPath = null; }
        var current = cancellation = new CancellationTokenSource();
        UpdateActions();
        progress.Style = ProgressBarStyle.Marquee;
        try
        {
            var reviewed = plan.SelectRows(rows);
            var selected = reviewed.Jobs.SelectMany(j => j.Inputs).ToArray();
            var request = new PackRequest(selected, output.Text.Trim(), passwordMode.SelectedIndex == 1, password.Text,
                compression.SelectedIndex == 1 ? 1 : 0, FixedPassword: passwordMode.SelectedIndex == 2);
            string action = retryFailures ? "重试失败" : completed ? "继续未完成" : "开始打包";
            AppendLog($"{action}，本次处理 {rows.Length} 个原包，保留 {succeeded} 个成功项。");
            var report = new Progress<PackProgress>(p =>
            {
                if (cancellation == current) ShowProgress(p with { JobIndex = rows[p.JobIndex] });
            });
            var engine = CreateEngine();
            var results = await Task.Run(() => engine.PackReviewedAsync(reviewed, request, report, current.Token));
            // A fast failure can finish before the queued UI progress callbacks run.
            for (int i = 0; i < results.Count; i++)
                if (outcomes[rows[i]] == null) ShowProgress(results[i].Completion(rows[i]));
            int products = outcomes.Where(x => x?.Result != null).Select(x => x!.Result!.OutputPath)
                .Distinct(StringComparer.OrdinalIgnoreCase).Count();
            int skipped = results.Count(r => r.Result?.Skipped == true);
            int missing = outcomes.Count(o => o?.NeedsPassword == true);
            int deferred = HeldCount + missing;
            statusLabel.Text = $"成功 {succeeded} 个 · 失败 {failed - missing} 个 · 共 {products} 个成品" + (skipped > 0 ? $" · 已跳过 {skipped} 个原包" : "") + (deferred > 0 ? $" · 暂缓 {deferred} 个" : "");
            AppendLog(statusLabel.Text);
            if (missing > 0) AppendLog($"有 {missing} 个原包因缺少外层密码暂缓。选择“固定密码”并填写密码，再点“重试失败”。");
            if (failed > missing) AppendLog("选中失败项查看原因，修复后点击“重试失败”。已成功的原包会保留。");
            else if (missing == 0) AppendLog("“打开目录”可定位成品。“密码记录”可查看本地明文密码，请妥善保管。");
        }
        catch (OperationCanceledException)
        {
            statusLabel.Text = $"已停止 · 成功 {succeeded} 个 · 失败 {failed} 个 · 未完成 {jobs.Count - HeldCount - succeeded - failed} 个";
            AppendLog(statusLabel.Text);
            progress.Value = 0;
        }
        catch (Exception e)
        {
            statusLabel.Text = "打包未完成 · 请查看运行记录";
            AppendLog("失败：" + e.Message);
            progress.Value = 0;
        }
        finally
        {
            completed = true;
            progress.Style = ProgressBarStyle.Continuous;
            for (int i = 0; i < jobs.Count; i++)
            {
                if (outcomes[i] != null || plan.ByRow[i].Error != null) continue;
                list.Items[i].SubItems[2].Text = "未完成";
                list.Items[i].ForeColor = muted;
            }
            current.Dispose();
            cancellation = null;
            logPath = null;
            UpdateActions();
            if (closeAfterCancel) Close();
        }
    }

    private void OpenLedger()
    {
        try
        {
            string path = new PasswordLedger(root).FilePath;
            if (!File.Exists(path))
            {
                AppendLog("尚无密码记录。首次打包时会创建本地明文密码表：" + path);
                return;
            }
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "notepad.exe")) { UseShellExecute = false };
            info.ArgumentList.Add(path);
            Process.Start(info);
        }
        catch (Exception e) { AppendLog("无法打开密码记录：" + e.Message); }
    }

    private void AppendLog(string text)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {text}{Environment.NewLine}";
        log.AppendText(line);
        log.SelectionStart = log.TextLength;
        log.ScrollToCaret();
        if (logPath != null)
        {
            try { File.AppendAllText(logPath, line, Encoding.UTF8); }
            catch (IOException) { logPath = null; }
            catch (UnauthorizedAccessException) { logPath = null; }
        }
    }

    private void OpenResult()
    {
        try
        {
            int index = PreviewIndex;
            string? saved = outcomes.ElementAtOrDefault(index)?.Result?.OutputPath;
            if (saved != null && File.Exists(saved))
                Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + saved + "\"") { UseShellExecute = true });
            else
            {
                string path = jobs.Count > 0 ? (plan?.ByRow[index].Job ?? jobs[index]).OutputDirectory(output.Text) : Path.GetFullPath(output.Text.Trim());
                Directory.CreateDirectory(path);
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
        }
        catch (Exception e) { AppendLog("无法打开目录：" + e.Message); }
    }

    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (Busy)
        {
            e.Cancel = true;
            closeAfterCancel = true;
            cancellation?.Cancel();
            statusLabel.Text = "正在停止并清理，完成后关闭…";
        }
        else SaveSettings();
    }
}
