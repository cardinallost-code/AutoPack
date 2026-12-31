namespace AutoPack;

public sealed class ProxyDialog : Form
{
    private static readonly Color Accent = Color.FromArgb(23, 119, 102);
    private static readonly Color Muted = Color.FromArgb(84, 106, 116);
    private readonly string root;
    private readonly ComboBox mode = new() { Name = "mode", DropDownStyle = ComboBoxStyle.DropDownList, Dock = DockStyle.Fill };
    private readonly TextBox address = new() { Name = "address", PlaceholderText = "http://127.0.0.1:7890", Dock = DockStyle.Fill };
    private readonly Label help = new() { Dock = DockStyle.Fill, ForeColor = Muted };
    private readonly Label status = new() { Name = "status", Dock = DockStyle.Fill, UseMnemonic = false, ForeColor = Muted };
    private readonly Button test = new() { Name = "test", Text = "测试连接", Dock = DockStyle.Fill };
    private readonly Button save = new() { Name = "save", Text = "保存", Dock = DockStyle.Fill };
    private CancellationTokenSource? testing;

    public ProxySettings Settings { get; private set; }

    public ProxyDialog(string root, ProxySettings initial)
    {
        this.root = root;
        Settings = initial;
        Text = "本地代理设置";
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = MinimizeBox = MaximizeBox = false;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        Font = new Font("Microsoft YaHei UI", 10F);
        AutoScaleDimensions = new SizeF(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        ForeColor = Color.FromArgb(30, 46, 53);
        BackColor = Color.FromArgb(243, 247, 246);
        ClientSize = new Size(572, 358);

        var box = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(21), ColumnCount = 2, RowCount = 6
        };
        box.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 98));
        box.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        foreach (var height in new[] { 44, 42, 42, 65 }) box.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
        box.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        box.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        void FullWidth(Control control, int row)
        {
            box.Controls.Add(control, 0, row);
            box.SetColumnSpan(control, 2);
        }
        FullWidth(new Label { Text = "DLsite 作品查询", Font = new Font(Font.FontFamily, 14, FontStyle.Bold), Dock = DockStyle.Fill }, 0);
        box.Controls.Add(new Label { Text = "连接方式", AutoSize = true, Margin = new Padding(3, 6, 0, 0) }, 0, 1);
        mode.Items.AddRange(["自动（沿用现有配置）", "直连（不使用代理）", "自定义本地代理"]);
        box.Controls.Add(mode, 1, 1);
        box.Controls.Add(new Label { Text = "本地地址", AutoSize = true, Margin = new Padding(3, 6, 0, 0) }, 0, 2);
        box.Controls.Add(address, 1, 2);
        FullWidth(help, 3);
        FullWidth(status, 4);

        var buttons = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = Padding.Empty };
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 124));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        buttons.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 100));
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Dock = DockStyle.Fill };
        foreach (var b in new[] { test, save, cancel })
        {
            b.FlatStyle = FlatStyle.Flat;
            b.BackColor = b == save ? Accent : Color.White;
            b.ForeColor = b == save ? Color.White : ForeColor;
            b.FlatAppearance.BorderColor = b == save ? Accent : Color.FromArgb(190, 210, 205);
        }
        buttons.Controls.Add(test, 0, 0);
        buttons.Controls.Add(cancel, 2, 0);
        buttons.Controls.Add(save, 3, 0);
        FullWidth(buttons, 5);
        Controls.Add(box);
        AcceptButton = save;
        CancelButton = cancel;

        address.Text = (initial with { Mode = "auto" }).Validated().Address;
        mode.SelectedIndexChanged += (_, _) => UpdateHints();
        address.TextChanged += (_, _) => ResetStatus();
        mode.SelectedIndex = initial.Mode switch { "direct" => 1, "custom" => 2, _ => 0 };
        save.Click += (_, _) =>
        {
            if (testing == null && TryRead() is { } selection)
            {
                Settings = selection;
                DialogResult = DialogResult.OK;
            }
        };
        test.Click += async (_, _) => await TestAsync();
        FormClosing += (_, _) => testing?.Cancel();
    }

    private void UpdateHints()
    {
        address.Enabled = mode.SelectedIndex == 2;
        help.Text = mode.SelectedIndex switch
        {
            1 => "直接连接 DLsite，忽略系统代理及解压工具的代理设置。",
            2 => "仅支持本机回环地址，可省略 HTTP 前缀。\n例如 http://127.0.0.1:7890 或 socks5://127.0.0.1:1080",
            _ => "优先读取同级自动解压处理工具的本地代理。\n未配置有效地址时使用系统代理。"
        };
        ResetStatus();
    }

    private void ResetStatus()
    {
        status.ForeColor = Muted;
        status.Text = "测试将用示例编号 RJ01700446 查询官方接口，保存后下次识别生效。";
    }

    private ProxySettings? TryRead()
    {
        var selection = mode.SelectedIndex switch { 1 => "direct", 2 => "custom", _ => "auto" };
        try { return new ProxySettings(selection, address.Text).Validated(); }
        catch (IOException ex)
        {
            status.ForeColor = Color.Firebrick;
            status.Text = ex.Message;
            address.Focus();
            return null;
        }
    }

    private async Task TestAsync()
    {
        if (testing != null)
        {
            testing.Cancel();
            return;
        }
        if (TryRead() is not { } selection) return;
        using var current = new CancellationTokenSource();
        testing = current;
        mode.Enabled = address.Enabled = save.Enabled = false;
        test.Text = "停止测试";
        status.ForeColor = Muted;
        status.Text = "正在测试 DLsite 的商品与详情接口…";
        try
        {
            using var lookup = new RjLookup(root, selection);
            await lookup.LookupAsync("RJ01700446", current.Token);
            current.Token.ThrowIfCancellationRequested();
            if (IsDisposed || Disposing) return;
            status.ForeColor = Accent;
            status.Text = "连接成功，商品与详情接口均可用。点击“保存”应用当前设置。";
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed && !Disposing) status.Text = "已停止测试。";
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or UnauthorizedAccessException or ArgumentException)
        {
            if (IsDisposed || Disposing) return;
            status.ForeColor = Color.Firebrick;
            status.Text = ex is IOException ? ex.Message : "连接失败，请检查代理地址或网络设置。";
        }
        finally
        {
            testing = null;
            if (!IsDisposed && !Disposing)
            {
                mode.Enabled = save.Enabled = true;
                address.Enabled = mode.SelectedIndex == 2;
                test.Text = "测试连接";
            }
        }
    }
}
