using System.Globalization;
using System.Text;
using CmdForTest.Core;

namespace CmdForTest;

public sealed class MainForm : Form
{
    private const int ColId = 0;
    private const int ColCommand = 1;
    private const int ColMin = 2;
    private const int ColMax = 3;
    private const int ColNext = 4;

    private static readonly Color ToolbarBack = Color.FromArgb(17, 24, 39);
    private static readonly Color TerminalBack = Color.FromArgb(12, 12, 12);
    private static readonly Color InputBack = Color.FromArgb(24, 32, 46);
    private static readonly Color MacroPanelBack = Color.FromArgb(248, 250, 252);
    private static readonly Color GreenBack = Color.FromArgb(22, 163, 74);
    private static readonly Color RedBack = Color.FromArgb(185, 28, 28);
    private static readonly Color SlateBack = Color.FromArgb(71, 85, 105);
    private static readonly Color DarkSlateBack = Color.FromArgb(51, 65, 85);

    private readonly DataGridView _grid = new();
    private readonly RichTextBox _terminal = new();
    private readonly TextBox _commandInput = new();
    private readonly Button _runButton = new();
    private readonly Button _stopButton = new();
    private readonly Button _restartButton = new();
    private readonly Button _clearButton = new();
    private readonly Button _addRowButton = new();
    private readonly Button _removeRowButton = new();
    private readonly Button _exportScriptButton = new();
    private readonly Button _importScriptButton = new();
    private readonly Label _statusLabel = new();
    private readonly SplitContainer _split = new();
    private readonly ToolTip _toolTip = new();

    private CmdSession? _session;
    private CancellationTokenSource? _macroCts;
    private bool _runningMacro;
    private bool _closing;

    private readonly List<string> _history = new();
    private int _historyIndex;
    private string _historyDraft = string.Empty;

    private readonly string _startDirectory;

    public MainForm()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _startDirectory = Directory.Exists(profile) ? profile : Environment.CurrentDirectory;

        Text = "CMD 宏终端";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1320, 800);
        MinimumSize = new Size(1100, 680);
        BackColor = Color.FromArgb(15, 23, 42);
        Font = new Font("Microsoft YaHei UI", 9F);
        KeyPreview = true;

        _split.Dock = DockStyle.Fill;
        _split.Orientation = Orientation.Vertical;
        _split.SplitterWidth = 6;
        // 注意：Panel1MinSize / Panel2MinSize 必须等 SplitContainer 有实际宽度后再设置（见 SetInitialSplitter）。
        // 在构造函数里（默认宽度 150）设置 360/500 会卡死在 SplitContainer 的内部布局逻辑中。
        _split.BackColor = Color.FromArgb(203, 213, 225);
        _split.Panel1.BackColor = TerminalBack;
        _split.Panel2.BackColor = MacroPanelBack;
        _split.Panel1.Controls.Add(BuildTerminalPanel());
        _split.Panel2.Controls.Add(BuildMacroPanel());

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0),
            Padding = new Padding(0),
            BackColor = ToolbarBack,
        };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        root.RowStyles.Add(new RowStyle(SizeType.Absolute, 56F));
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        root.Controls.Add(BuildToolbar(), 0, 0);
        root.Controls.Add(_split, 0, 1);
        Controls.Add(root);

        _grid.RowPostPaint += Grid_RowPostPaint;
        _runButton.Click += async (_, _) => await RunClickedAsync();
        _stopButton.Click += (_, _) => StopClicked();
        _restartButton.Click += (_, _) => RestartButtonClicked();
        _clearButton.Click += (_, _) => ClearTerminal();
        _addRowButton.Click += (_, _) => AddMacroRow(focusCommandCell: true);
        _removeRowButton.Click += (_, _) => RemoveSelectedRow();
        _exportScriptButton.Click += (_, _) => ExportMacroScript();
        _importScriptButton.Click += (_, _) => ImportMacroScript();
        _commandInput.KeyDown += CommandInput_KeyDown;
        FormClosing += MainForm_FormClosing;
        KeyDown += MainForm_KeyDown;
        Shown += MainForm_Shown;

        _toolTip.SetToolTip(_runButton, "校验右侧步骤并从编号 1 开始执行（编号 0 不执行；循环步骤会持续执行直到停止，F5）");
        _toolTip.SetToolTip(_stopButton, "停止当前宏，并重启 cmd 终端（Esc）");
        _toolTip.SetToolTip(_restartButton, "结束当前 cmd 会话并启动一个新的 cmd 会话");
        _toolTip.SetToolTip(_clearButton, "仅清空终端显示，不影响宏步骤");
        _toolTip.SetToolTip(_commandInput, "输入命令后按 Enter 发送给 cmd；↑/↓ 浏览历史；cls 清屏");
        _toolTip.SetToolTip(_addRowButton, "添加一行：编号 0（不执行，可改为 1 及以上），命令空白，等待 1000/1000 ms，下一个编号 -1");
        _toolTip.SetToolTip(_removeRowButton, "删除当前选中的步骤行");
        _toolTip.SetToolTip(_exportScriptButton, "把当前全部宏步骤导出为 txt 文本文件（UTF-8 表头 + 每步一行 CSV）");
        _toolTip.SetToolTip(_importScriptButton, "从导出的 txt 文本文件导入宏步骤（将替换当前表格内容）");

        // 初始默认行：编号 0（不执行），命令空白，等待 1000/1000 ms，下一个编号 -1
        AddMacroRow(focusCommandCell: false);
        SetRunningState(false);
        UpdateStatus("正在启动终端...");

        // 代码构建的窗体必须显式启用 DPI 缩放，并且要放在所有子控件创建之后：
        // 若在子控件创建前设置，WinForms 会提前完成一次空缩放，之后添加的控件在高 DPI 下不会放大。
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
    }

    // =====================================================================
    // 界面构建
    // =====================================================================

    private Control BuildToolbar()
    {
        var bar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            BackColor = ToolbarBack,
            ColumnCount = 5,
            RowCount = 1,
            Padding = new Padding(12, 9, 12, 9),
            Margin = new Padding(0),
        };
        for (int i = 0; i < 4; i++)
        {
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        }
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        ConfigureToolbarButton(_runButton, "▶  Run", GreenBack, 108);
        ConfigureToolbarButton(_stopButton, "■  停止", SlateBack, 96);
        ConfigureToolbarButton(_restartButton, "重启终端", DarkSlateBack, 96);
        ConfigureToolbarButton(_clearButton, "清空终端", DarkSlateBack, 96);
        _clearButton.Margin = new Padding(0, 1, 0, 1);

        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.AutoSize = false;
        _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
        _statusLabel.ForeColor = Color.FromArgb(203, 213, 225);
        _statusLabel.Font = new Font("Microsoft YaHei UI", 9.5F);
        _statusLabel.AutoEllipsis = true;
        _statusLabel.Margin = new Padding(10, 0, 0, 0);
        _statusLabel.Text = "就绪";

        bar.Controls.Add(_runButton, 0, 0);
        bar.Controls.Add(_stopButton, 1, 0);
        bar.Controls.Add(_restartButton, 2, 0);
        bar.Controls.Add(_clearButton, 3, 0);
        bar.Controls.Add(_statusLabel, 4, 0);
        return bar;
    }

    private Control BuildTerminalPanel()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 2,
            BackColor = TerminalBack,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 44F));

        _terminal.Dock = DockStyle.Fill;
        _terminal.Margin = new Padding(0);
        _terminal.BorderStyle = BorderStyle.None;
        _terminal.BackColor = TerminalBack;
        _terminal.ForeColor = Color.FromArgb(220, 220, 220);
        _terminal.Font = new Font("Consolas", 11F);
        _terminal.ReadOnly = true;
        _terminal.WordWrap = false;
        _terminal.DetectUrls = false;
        _terminal.HideSelection = false;
        _terminal.ScrollBars = RichTextBoxScrollBars.Both;
        _terminal.MaxLength = int.MaxValue;

        var inputPanel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = InputBack,
            Margin = new Padding(0),
            Padding = new Padding(10, 6, 10, 8),
        };
        inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inputPanel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        inputPanel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        var prompt = new Label
        {
            Text = ">",
            AutoSize = false,
            Width = 18,
            Dock = DockStyle.Fill,
            ForeColor = Color.FromArgb(74, 222, 128),
            Font = new Font("Consolas", 12F, FontStyle.Bold),
            TextAlign = ContentAlignment.MiddleCenter,
            Margin = new Padding(0, 0, 8, 0),
        };

        _commandInput.Dock = DockStyle.Fill;
        _commandInput.AutoSize = false;
        _commandInput.BorderStyle = BorderStyle.None;
        _commandInput.BackColor = InputBack;
        _commandInput.ForeColor = Color.FromArgb(248, 250, 252);
        _commandInput.Font = new Font("Consolas", 11.5F);
        _commandInput.Margin = new Padding(0);
        _commandInput.PlaceholderText = "输入命令，按 Enter 发送给 cmd（宏运行时暂停输入；↑↓ 查看历史）";

        inputPanel.Controls.Add(prompt, 0, 0);
        inputPanel.Controls.Add(_commandInput, 1, 0);

        panel.Controls.Add(_terminal, 0, 0);
        panel.Controls.Add(inputPanel, 0, 1);
        return panel;
    }

    private Control BuildMacroPanel()
    {
        var panel = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 3,
            BackColor = MacroPanelBack,
            Margin = new Padding(0),
            Padding = new Padding(12, 10, 12, 10),
        };
        panel.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));
        panel.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 1,
            RowCount = 2,
            Margin = new Padding(0, 0, 0, 8),
            BackColor = Color.Transparent,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var title = new Label
        {
            Text = "宏步骤",
            AutoSize = true,
            Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold),
            ForeColor = Color.FromArgb(15, 23, 42),
            Margin = new Padding(0, 0, 0, 2),
        };
        var subtitle = new Label
        {
            Text = "从编号 1 开始执行（编号 0 不执行）· “下一个编号”指向下一步 · -1 表示结束 · 最左列为行号",
            AutoSize = true,
            Font = new Font("Microsoft YaHei UI", 8.5F),
            ForeColor = Color.FromArgb(100, 116, 139),
            Margin = new Padding(0),
        };
        header.Controls.Add(title, 0, 0);
        header.Controls.Add(subtitle, 0, 1);

        ConfigureGrid();

        // 底部操作区：左侧添加/删除行，右侧导出/导入 txt 宏脚本。
        var footer = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            RowCount = 1,
            BackColor = Color.Transparent,
            Margin = new Padding(0, 10, 0, 0),
            Padding = new Padding(0),
        };
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        footer.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        footer.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        var rowButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.LeftToRight,
            WrapContents = false,
            BackColor = Color.Transparent,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        ConfigureSmallButton(_addRowButton, "＋ 添加步骤", 112);
        ConfigureSmallButton(_removeRowButton, "－ 删除选中行", 124);
        _addRowButton.Margin = new Padding(0);
        _removeRowButton.Margin = new Padding(8, 0, 0, 0);
        rowButtons.Controls.Add(_addRowButton);
        rowButtons.Controls.Add(_removeRowButton);

        var scriptButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = Color.Transparent,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        ConfigureSmallButton(_exportScriptButton, "导出宏脚本", 112);
        ConfigureSmallButton(_importScriptButton, "导入宏脚本", 112);
        // RightToLeft 流式布局中先添加的按钮显示在最右侧；最终从左到右为“导出宏脚本”“导入宏脚本”。
        _importScriptButton.Margin = new Padding(0);
        _exportScriptButton.Margin = new Padding(0, 0, 8, 0);
        scriptButtons.Controls.Add(_importScriptButton);
        scriptButtons.Controls.Add(_exportScriptButton);

        footer.Controls.Add(rowButtons, 0, 0);
        footer.Controls.Add(scriptButtons, 1, 0);

        panel.Controls.Add(header, 0, 0);
        panel.Controls.Add(_grid, 0, 1);
        panel.Controls.Add(footer, 0, 2);
        return panel;
    }

    private void ConfigureGrid()
    {
        _grid.Dock = DockStyle.Fill;
        _grid.Margin = new Padding(0);
        _grid.AllowUserToAddRows = false;
        _grid.AllowUserToDeleteRows = false;
        _grid.AllowUserToResizeRows = false;
        _grid.AllowUserToOrderColumns = false;
        _grid.RowHeadersVisible = true;
        _grid.RowHeadersWidth = 42;
        _grid.RowHeadersWidthSizeMode = DataGridViewRowHeadersWidthSizeMode.DisableResizing;
        _grid.MultiSelect = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        _grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
        _grid.RowTemplate.Height = 34;
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _grid.ColumnHeadersHeight = 48;
        _grid.EnableHeadersVisualStyles = false;
        _grid.BackgroundColor = Color.White;
        _grid.BorderStyle = BorderStyle.FixedSingle;
        _grid.CellBorderStyle = DataGridViewCellBorderStyle.Single;
        _grid.GridColor = Color.FromArgb(226, 232, 240);
        _grid.ShowCellToolTips = true;
        _grid.ShowEditingIcon = false;
        _grid.ClipboardCopyMode = DataGridViewClipboardCopyMode.EnableWithoutHeaderText;

        _grid.ColumnHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.FromArgb(226, 232, 240),
            ForeColor = Color.FromArgb(15, 23, 42),
            SelectionBackColor = Color.FromArgb(226, 232, 240),
            SelectionForeColor = Color.FromArgb(15, 23, 42),
            Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold),
            Alignment = DataGridViewContentAlignment.MiddleCenter,
            WrapMode = DataGridViewTriState.True,
        };
        _grid.DefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.White,
            ForeColor = Color.FromArgb(15, 23, 42),
            SelectionBackColor = Color.FromArgb(219, 234, 254),
            SelectionForeColor = Color.FromArgb(15, 23, 42),
            Font = new Font("Microsoft YaHei UI", 9.5F),
            Padding = new Padding(4, 0, 4, 0),
        };
        _grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(248, 250, 252);
        _grid.RowHeadersDefaultCellStyle = new DataGridViewCellStyle
        {
            BackColor = Color.FromArgb(241, 245, 249),
            ForeColor = Color.FromArgb(71, 85, 105),
            SelectionBackColor = Color.FromArgb(226, 232, 240),
            SelectionForeColor = Color.FromArgb(15, 23, 42),
            Font = new Font("Microsoft YaHei UI", 8.5F),
            Alignment = DataGridViewContentAlignment.MiddleCenter,
        };

        DataGridViewTextBoxColumn idColumn = TextColumn("colId", "编号", 58);
        idColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

        DataGridViewTextBoxColumn commandColumn = TextColumn("colCommand", "命令字符串", 200);
        commandColumn.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        commandColumn.MinimumWidth = 140;
        commandColumn.DefaultCellStyle.Font = new Font("Consolas", 10F);
        commandColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;

        DataGridViewTextBoxColumn minColumn = TextColumn("colMin", "最小等待\n(ms)", 86);
        minColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

        DataGridViewTextBoxColumn maxColumn = TextColumn("colMax", "最大等待\n(ms)", 86);
        maxColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

        DataGridViewTextBoxColumn nextColumn = TextColumn("colNext", "下一个编号\n(-1 结束)", 104);
        nextColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

        _grid.Columns.AddRange(idColumn, commandColumn, minColumn, maxColumn, nextColumn);
    }

    private static DataGridViewTextBoxColumn TextColumn(string name, string header, int width) => new()
    {
        Name = name,
        HeaderText = header,
        Width = width,
        MinimumWidth = 50,
        Resizable = DataGridViewTriState.False,
        SortMode = DataGridViewColumnSortMode.NotSortable,
        AutoSizeMode = DataGridViewAutoSizeColumnMode.None,
        ReadOnly = false,
    };

    private static void ConfigureToolbarButton(Button button, string text, Color backColor, int width)
    {
        button.Text = text;
        button.Width = width;
        button.Height = 36;
        button.Anchor = AnchorStyles.Top | AnchorStyles.Bottom;
        button.Margin = new Padding(0, 1, 8, 1);
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 0;
        button.FlatAppearance.MouseOverBackColor = ControlPaint.Light(backColor, 0.15f);
        button.FlatAppearance.MouseDownBackColor = ControlPaint.Dark(backColor, 0.05f);
        button.BackColor = backColor;
        button.ForeColor = Color.White;
        button.Font = new Font("Microsoft YaHei UI", 10F, FontStyle.Bold);
        button.Cursor = Cursors.Hand;
        button.UseVisualStyleBackColor = false;
        button.TabStop = false;
    }

    private static void ConfigureSmallButton(Button button, string text, int width)
    {
        button.Text = text;
        button.Width = width;
        button.Height = 34;
        button.FlatStyle = FlatStyle.Flat;
        button.FlatAppearance.BorderSize = 1;
        button.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
        button.FlatAppearance.MouseOverBackColor = Color.FromArgb(241, 245, 249);
        button.FlatAppearance.MouseDownBackColor = Color.FromArgb(226, 232, 240);
        button.BackColor = Color.White;
        button.ForeColor = Color.FromArgb(15, 23, 42);
        button.Font = new Font("Microsoft YaHei UI", 9F);
        button.Cursor = Cursors.Hand;
        button.UseVisualStyleBackColor = false;
        button.TabStop = false;
    }

    private void Grid_RowPostPaint(object? sender, DataGridViewRowPostPaintEventArgs e)
    {
        if (e.RowIndex < 0 || e.RowIndex >= _grid.Rows.Count)
        {
            return;
        }

        string text = (e.RowIndex + 1).ToString(CultureInfo.InvariantCulture);
        Rectangle bounds = new(e.RowBounds.Left, e.RowBounds.Top, _grid.RowHeadersWidth, e.RowBounds.Height);
        Color color = _grid.Rows[e.RowIndex].Selected
            ? Color.FromArgb(15, 23, 42)
            : Color.FromArgb(71, 85, 105);
        Font font = _grid.RowHeadersDefaultCellStyle.Font ?? _grid.Font;
        TextRenderer.DrawText(
            e.Graphics,
            text,
            font,
            bounds,
            color,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    // =====================================================================
    // 生命周期 / 终端会话
    // =====================================================================

    private void MainForm_Shown(object? sender, EventArgs e)
    {
        ApplyGridDpiMetrics();
        SetInitialSplitter();
        RestartSession();
        _commandInput.Focus();
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyGridDpiMetrics();
    }

    /// <summary>
    /// DataGridView 的列宽、行高、表头高度不会随窗体的 DPI 自动缩放（字体却会按磅值放大），
    /// 高 DPI 下会导致表头文字被裁切，因此按当前 DPI 显式设置这些像素尺寸。
    /// </summary>
    private void ApplyGridDpiMetrics()
    {
        int rowHeight = LogicalToDeviceUnits(34);
        _grid.RowHeadersWidth = LogicalToDeviceUnits(42);
        _grid.RowTemplate.Height = rowHeight;
        _grid.ColumnHeadersHeight = LogicalToDeviceUnits(48);

        foreach (DataGridViewRow row in _grid.Rows)
        {
            row.Height = rowHeight;
        }

        SetColumnWidth("colId", LogicalToDeviceUnits(58));
        SetColumnWidth("colMin", LogicalToDeviceUnits(86));
        SetColumnWidth("colMax", LogicalToDeviceUnits(86));
        SetColumnWidth("colNext", LogicalToDeviceUnits(104));

        if (_grid.Columns["colCommand"] is DataGridViewColumn commandColumn)
        {
            commandColumn.MinimumWidth = LogicalToDeviceUnits(140);
        }
    }

    private void SetColumnWidth(string columnName, int width)
    {
        if (_grid.Columns[columnName] is DataGridViewColumn column)
        {
            column.Width = width;
        }
    }

    private void SetInitialSplitter()
    {
        int width = _split.Width;
        if (width <= 0)
        {
            return;
        }

        // 运行期设置的像素值不会再被 WinForms 自动缩放，这里手动按当前 DPI 换算逻辑像素。
        // 右侧最小 560 逻辑像素，保证 5 列在最小窗口下仍不需要横向滚动。
        _split.Panel1MinSize = LogicalToDeviceUnits(360);
        _split.Panel2MinSize = LogicalToDeviceUnits(560);

        int min = _split.Panel1MinSize;
        int max = width - _split.Panel2MinSize - _split.SplitterWidth;
        if (max < min)
        {
            _split.Panel2MinSize = Math.Max(LogicalToDeviceUnits(320), width - min - _split.SplitterWidth);
            max = width - _split.Panel2MinSize - _split.SplitterWidth;
        }

        int wanted = (int)(width * 0.52);
        _split.SplitterDistance = Math.Clamp(wanted, min, Math.Max(min, max));
    }

    /// <summary>
    /// 同步替换当前 cmd 会话：先让旧会话失联并释放（自动忽略旧输出），再启动新 cmd。
    /// 仅在 UI 线程调用。
    /// </summary>
    private void RestartSession()
    {
        if (_closing)
        {
            return;
        }

        CmdSession? old = _session;
        _session = null;
        if (old is not null)
        {
            old.Dispose();
        }

        var session = new CmdSession(_startDirectory);
        _session = session;
        session.Output += text => OnSessionOutput(session, text);
        session.Exited += () => OnSessionExited(session);

        try
        {
            session.Start();
            if (!_runningMacro)
            {
                UpdateStatus("就绪");
            }
        }
        catch (Exception ex)
        {
            _session = null;
            session.Dispose();
            UpdateStatus("终端启动失败");
            AppendTerminalText($"[无法启动 cmd：{ex.Message}] 请点击“重启终端”重试。\n");
        }
    }

    private void OnSessionOutput(CmdSession sender, string text)
    {
        if (_closing || !ReferenceEquals(sender, _session) || IsDisposed)
        {
            return;
        }

        try
        {
            if (InvokeRequired)
            {
                if (!IsHandleCreated)
                {
                    return;
                }

                BeginInvoke(() => AppendSessionOutput(sender, text));
            }
            else
            {
                AppendSessionOutput(sender, text);
            }
        }
        catch (InvalidOperationException)
        {
            // 窗口正在关闭或已释放（ObjectDisposedException 是 InvalidOperationException 的子类）
        }
    }

    private void AppendSessionOutput(CmdSession sender, string text)
    {
        if (_closing || IsDisposed || !ReferenceEquals(sender, _session))
        {
            return;
        }

        AppendTerminalText(text);
    }

    private void OnSessionExited(CmdSession sender)
    {
        if (_closing)
        {
            return;
        }

        try
        {
            if (!IsHandleCreated || IsDisposed)
            {
                return;
            }

            BeginInvoke(() =>
            {
                if (_closing || IsDisposed || !ReferenceEquals(sender, _session))
                {
                    return;
                }

                AppendTerminalText("[正在重新启动 cmd...]\n");
                RestartSession();
                if (!_runningMacro)
                {
                    _commandInput.Focus();
                }
            });
        }
        catch (InvalidOperationException)
        {
            // 窗口正在关闭或已释放
        }
    }

    private void MainForm_FormClosing(object? sender, FormClosingEventArgs e)
    {
        _closing = true;
        try
        {
            _macroCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 忽略
        }

        CmdSession? session = _session;
        _session = null;
        session?.Dispose();
    }

    private void MainForm_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape && _runningMacro)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            StopClicked();
        }
        else if (e.KeyCode == Keys.F5 && !_runningMacro)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            _ = RunClickedAsync();
        }
    }

    // =====================================================================
    // 终端输出 / 交互输入
    // =====================================================================

    private void AppendTerminalText(string text)
    {
        if (string.IsNullOrEmpty(text) || _terminal.IsDisposed)
        {
            return;
        }

        const int maxChars = 250_000;
        const int trimChars = 80_000;

        if (_terminal.TextLength + text.Length > maxChars)
        {
            int remove = _terminal.TextLength + text.Length - maxChars + trimChars;
            if (remove > 0)
            {
                remove = Math.Min(remove, _terminal.TextLength);
                _terminal.Select(0, remove);
                _terminal.SelectedText = string.Empty;
            }
        }

        _terminal.AppendText(text);
        _terminal.SelectionStart = _terminal.TextLength;
        _terminal.SelectionLength = 0;
        _terminal.ScrollToCaret();
    }

    private void ClearTerminal()
    {
        _terminal.Clear();
        if (!_runningMacro)
        {
            _commandInput.Focus();
        }
    }

    private void RestartButtonClicked()
    {
        if (_runningMacro || _closing)
        {
            return;
        }

        AppendTerminalText("[正在重启终端...]\n");
        RestartSession();
        _commandInput.Focus();
    }

    private void CommandInput_KeyDown(object? sender, KeyEventArgs e)
    {
        if (_runningMacro)
        {
            return;
        }

        if (e.KeyCode == Keys.Enter)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            _ = SendInteractiveAsync();
        }
        else if (e.KeyCode == Keys.Up)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            NavigateHistory(-1);
        }
        else if (e.KeyCode == Keys.Down)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;
            NavigateHistory(1);
        }
    }

    private async Task SendInteractiveAsync()
    {
        if (_runningMacro)
        {
            return;
        }

        string command = _commandInput.Text;
        _commandInput.Clear();
        string trimmed = command.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        AddHistory(command);

        // 重定向的 cmd 无法真正清屏，这里在界面层处理。
        if (string.Equals(trimmed, "cls", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "clear", StringComparison.OrdinalIgnoreCase))
        {
            _terminal.Clear();
            AppendTerminalText($"> {trimmed}\n");
            return;
        }

        CmdSession? session = _session;
        if (session is null || !session.IsRunning)
        {
            AppendTerminalText("[cmd 未运行，正在重新启动终端...]\n");
            RestartSession();
            return;
        }

        try
        {
            await session.SendInteractiveAsync(command);
        }
        catch (Exception ex)
        {
            UpdateStatus("发送失败：" + ex.Message);
            AppendTerminalText($"[发送失败] {ex.Message}\n");
        }
    }

    private void AddHistory(string command)
    {
        if (_history.Count == 0 || _history[^1] != command)
        {
            _history.Add(command);
            if (_history.Count > 200)
            {
                _history.RemoveAt(0);
            }
        }

        _historyIndex = _history.Count;
        _historyDraft = string.Empty;
    }

    private void NavigateHistory(int delta)
    {
        if (_history.Count == 0)
        {
            return;
        }

        if (delta < 0)
        {
            if (_historyIndex == _history.Count)
            {
                _historyDraft = _commandInput.Text;
            }

            if (_historyIndex > 0)
            {
                _historyIndex--;
            }
        }
        else
        {
            if (_historyIndex < _history.Count - 1)
            {
                _historyIndex++;
            }
            else
            {
                _historyIndex = _history.Count;
            }
        }

        _commandInput.Text = _historyIndex >= _history.Count ? _historyDraft : _history[_historyIndex];
        _commandInput.SelectionStart = _commandInput.TextLength;
    }

    // =====================================================================
    // 宏步骤表格
    // =====================================================================

    private void AddMacroRow(bool focusCommandCell)
    {
        if (_runningMacro)
        {
            return;
        }

        // 默认值：编号 0（不执行），命令空白，等待 1000/1000 ms，下一个编号 -1
        int index = _grid.Rows.Add("0", string.Empty, "1000", "1000", "-1");
        _grid.Rows[index].Height = LogicalToDeviceUnits(34);

        if (focusCommandCell && _grid.IsHandleCreated)
        {
            DataGridViewRow row = _grid.Rows[index];
            _grid.ClearSelection();
            _grid.CurrentCell = row.Cells[ColCommand];
            _grid.Focus();
            if (!row.Displayed)
            {
                _grid.FirstDisplayedScrollingRowIndex = index;
            }

            _grid.BeginEdit(false);
        }
    }

    private void RemoveSelectedRow()
    {
        if (_runningMacro)
        {
            return;
        }

        _grid.EndEdit();
        DataGridViewRow? current = _grid.CurrentRow;
        if (current is null)
        {
            return;
        }

        int index = current.Index;
        _grid.Rows.RemoveAt(index);

        if (_grid.Rows.Count > 0)
        {
            int next = Math.Min(index, _grid.Rows.Count - 1);
            _grid.CurrentCell = _grid.Rows[next].Cells[ColCommand];
        }

        _grid.Focus();
    }

    private void ExportMacroScript()
    {
        if (_runningMacro || _closing)
        {
            return;
        }

        List<MacroRowData> rows = ReadRowsFromGrid();
        if (rows.Count == 0)
        {
            MessageBox.Show(
                this,
                "当前没有宏步骤，无法导出。",
                "导出宏脚本",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Title = "导出宏脚本",
            Filter = "文本文件 (*.txt)|*.txt",
            DefaultExt = "txt",
            AddExtension = true,
            OverwritePrompt = true,
            RestoreDirectory = true,
            FileName = "宏脚本.txt",
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            MacroScriptFile.Write(dialog.FileName, rows);
            UpdateStatus($"已导出 {rows.Count} 条宏步骤");
            MessageBox.Show(
                this,
                $"已导出 {rows.Count} 条宏步骤到：{Environment.NewLine}{dialog.FileName}",
                "导出宏脚本",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            UpdateStatus("导出失败");
            MessageBox.Show(
                this,
                $"导出宏脚本失败：{ex.Message}",
                "导出宏脚本",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        _grid.Focus();
    }

    private void ImportMacroScript()
    {
        if (_runningMacro || _closing)
        {
            return;
        }

        using var dialog = new OpenFileDialog
        {
            Title = "导入宏脚本",
            Filter = "文本文件 (*.txt)|*.txt",
            DefaultExt = "txt",
            CheckFileExists = true,
            Multiselect = false,
            RestoreDirectory = true,
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        MacroScriptParseResult parsed;
        try
        {
            string text = MacroScriptFile.Read(dialog.FileName);
            parsed = MacroScriptFile.Parse(text);
        }
        catch (Exception ex)
        {
            UpdateStatus("导入失败");
            MessageBox.Show(
                this,
                $"导入宏脚本失败：{ex.Message}",
                "导入宏脚本",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }

        if (!parsed.IsSuccess)
        {
            UpdateStatus($"导入失败：发现 {parsed.Errors.Count} 个问题");
            ShowImportErrors(parsed.Errors);
            return;
        }

        ReplaceRows(parsed.Rows);
        UpdateStatus($"已导入 {parsed.Rows.Count} 条宏步骤");
        MessageBox.Show(
            this,
            $"已导入 {parsed.Rows.Count} 条宏步骤。",
            "导入宏脚本",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private void ReplaceRows(IReadOnlyList<MacroRowData> rows)
    {
        _grid.EndEdit();
        _grid.Rows.Clear();
        foreach (MacroRowData row in rows)
        {
            int index = _grid.Rows.Add(row.Id, row.Command, row.Min, row.Max, row.Next);
            _grid.Rows[index].Height = LogicalToDeviceUnits(34);
        }

        if (_grid.Rows.Count > 0)
        {
            _grid.ClearSelection();
            _grid.CurrentCell = _grid.Rows[0].Cells[ColId];
        }

        _grid.Focus();
    }

    private void ShowImportErrors(IReadOnlyList<string> errors)
    {
        const int maxShown = 20;
        var builder = new StringBuilder();
        builder.Append("无法导入，请先修正文件中的以下问题：").Append(Environment.NewLine).Append(Environment.NewLine);
        for (int i = 0; i < errors.Count && i < maxShown; i++)
        {
            builder.Append("• ").Append(errors[i]).Append(Environment.NewLine);
        }

        if (errors.Count > maxShown)
        {
            builder.Append("……另有 ").Append(errors.Count - maxShown).Append(" 个问题未列出。").Append(Environment.NewLine);
        }

        MessageBox.Show(
            this,
            builder.ToString().TrimEnd(),
            "导入宏脚本失败",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);
    }

    private List<MacroRowData> ReadRowsFromGrid()
    {
        _grid.EndEdit();
        var rows = new List<MacroRowData>(_grid.Rows.Count);
        for (int i = 0; i < _grid.Rows.Count; i++)
        {
            DataGridViewCellCollection cells = _grid.Rows[i].Cells;
            rows.Add(new MacroRowData
            {
                RowNumber = i + 1,
                Id = CellText(cells[ColId]),
                Command = CellText(cells[ColCommand]),
                Min = CellText(cells[ColMin]),
                Max = CellText(cells[ColMax]),
                Next = CellText(cells[ColNext]),
            });
        }

        return rows;
    }

    private static string CellText(DataGridViewCell cell) => cell.Value?.ToString() ?? string.Empty;

    // =====================================================================
    // Run / Stop / 校验提示
    // =====================================================================

    private void SetRunningState(bool running)
    {
        _runningMacro = running;

        _runButton.Enabled = !running;
        _runButton.BackColor = running ? SlateBack : GreenBack;
        _runButton.ForeColor = running ? Color.FromArgb(148, 163, 184) : Color.White;

        _stopButton.Enabled = running;
        _stopButton.BackColor = running ? RedBack : SlateBack;
        _stopButton.ForeColor = running ? Color.White : Color.FromArgb(148, 163, 184);

        _restartButton.Enabled = !running;
        _addRowButton.Enabled = !running;
        _removeRowButton.Enabled = !running;
        _exportScriptButton.Enabled = !running;
        _importScriptButton.Enabled = !running;
        _grid.ReadOnly = running;
        _commandInput.Enabled = !running;
    }

    private void UpdateStatus(string text)
    {
        _statusLabel.Text = text;
    }

    private async Task RunClickedAsync()
    {
        if (_runningMacro || _closing)
        {
            return;
        }

        List<MacroRowData> rows = ReadRowsFromGrid();
        PlanResult result = MacroPlanner.Build(rows);
        if (!result.IsValid || result.Plan is null)
        {
            ShowValidationErrors(result.Errors);
            return;
        }

        CmdSession? session = _session;
        if (session is null || !session.IsRunning)
        {
            MessageBox.Show(
                this,
                "cmd 终端尚未启动或已退出，正在重新启动，请稍后再试。",
                "无法执行",
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            RestartSession();
            return;
        }

        ExecutionPlan plan = result.Plan;
        var cts = new CancellationTokenSource();
        _macroCts = cts;
        CancellationToken token = cts.Token;

        bool looping = plan.IsLooping;
        SetRunningState(true);
        UpdateStatus(looping
            ? $"开始循环执行（共 {plan.Steps.Count} 步，点击停止或按 Esc 结束）..."
            : $"开始执行，共 {plan.Steps.Count} 步...");

        bool completed = false;
        string? errorMessage = null;

        try
        {
            await MacroRunner.RunAsync(
                plan,
                (command, ct) => session.ExecuteAsync(command, ct),
                (ms, ct) => Task.Delay(ms, ct),
                progress =>
                {
                    if (progress.Phase == MacroPhase.Executing)
                    {
                        UpdateStatus(looping
                            ? $"循环执行第 {progress.StepNumber} 条 · 编号 {progress.Step.Id} · {Shorten(progress.Step.Command, 48)}"
                            : $"正在执行 {progress.StepNumber}/{progress.TotalSteps} · 编号 {progress.Step.Id} · {Shorten(progress.Step.Command, 48)}");
                    }
                    else
                    {
                        UpdateStatus(looping
                            ? $"等待 {progress.DelayMs} ms · 第 {progress.StepNumber} 条（循环中）· 编号 {progress.Step.Id}"
                            : $"等待 {progress.DelayMs} ms · {progress.StepNumber}/{progress.TotalSteps} · 编号 {progress.Step.Id}");
                    }
                },
                token);

            completed = true;
            UpdateStatus($"命令执行完毕（共 {plan.Steps.Count} 步）");
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // 用户点击“停止”或按 Esc：无论是取消等待还是重启会话导致的异常，都按“已停止”处理。
            UpdateStatus("已停止");
        }
        catch (Exception ex)
        {
            UpdateStatus("执行中断");
            errorMessage = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_macroCts, cts))
            {
                _macroCts = null;
            }

            cts.Dispose();

            if (!_closing)
            {
                SetRunningState(false);
            }
        }

        if (_closing)
        {
            return;
        }

        if (completed)
        {
            ShowCompletion(plan);
        }
        else if (errorMessage is not null)
        {
            MessageBox.Show(
                this,
                $"执行中断：{errorMessage}",
                "CMD 宏",
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        _commandInput.Focus();
    }

    private void StopClicked()
    {
        if (!_runningMacro || _macroCts is null)
        {
            return;
        }

        _stopButton.Enabled = false;
        UpdateStatus("正在停止并重启终端...");
        _macroCts.Cancel();

        // 被停止的命令可能正阻塞在输入读取上（例如 pause），仅取消等待不够，
        // 因此直接结束旧会话并换一个新 cmd。
        AppendTerminalText("[已停止，正在重新启动 cmd...]\n");
        RestartSession();
    }

    private void ShowValidationErrors(IReadOnlyList<ValidationIssue> errors)
    {
        UpdateStatus($"校验失败：发现 {errors.Count} 个问题");

        const int maxShown = 20;
        var builder = new StringBuilder();
        builder.Append("无法执行，请先修正以下问题：").Append(Environment.NewLine).Append(Environment.NewLine);
        for (int i = 0; i < errors.Count && i < maxShown; i++)
        {
            builder.Append("• ").Append(errors[i].Display).Append(Environment.NewLine);
        }

        if (errors.Count > maxShown)
        {
            builder.Append("……另有 ").Append(errors.Count - maxShown).Append(" 个问题未列出。").Append(Environment.NewLine);
        }

        MessageBox.Show(
            this,
            builder.ToString().TrimEnd(),
            "宏校验失败",
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);

        ValidationIssue? first = errors.FirstOrDefault(e => e.RowNumber is int row && row >= 1 && row <= _grid.Rows.Count);
        if (first?.RowNumber is int rowNumber)
        {
            int column = ColumnIndexForField(first.Field);
            _grid.CurrentCell = _grid.Rows[rowNumber - 1].Cells[column];
            _grid.Focus();
        }
    }

    private static int ColumnIndexForField(string field) => field switch
    {
        MacroField.Id => ColId,
        MacroField.Command => ColCommand,
        MacroField.Min => ColMin,
        MacroField.Max => ColMax,
        MacroField.Next => ColNext,
        _ => ColCommand,
    };

    private void ShowCompletion(ExecutionPlan plan)
    {
        string order = string.Join(" → ", plan.Steps.Select(s => s.Id));
        var builder = new StringBuilder();
        builder.Append("命令执行完毕。").Append(Environment.NewLine).Append(Environment.NewLine);
        builder.Append("共执行 ").Append(plan.Steps.Count).Append(" 条命令。").Append(Environment.NewLine);
        builder.Append("执行顺序：").Append(order).Append(Environment.NewLine);
        builder.Append("每条命令后的随机等待（含最后一步）均已完成。");

        if (plan.UnreferencedRowNumbers.Count > 0)
        {
            builder.Append(Environment.NewLine).Append(Environment.NewLine);
            builder.Append("提示：第 ")
                .Append(string.Join("、", plan.UnreferencedRowNumbers))
                .Append(" 行未被引用，未执行。");
        }

        MessageBox.Show(
            this,
            builder.ToString(),
            "CMD 宏",
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private static string Shorten(string text, int maxLength)
    {
        string singleLine = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return singleLine.Length <= maxLength ? singleLine : singleLine[..maxLength] + "…";
    }
}
