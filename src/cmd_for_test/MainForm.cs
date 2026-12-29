using System.Diagnostics;
using System.Globalization;
using System.Text;
using CmdForTest.Core;

namespace CmdForTest;

public sealed class MainForm : Form
{
    private const int ColCommand = 0;
    private const int ColMin = 1;
    private const int ColMax = 2;
    private const int ColActualDelay = 3;
    private const int ColKeyword = 4;

    private const string DocumentationUrl = "https://gitee.com/nsynet/cmd_for_test";

    private static readonly Color ToolbarBack = Color.FromArgb(17, 24, 39);
    private static readonly Color TerminalBack = Color.FromArgb(12, 12, 12);
    private static readonly Color InputBack = Color.FromArgb(24, 32, 46);
    private static readonly Color MacroPanelBack = Color.FromArgb(248, 250, 252);
    private static readonly Color GreenBack = Color.FromArgb(22, 163, 74);
    private static readonly Color RedBack = Color.FromArgb(185, 28, 28);
    private static readonly Color AmberBack = Color.FromArgb(180, 83, 9);
    private static readonly Color SlateBack = Color.FromArgb(71, 85, 105);
    private static readonly Color DarkSlateBack = Color.FromArgb(51, 65, 85);
    private static readonly Color DisabledButtonForeColor = Color.FromArgb(148, 163, 184);

    private readonly DataGridView _grid = new();
    private readonly RichTextBox _terminal = new();
    private readonly TextBox _commandInput = new();
    private readonly Label _serialPortLabel = new();
    private readonly TextBox _serialPortInput = new();
    private readonly Label _serialPortHintLabel = new();
    private readonly Button _runButton = new();
    private readonly Button _pauseButton = new();
    private readonly Button _stopButton = new();
    private readonly Button _restartButton = new();
    private readonly Button _clearButton = new();
    private readonly Button _docButton = new();
    private readonly Button _languageButton = new();
    private readonly CheckBox _saveTerminalLogCheckBox = new();
    private readonly Button _addRowButton = new();
    private readonly Button _removeRowButton = new();
    private readonly Button _moveUpButton = new();
    private readonly Button _moveDownButton = new();
    private readonly Button _exportScriptButton = new();
    private readonly Button _importScriptButton = new();
    private readonly Label _statusLabel = new();
    private readonly Label _macroTitleLabel = new();
    private readonly SplitContainer _split = new();
    private readonly ToolTip _toolTip = new();

    private enum StatusNotice
    {
        None,
        Paused,
        Stopped,
    }

    private CmdSession? _session;
    private TerminalLogFile? _terminalLog;
    private bool _updatingLogCheckBox;
    private CancellationTokenSource? _macroCts;
    private MacroPauseController? _macroPause;
    private bool _runningMacro;
    private bool _pausedMacro;
    private int _highlightedRowIndex = -1;
    private readonly List<int> _executedRowNumbers = new();
    private bool _closing;
    private StatusNotice _statusNotice = StatusNotice.None;

    private static string T(string chinese, string english) => UiText.Pick(chinese, english);

    private readonly List<string> _history = new();
    private int _historyIndex;
    private string _historyDraft = string.Empty;

    private readonly string _startDirectory;

    public MainForm()
    {
        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _startDirectory = Directory.Exists(profile) ? profile : Environment.CurrentDirectory;

        Text = T("CMD 宏终端 by Deepseek", "CMD Macro Terminal by Deepseek");
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1400, 820);
        MinimumSize = new Size(1240, 700);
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

        _grid.SelectionChanged += (_, _) => UpdateMoveButtonStates();
        _grid.CurrentCellChanged += (_, _) => UpdateMoveButtonStates();
        _runButton.Click += async (_, _) => await RunClickedAsync();
        _pauseButton.Click += (_, _) => PauseClicked();
        _stopButton.Click += (_, _) => StopClicked();
        _restartButton.Click += (_, _) => RestartButtonClicked();
        _clearButton.Click += (_, _) => ClearTerminal();
        _docButton.Click += (_, _) => OpenDocumentation();
        _languageButton.Click += (_, _) => ToggleLanguage();
        _saveTerminalLogCheckBox.CheckedChanged += SaveTerminalLogCheckBox_CheckedChanged;
        _addRowButton.Click += (_, _) => AddMacroRow(focusCommandCell: true);
        _removeRowButton.Click += (_, _) => RemoveSelectedRow();
        _moveUpButton.Click += (_, _) => MoveSelectedRow(-1);
        _moveDownButton.Click += (_, _) => MoveSelectedRow(1);
        _exportScriptButton.Click += (_, _) => ExportMacroScript();
        _importScriptButton.Click += (_, _) => ImportMacroScript();
        _commandInput.KeyDown += CommandInput_KeyDown;
        FormClosing += MainForm_FormClosing;
        KeyDown += MainForm_KeyDown;
        Shown += MainForm_Shown;

        // 初始默认行：命令/最小等待/最大等待/跳转关键字均空白（空白占位行，Run 时跳过；
        // 填入命令后即按表格顺序执行，等待空白按 1000 ms；跳转关键字只可填 RANDOM、_LOOP 或 GOTO_LOOP）
        AddMacroRow(focusCommandCell: false);
        SetRunningState(false);
        ApplyLanguage();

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
            ColumnCount = 9,
            RowCount = 1,
            Padding = new Padding(12, 9, 12, 9),
            Margin = new Padding(0),
        };
        for (int i = 0; i < 8; i++)
        {
            bar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        }
        bar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        bar.RowStyles.Add(new RowStyle(SizeType.Percent, 100F));

        ConfigureToolbarButton(_runButton, T("▶  Run", "▶  Run"), GreenBack, 108);
        ConfigureToolbarButton(_pauseButton, T("暂停", "Pause"), AmberBack, 96);
        ConfigureToolbarButton(_stopButton, T("■  停止", "■  Stop"), SlateBack, 96);
        ConfigureToolbarButton(_restartButton, T("重启终端", "Restart"), DarkSlateBack, 96);
        ConfigureToolbarButton(_clearButton, T("清空终端", "Clear"), DarkSlateBack, 96);
        ConfigureToolbarButton(_docButton, T("说明文档", "Documentation"), DarkSlateBack, 120);
        _docButton.Name = "documentationButton";
        ConfigureToolbarButton(_languageButton, T("English", "中文"), DarkSlateBack, 96);
        _languageButton.Margin = new Padding(0, 1, 8, 1);

        _saveTerminalLogCheckBox.Name = "saveTerminalLogCheckBox";
        _saveTerminalLogCheckBox.Text = T("保存终端日志", "Save Terminal Log");
        _saveTerminalLogCheckBox.AutoSize = true;
        _saveTerminalLogCheckBox.Anchor = AnchorStyles.Left;
        _saveTerminalLogCheckBox.ForeColor = Color.FromArgb(226, 232, 240);
        _saveTerminalLogCheckBox.BackColor = ToolbarBack;
        _saveTerminalLogCheckBox.UseVisualStyleBackColor = false;
        _saveTerminalLogCheckBox.Font = new Font("Microsoft YaHei UI", 9.5F);
        _saveTerminalLogCheckBox.Cursor = Cursors.Hand;
        _saveTerminalLogCheckBox.Margin = new Padding(0, 0, 12, 0);
        _saveTerminalLogCheckBox.TabStop = false;
        _saveTerminalLogCheckBox.Checked = false;

        _statusLabel.Name = "statusLabel";
        _statusLabel.Dock = DockStyle.Fill;
        _statusLabel.AutoSize = false;
        _statusLabel.TextAlign = ContentAlignment.MiddleLeft;
        _statusLabel.ForeColor = Color.FromArgb(203, 213, 225);
        _statusLabel.Font = new Font("Microsoft YaHei UI", 9.5F);
        _statusLabel.AutoEllipsis = true;
        _statusLabel.Margin = new Padding(10, 0, 0, 0);
        _statusLabel.Text = string.Empty;

        bar.Controls.Add(_runButton, 0, 0);
        bar.Controls.Add(_pauseButton, 1, 0);
        bar.Controls.Add(_stopButton, 2, 0);
        bar.Controls.Add(_restartButton, 3, 0);
        bar.Controls.Add(_clearButton, 4, 0);
        bar.Controls.Add(_docButton, 5, 0);
        bar.Controls.Add(_languageButton, 6, 0);
        bar.Controls.Add(_saveTerminalLogCheckBox, 7, 0);
        bar.Controls.Add(_statusLabel, 8, 0);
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

        _commandInput.Name = "commandInput";
        _commandInput.Dock = DockStyle.Fill;
        _commandInput.AutoSize = false;
        _commandInput.BorderStyle = BorderStyle.None;
        _commandInput.BackColor = InputBack;
        _commandInput.ForeColor = Color.FromArgb(248, 250, 252);
        _commandInput.Font = new Font("Consolas", 11.5F);
        _commandInput.Margin = new Padding(0);
        _commandInput.PlaceholderText = T(
            "输入命令，按 Enter 发送给 cmd（宏运行时暂停输入；↑↓ 查看历史）",
            "Type a command and press Enter to send it to cmd (input is disabled while a macro runs; ↑↓ browse history)");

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

        // 标题行：左侧“宏步骤”，右侧串口号输入框（仅当执行计划含串口命令时使用，固定 115200 8N1）。
        var header = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 4,
            RowCount = 1,
            Margin = new Padding(0, 0, 0, 8),
            BackColor = Color.Transparent,
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.RowStyles.Add(new RowStyle(SizeType.AutoSize));

        _macroTitleLabel.Text = T("宏步骤", "Macro Steps");
        _macroTitleLabel.AutoSize = true;
        _macroTitleLabel.Anchor = AnchorStyles.Left;
        _macroTitleLabel.Font = new Font("Microsoft YaHei UI", 12F, FontStyle.Bold);
        _macroTitleLabel.ForeColor = Color.FromArgb(15, 23, 42);
        _macroTitleLabel.Margin = new Padding(0);
        header.Controls.Add(_macroTitleLabel, 0, 0);

        _serialPortLabel.Name = "serialPortLabel";
        _serialPortLabel.AutoSize = true;
        _serialPortLabel.Anchor = AnchorStyles.Left;
        _serialPortLabel.Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold);
        _serialPortLabel.ForeColor = Color.FromArgb(30, 41, 59);
        _serialPortLabel.TextAlign = ContentAlignment.MiddleLeft;
        _serialPortLabel.Margin = new Padding(0, 0, 8, 0);
        header.Controls.Add(_serialPortLabel, 1, 0);

        _serialPortInput.Name = "serialPortInput";
        _serialPortInput.Width = 100;
        _serialPortInput.Anchor = AnchorStyles.Left;
        _serialPortInput.Font = new Font("Consolas", 10.5F);
        _serialPortInput.ForeColor = Color.FromArgb(15, 23, 42);
        _serialPortInput.BackColor = Color.White;
        _serialPortInput.BorderStyle = BorderStyle.FixedSingle;
        _serialPortInput.MaxLength = 16;
        _serialPortInput.Margin = new Padding(0, 0, 8, 0);
        header.Controls.Add(_serialPortInput, 2, 0);

        _serialPortHintLabel.Name = "serialPortHintLabel";
        _serialPortHintLabel.Text = "115200 8N1";
        _serialPortHintLabel.AutoSize = true;
        _serialPortHintLabel.Anchor = AnchorStyles.Left;
        _serialPortHintLabel.Font = new Font("Microsoft YaHei UI", 8.5F);
        _serialPortHintLabel.ForeColor = Color.FromArgb(100, 116, 139);
        _serialPortHintLabel.Margin = new Padding(0);
        header.Controls.Add(_serialPortHintLabel, 3, 0);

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
        ConfigureSmallButton(_addRowButton, T("＋ 添加命令行", "＋ Add Step"), 112);
        ConfigureSmallButton(_removeRowButton, T("－ 删除选中行", "－ Delete Row"), 124);
        ConfigureSmallButton(_moveUpButton, T("上移", "Move Up"), 84);
        ConfigureSmallButton(_moveDownButton, T("下移", "Move Down"), 84);
        _addRowButton.Margin = new Padding(0);
        _removeRowButton.Margin = new Padding(8, 0, 0, 0);
        _moveUpButton.Margin = new Padding(8, 0, 0, 0);
        _moveDownButton.Margin = new Padding(8, 0, 0, 0);
        rowButtons.Controls.Add(_addRowButton);
        rowButtons.Controls.Add(_removeRowButton);
        rowButtons.Controls.Add(_moveUpButton);
        rowButtons.Controls.Add(_moveDownButton);

        var scriptButtons = new FlowLayoutPanel
        {
            AutoSize = true,
            FlowDirection = FlowDirection.RightToLeft,
            WrapContents = false,
            BackColor = Color.Transparent,
            Margin = new Padding(0),
            Padding = new Padding(0),
        };
        ConfigureSmallButton(_exportScriptButton, T("导出宏脚本", "Export Script"), 112);
        ConfigureSmallButton(_importScriptButton, T("导入宏脚本", "Import Script"), 112);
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
        _grid.RowHeadersVisible = false;
        _grid.MultiSelect = false;
        _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
        _grid.EditMode = DataGridViewEditMode.EditOnKeystrokeOrF2;
        _grid.AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None;
        _grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
        _grid.RowTemplate.Height = 34;
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _grid.ColumnHeadersHeight = 64;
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

        DataGridViewTextBoxColumn commandColumn = TextColumn("colCommand", T("命令字符串", "Command String"), 200);
        commandColumn.AutoSizeMode = DataGridViewAutoSizeColumnMode.Fill;
        commandColumn.MinimumWidth = 160;
        commandColumn.DefaultCellStyle.Font = new Font("Consolas", 10F);
        commandColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleLeft;

        // 表头分行完整显示列名：中文两行/英文三行，保证“空白即默认 1000ms”等说明不被裁切。
        DataGridViewTextBoxColumn minColumn = TextColumn("colMin", T("命令执行后的最小等待(ms,\n空白即默认1000ms)", "Min Wait (ms,\nblank = default\n1000 ms)"), 136);
        minColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

        DataGridViewTextBoxColumn maxColumn = TextColumn("colMax", T("命令执行后的最大等待(ms,\n空白即默认1000ms)", "Max Wait (ms,\nblank = default\n1000 ms)"), 136);
        maxColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

        DataGridViewTextBoxColumn actualDelayColumn = TextColumn("colActualDelay", T("命令执行的实际延时值\n(ms)", "Actual Delay\n(ms)"), 104);
        actualDelayColumn.ReadOnly = true;
        actualDelayColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;
        actualDelayColumn.DefaultCellStyle.Font = new Font("Consolas", 10F);
        actualDelayColumn.DefaultCellStyle.ForeColor = Color.FromArgb(30, 64, 175);

        DataGridViewTextBoxColumn keywordColumn = TextColumn("colKeyword", T("跳转关键字\n(RANDOM / _LOOP /\nGOTO_LOOP)", "Jump Keyword\n(RANDOM / _LOOP /\nGOTO_LOOP)"), 150);
        keywordColumn.DefaultCellStyle.Alignment = DataGridViewContentAlignment.MiddleCenter;

        _grid.Columns.AddRange(commandColumn, minColumn, maxColumn, actualDelayColumn, keywordColumn);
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
        _grid.RowTemplate.Height = rowHeight;
        _grid.ColumnHeadersHeight = LogicalToDeviceUnits(64);

        foreach (DataGridViewRow row in _grid.Rows)
        {
            row.Height = rowHeight;
        }

        SetColumnWidth("colMin", LogicalToDeviceUnits(136));
        SetColumnWidth("colMax", LogicalToDeviceUnits(136));
        SetColumnWidth("colKeyword", LogicalToDeviceUnits(150));
        SetColumnWidth("colActualDelay", LogicalToDeviceUnits(104));

        if (_grid.Columns["colCommand"] is DataGridViewColumn commandColumn)
        {
            commandColumn.MinimumWidth = LogicalToDeviceUnits(160);
        }
    }

    private void SetColumnWidth(string columnName, int width)
    {
        if (_grid.Columns[columnName] is DataGridViewColumn column)
        {
            column.Width = width;
        }
    }

    // =====================================================================
    // 中英文切换
    // =====================================================================

    private void ToggleLanguage()
    {
        UiText.Language = UiText.IsEnglish ? UiLanguage.Chinese : UiLanguage.English;
        ApplyLanguage();
    }

    /// <summary>把当前语言应用到全部界面文字、表头、工具提示与状态栏（运行中也可即时切换）。</summary>
    private void ApplyLanguage()
    {
        Text = T("CMD 宏终端 by Deepseek", "CMD Macro Terminal by Deepseek");

        _runButton.Text = T("▶  Run", "▶  Run");
        _stopButton.Text = T("■  停止", "■  Stop");
        _restartButton.Text = T("重启终端", "Restart");
        _clearButton.Text = T("清空终端", "Clear");
        _docButton.Text = T("说明文档", "Documentation");
        _docButton.AccessibleName = T("说明文档", "Documentation");
        _docButton.AccessibleDescription = T(
            $"打开在线说明文档：{DocumentationUrl}",
            $"Open the online documentation: {DocumentationUrl}");
        _languageButton.Text = T("English", "中文");
        _saveTerminalLogCheckBox.Text = T("保存终端日志", "Save Terminal Log");
        _saveTerminalLogCheckBox.AccessibleName = T("保存终端日志", "Save Terminal Log");

        _macroTitleLabel.Text = T("宏步骤", "Macro Steps");

        _serialPortLabel.Text = T("串口号", "Serial Port");
        _serialPortInput.PlaceholderText = T("如 COM3 或 3", "e.g. COM3 or 3");
        _serialPortInput.AccessibleName = T("串口号", "Serial Port");

        _commandInput.PlaceholderText = T(
            "输入命令，按 Enter 发送给 cmd（宏运行时暂停输入；↑↓ 查看历史）",
            "Type a command and press Enter to send it to cmd (input is disabled while a macro runs; ↑↓ browse history)");

        _addRowButton.Text = T("＋ 添加命令行", "＋ Add Step");
        _removeRowButton.Text = T("－ 删除选中行", "－ Delete Row");
        _moveUpButton.Text = T("上移", "Move Up");
        _moveDownButton.Text = T("下移", "Move Down");
        _exportScriptButton.Text = T("导出宏脚本", "Export Script");
        _importScriptButton.Text = T("导入宏脚本", "Import Script");

        SetColumnHeader(
            "colCommand",
            T("命令字符串", "Command String"),
            T(
                "要发送给 cmd 的命令；以 SERIAL_HEX_ 开头则改为向串口发送十六进制数据（每两个十六进制字符一个字节），以 SERIAL_ASCII_ 开头则向串口发送 ASCII 字符串（字符串含空格时必须用双引号包裹，如 SERIAL_ASCII_\"analogRead A1\"，外层双引号不会发送）。循环起始行（_LOOP）与回跳行（GOTO_LOOP）的命令也照常执行；命令留空且跳转关键字留空的行是空白占位行，直接跳过",
                "Command to send to cmd; starting with SERIAL_HEX_ sends hex bytes to the serial port (two hex digits per byte), and starting with SERIAL_ASCII_ sends an ASCII string to the serial port (wrap strings containing spaces in double quotes, e.g. SERIAL_ASCII_\"analogRead A1\"; the outer quotes are not sent). Commands on _LOOP and GOTO_LOOP rows run normally too; a row with both a blank command and a blank jump keyword is a blank placeholder and is skipped"));
        SetColumnHeader(
            "colMin",
            T("命令执行后的最小等待(ms,\n空白即默认1000ms)", "Min Wait (ms,\nblank = default\n1000 ms)"),
            T(
                "最小等待（ms）：留空时按默认 1000 ms 参与计算；空白占位行、命令留空的 _LOOP / GOTO_LOOP 纯标记行以及 GOTO_LOOP 之后不可达的行不需要等待，不校验本列",
                "Min wait (ms): blank uses the default 1000 ms; blank placeholder rows, command-less _LOOP / GOTO_LOOP marker rows, and rows after GOTO_LOOP that are never reached do not wait and this column is not validated for them"));
        SetColumnHeader(
            "colMax",
            T("命令执行后的最大等待(ms,\n空白即默认1000ms)", "Max Wait (ms,\nblank = default\n1000 ms)"),
            T(
                "最大等待（ms）：留空时按默认 1000 ms 参与计算；空白占位行、命令留空的 _LOOP / GOTO_LOOP 纯标记行以及 GOTO_LOOP 之后不可达的行不需要等待，不校验本列",
                "Max wait (ms): blank uses the default 1000 ms; blank placeholder rows, command-less _LOOP / GOTO_LOOP marker rows, and rows after GOTO_LOOP that are never reached do not wait and this column is not validated for them"));
        SetColumnHeader(
            "colActualDelay",
            T("命令执行的实际延时值\n(ms)", "Actual Delay\n(ms)"),
            T(
                "只读：命令开始执行时即显示该步骤本次实际计算出的随机等待毫秒数（最小/最大等待留空时按 1000 ms 参与计算）",
                "Read-only: shows this step's actual random wait in milliseconds as soon as the command starts executing (blank min/max waits use 1000 ms)"));
        SetColumnHeader(
            "colKeyword",
            T("跳转关键字\n(RANDOM / _LOOP /\nGOTO_LOOP)", "Jump Keyword\n(RANDOM / _LOOP /\nGOTO_LOOP)"),
            T(
                "跳转关键字只允许填 RANDOM、_LOOP、GOTO_LOOP（不区分大小写，留空为普通行；其他字符串会报错）。_LOOP 标记循环起始行，GOTO_LOOP 标记循环回跳行：两者必须成对出现且各只能出现一次，_LOOP 必须位于 GOTO_LOOP 之前；GOTO_LOOP 行的命令（如有）执行并等待后，下一次回到 _LOOP 行继续循环，直到点击停止或按 Esc；命令留空的 _LOOP / GOTO_LOOP 行只作为控制标记、不执行命令。RANDOM 表示随机组：连续若干行都填 RANDOM 时组成一个随机组，运行时每次到达该组，组内各命令按随机顺序各执行一次，然后继续执行组后面的行（RANDOM 行的命令不能为空）",
                "Only RANDOM, _LOOP, and GOTO_LOOP are allowed as jump keywords (case-insensitive; blank for a normal row; any other text is an error). _LOOP marks the loop start row and GOTO_LOOP marks the loop-back row: both must appear as a pair, each only once, with _LOOP before GOTO_LOOP; after the GOTO_LOOP row's command (if any) runs and waits, execution returns to the _LOOP row and loops until Stop or Esc; a command-less _LOOP / GOTO_LOOP row is only a control marker and runs no command. RANDOM marks a random-group member: consecutive RANDOM rows form one group; each time the group is reached, its commands run once each in random order, then execution continues after the group (a RANDOM row must have a non-blank command)"));

        string serialPortTooltip = T(
            "串口号（如 COM3 或 3）：步骤中使用 SERIAL_HEX_ 或 SERIAL_ASCII_ 时，Run 会先校验串口命令与串口号，并以 115200 波特率（8N1）打开该串口发送；未使用串口命令时不检查、不打开串口",
            "Serial port (e.g. COM3 or 3): when steps use SERIAL_HEX_ or SERIAL_ASCII_, Run validates the serial commands and port number, then opens this port at 115200 baud (8N1) to send; ignored when no serial commands are used");
        _toolTip.SetToolTip(_serialPortLabel, serialPortTooltip);
        _toolTip.SetToolTip(_serialPortInput, serialPortTooltip);
        _toolTip.SetToolTip(
            _serialPortHintLabel,
            T(
                "串口固定使用 115200 波特率、8 数据位、无校验、1 停止位（8N1）、无流控",
                "The serial port always uses 115200 baud, 8 data bits, no parity, 1 stop bit (8N1), no flow control"));
        _toolTip.SetToolTip(
            _runButton,
            T(
                "校验右侧步骤并从表格第 1 行起按顺序执行（第 1 行到 _LOOP 之前的行只执行一次；_LOOP 行标记循环起始，GOTO_LOOP 行的命令执行并等待后跳回 _LOOP 行循环执行，直到点击停止或按 Esc；连续 RANDOM 行组成随机组，组内按随机顺序各执行一次后继续；空白占位行与命令留空的 _LOOP / GOTO_LOOP 标记行自动跳过，GOTO_LOOP 之后的行不会执行；含 SERIAL_HEX_ / SERIAL_ASCII_ 时先校验串口命令与串口号并检查串口能否打开；F5）",
                "Validate steps on the right and run them in table order from row 1 (rows before _LOOP run only once; _LOOP marks the loop start, and after the GOTO_LOOP row's command runs and waits, execution returns to the _LOOP row and loops until Stop or Esc; consecutive RANDOM rows run once each in random order, then execution continues; blank placeholder rows and command-less _LOOP / GOTO_LOOP marker rows are skipped, and rows after GOTO_LOOP never run; when SERIAL_HEX_ / SERIAL_ASCII_ is used, serial commands and the port number are validated and the port is checked before running; F5)"));
        _toolTip.SetToolTip(
            _pauseButton,
            T(
                "暂停当前宏（等待计时冻结，继续后从暂停处恢复）；暂停时按钮变为“继续”",
                "Pause the current macro (the wait timer freezes and resumes from where it stopped); the button becomes Resume while paused"));
        _toolTip.SetToolTip(
            _stopButton,
            T(
                "停止当前宏（暂停中也可停止），并重启 cmd 终端（Esc）",
                "Stop the current macro (also works while paused) and restart the cmd terminal (Esc)"));
        _toolTip.SetToolTip(
            _restartButton,
            T(
                "结束当前 cmd 会话并启动一个新的 cmd 会话",
                "End the current cmd session and start a new cmd session"));
        _toolTip.SetToolTip(
            _clearButton,
            T(
                "仅清空终端显示，不影响宏步骤和已写入的终端日志文件",
                "Clear only the terminal display; macro steps and the already written terminal log file are not affected"));
        _toolTip.SetToolTip(
            _docButton,
            T(
                $"打开在线说明文档：{DocumentationUrl}",
                $"Open the online documentation: {DocumentationUrl}"));
        _toolTip.SetToolTip(
            _languageButton,
            T(
                "切换界面语言：中文 ↔ English",
                "Switch interface language: English ↔ 中文"));
        _toolTip.SetToolTip(
            _saveTerminalLogCheckBox,
            T(
                "勾选后立即在 exe 所在目录创建终端日志文件（文件名：年-月-日-小时-分钟-秒钟.log，例如 2026-12-26-09-08-07.log），此后追加到终端的全部内容都会原样写入该文件；取消勾选即停止记录，已生成的文件保留；默认关闭",
                "When checked, immediately creates a terminal log file next to the exe (file name: year-month-day-hour-minute-second.log, e.g. 2026-12-26-09-08-07.log) and writes everything appended to the terminal afterwards; unchecking stops recording and keeps the file; off by default"));
        _toolTip.SetToolTip(
            _commandInput,
            T(
                "输入命令后按 Enter 发送给 cmd；↑/↓ 浏览历史；cls 清屏",
                "Type a command and press Enter to send it to cmd; ↑/↓ browse history; cls clears the screen"));
        _toolTip.SetToolTip(
            _addRowButton,
            T(
                "在当前选中行下方插入空白步骤（未选中行则追加到末尾）：命令/最小等待/最大等待/跳转关键字均留空（空白占位行不执行；等待空白按 1000 ms；跳转关键字可填 RANDOM、_LOOP 或 GOTO_LOOP）",
                "Insert a blank step below the selected row (or append at the end if no row is selected): command/min wait/max wait/jump keyword are all blank (blank placeholder rows are skipped; blank waits use 1000 ms; the jump keyword can be RANDOM, _LOOP, or GOTO_LOOP)"));
        _toolTip.SetToolTip(
            _removeRowButton,
            T("删除当前选中的步骤行", "Delete the currently selected step row"));
        _toolTip.SetToolTip(
            _moveUpButton,
            T("将当前选中的步骤行上移一行", "Move the selected step row up by one"));
        _toolTip.SetToolTip(
            _moveDownButton,
            T("将当前选中的步骤行下移一行", "Move the selected step row down by one"));
        _toolTip.SetToolTip(
            _exportScriptButton,
            T(
                "把当前全部宏步骤导出为 txt 文本文件（UTF-8 表头 + 每步一行 CSV）",
                "Export all current macro steps to a txt file (UTF-8 header + one CSV line per step)"));
        _toolTip.SetToolTip(
            _importScriptButton,
            T(
                "从导出的 txt 文本文件导入宏步骤（将替换当前表格内容）",
                "Import macro steps from an exported txt file (replaces the current table)"));

        ApplyControlStates();
        RefreshStatusLabel();
    }

    private void SetColumnHeader(string columnName, string headerText, string toolTipText)
    {
        if (_grid.Columns[columnName] is DataGridViewColumn column)
        {
            column.HeaderText = headerText;
            column.HeaderCell.ToolTipText = toolTipText;
        }
    }

    private void RefreshStatusLabel()
    {
        _statusLabel.Text = _statusNotice switch
        {
            StatusNotice.Paused => T("已暂停", "Paused"),
            StatusNotice.Stopped => T("已停止", "Stopped"),
            _ => string.Empty,
        };
    }

    private void SetStatusNotice(StatusNotice notice)
    {
        _statusNotice = notice;
        RefreshStatusLabel();
    }

    private void SetInitialSplitter()
    {
        int width = _split.Width;
        if (width <= 0)
        {
            return;
        }

        // 运行期设置的像素值不会再被 WinForms 自动缩放，这里手动按当前 DPI 换算逻辑像素。
        // 右侧最小 760 逻辑像素（扣除面板左右 24 边距后 736）：英文三行表头 + 五列（含“Actual Delay”）在最小窗口下也不需要横向滚动。
        _split.Panel1MinSize = LogicalToDeviceUnits(340);
        _split.Panel2MinSize = LogicalToDeviceUnits(760);

        int min = _split.Panel1MinSize;
        int max = width - _split.Panel2MinSize - _split.SplitterWidth;
        if (max < min)
        {
            _split.Panel2MinSize = Math.Max(LogicalToDeviceUnits(320), width - min - _split.SplitterWidth);
            max = width - _split.Panel2MinSize - _split.SplitterWidth;
        }

        // 右侧默认更宽一些，保证 5 列（含中英文表头说明）完整显示且“命令字符串”有足够编辑空间。
        int wanted = (int)(width * 0.40);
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
        }
        catch (Exception ex)
        {
            _session = null;
            session.Dispose();
            AppendTerminalText(T(
                $"[无法启动 cmd：{ex.Message}] 请点击“重启终端”重试。\n",
                $"[Failed to start cmd: {ex.Message}] Click Restart to try again.\n"));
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

                AppendTerminalText(T("[正在重新启动 cmd...]\n", "[Restarting cmd...]\n"));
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
        StopTerminalLogging();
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

    private void SaveTerminalLogCheckBox_CheckedChanged(object? sender, EventArgs e)
    {
        if (_updatingLogCheckBox)
        {
            return;
        }

        if (_saveTerminalLogCheckBox.Checked)
        {
            StartTerminalLogging();
        }
        else
        {
            StopTerminalLogging();
        }
    }

    private void StartTerminalLogging()
    {
        StopTerminalLogging();
        try
        {
            _terminalLog = TerminalLogFile.Create(GetExecutableDirectory(), DateTime.Now);
        }
        catch (Exception ex)
        {
            _terminalLog = null;
            SetSaveTerminalLogChecked(false);
            if (!_closing && !IsDisposed)
            {
                MessageBox.Show(
                    this,
                    T($"无法创建终端日志文件：{ex.Message}", $"Failed to create terminal log file: {ex.Message}"),
                    T("保存终端日志", "Save Terminal Log"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }
    }

    private void StopTerminalLogging()
    {
        TerminalLogFile? log = _terminalLog;
        _terminalLog = null;
        log?.Dispose();
    }

    private void SetSaveTerminalLogChecked(bool value)
    {
        if (_saveTerminalLogCheckBox.Checked == value)
        {
            return;
        }

        _updatingLogCheckBox = true;
        try
        {
            _saveTerminalLogCheckBox.Checked = value;
        }
        finally
        {
            _updatingLogCheckBox = false;
        }
    }

    private void AppendToTerminalLog(string text)
    {
        TerminalLogFile? log = _terminalLog;
        if (log is null)
        {
            return;
        }

        try
        {
            log.Append(text);
        }
        catch (Exception ex)
        {
            StopTerminalLogging();
            SetSaveTerminalLogChecked(false);
            if (!_closing && !IsDisposed && IsHandleCreated)
            {
                MessageBox.Show(
                    this,
                    T($"写入终端日志失败，已停止记录：{ex.Message}", $"Failed to write the terminal log; recording stopped: {ex.Message}"),
                    T("保存终端日志", "Save Terminal Log"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }
        }
    }

    /// <summary>终端日志保存到 exe 所在目录（单文件发布时为 exe 实际所在目录）。</summary>
    private static string GetExecutableDirectory()
    {
        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(processPath))
        {
            string? directory = Path.GetDirectoryName(processPath);
            if (!string.IsNullOrEmpty(directory))
            {
                return directory;
            }
        }

        return AppContext.BaseDirectory;
    }

    private void AppendTerminalText(string text)
    {
        if (string.IsNullOrEmpty(text) || _terminal.IsDisposed)
        {
            return;
        }

        AppendToTerminalLog(text);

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

    private void OpenDocumentation()
    {
        try
        {
            Process.Start(new ProcessStartInfo(DocumentationUrl)
            {
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            if (_closing || IsDisposed)
            {
                return;
            }

            MessageBox.Show(
                this,
                T(
                    $"无法打开说明文档：{ex.Message}{Environment.NewLine}{DocumentationUrl}",
                    $"Failed to open the documentation: {ex.Message}{Environment.NewLine}{DocumentationUrl}"),
                T("说明文档", "Documentation"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }
    }

    private void RestartButtonClicked()
    {
        if (_runningMacro || _closing)
        {
            return;
        }

        AppendTerminalText(T("[正在重启终端...]\n", "[Restarting terminal...]\n"));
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
            AppendTerminalText(T("[cmd 未运行，正在重新启动终端...]\n", "[cmd is not running; restarting terminal...]\n"));
            RestartSession();
            return;
        }

        try
        {
            await session.SendInteractiveAsync(command);
        }
        catch (Exception ex)
        {
            AppendTerminalText(T($"[发送失败] {ex.Message}\n", $"[Send failed] {ex.Message}\n"));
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

        // 点击“添加命令行”时，在当前选中行下方插入；没有选中行则追加到末尾。初始默认行直接追加。
        _grid.EndEdit();
        int insertIndex = _grid.Rows.Count;
        if (focusCommandCell
            && _grid.CurrentRow is { Index: >= 0 } current
            && current.Index < _grid.Rows.Count)
        {
            insertIndex = current.Index + 1;
        }

        // 默认值：命令/最小等待/最大等待/跳转关键字全部空白（第 4 列“实际延时值”只读且运行时才显示）；
        // 命令与跳转关键字都空白时为占位行，Run 时跳过；空白等待执行时按 1000 ms。
        _grid.Rows.Insert(insertIndex, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
        _grid.Rows[insertIndex].Height = LogicalToDeviceUnits(34);

        if (focusCommandCell && _grid.IsHandleCreated)
        {
            DataGridViewRow row = _grid.Rows[insertIndex];
            _grid.ClearSelection();
            _grid.CurrentCell = row.Cells[ColCommand];
            _grid.Focus();
            if (!row.Displayed)
            {
                _grid.FirstDisplayedScrollingRowIndex = insertIndex;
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

    private void MoveSelectedRow(int offset)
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

        int sourceIndex = current.Index;
        int targetIndex = sourceIndex + offset;
        if (sourceIndex < 0 || targetIndex < 0 || targetIndex >= _grid.Rows.Count)
        {
            return;
        }

        int column = _grid.CurrentCell?.ColumnIndex ?? ColCommand;
        if (column < 0 || column >= _grid.Columns.Count)
        {
            column = ColCommand;
        }

        // 交换整行单元格的值（含只读的“实际延时值”列），保持选中并停留在移动后的行。
        DataGridViewCellCollection sourceCells = _grid.Rows[sourceIndex].Cells;
        DataGridViewCellCollection targetCells = _grid.Rows[targetIndex].Cells;
        for (int c = 0; c < _grid.Columns.Count; c++)
        {
            object? value = sourceCells[c].Value;
            sourceCells[c].Value = targetCells[c].Value;
            targetCells[c].Value = value;
        }

        _grid.ClearSelection();
        _grid.CurrentCell = _grid.Rows[targetIndex].Cells[column];
        _grid.Focus();
        UpdateMoveButtonStates();
    }

    private bool CanMoveSelectedRow(int offset)
    {
        if (_grid.IsDisposed)
        {
            return false;
        }

        int index = _grid.CurrentRow?.Index ?? -1;
        int target = index + offset;
        return index >= 0 && target >= 0 && target < _grid.Rows.Count;
    }

    private void UpdateMoveButtonStates()
    {
        _moveUpButton.Enabled = !_runningMacro && CanMoveSelectedRow(-1);
        _moveDownButton.Enabled = !_runningMacro && CanMoveSelectedRow(1);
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
                T("当前没有宏步骤，无法导出。", "There are no macro steps to export."),
                T("导出宏脚本", "Export Macro Script"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        using var dialog = new SaveFileDialog
        {
            Title = T("导出宏脚本", "Export Macro Script"),
            Filter = T("文本文件 (*.txt)|*.txt", "Text files (*.txt)|*.txt"),
            DefaultExt = "txt",
            AddExtension = true,
            OverwritePrompt = true,
            RestoreDirectory = true,
            FileName = T("宏脚本.txt", "macro_script.txt"),
        };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        try
        {
            MacroScriptFile.Write(dialog.FileName, rows);
            int rowCount = rows.Count;
            string fileName = dialog.FileName;
            MessageBox.Show(
                this,
                T(
                    $"已导出 {rowCount} 条宏步骤到：{Environment.NewLine}{fileName}",
                    $"Exported {rowCount} macro step(s) to:{Environment.NewLine}{fileName}"),
                T("导出宏脚本", "Export Macro Script"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                T($"导出宏脚本失败：{ex.Message}", $"Failed to export macro script: {ex.Message}"),
                T("导出宏脚本", "Export Macro Script"),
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
            Title = T("导入宏脚本", "Import Macro Script"),
            Filter = T("文本文件 (*.txt)|*.txt", "Text files (*.txt)|*.txt"),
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
            MessageBox.Show(
                this,
                T($"导入宏脚本失败：{ex.Message}", $"Failed to import macro script: {ex.Message}"),
                T("导入宏脚本", "Import Macro Script"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
            return;
        }

        if (!parsed.IsSuccess)
        {
            ShowImportErrors(parsed.Errors);
            return;
        }

        ReplaceRows(parsed.Rows);
        int importedCount = parsed.Rows.Count;
        MessageBox.Show(
            this,
            T($"已导入 {importedCount} 条宏步骤。", $"Imported {importedCount} macro step(s)."),
            T("导入宏脚本", "Import Macro Script"),
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private void ReplaceRows(IReadOnlyList<MacroRowData> rows)
    {
        _grid.EndEdit();
        _grid.Rows.Clear();
        foreach (MacroRowData row in rows)
        {
            int index = _grid.Rows.Add(row.Command, row.Min, row.Max, string.Empty, row.Keyword);
            _grid.Rows[index].Height = LogicalToDeviceUnits(34);
        }

        if (_grid.Rows.Count > 0)
        {
            _grid.ClearSelection();
            _grid.CurrentCell = _grid.Rows[0].Cells[ColCommand];
        }

        _grid.Focus();
    }

    private void ShowImportErrors(IReadOnlyList<string> errors)
    {
        const int maxShown = 20;
        var builder = new StringBuilder();
        builder.Append(T("无法导入，请先修正文件中的以下问题：", "Cannot import. Fix the following issues in the file first:"))
            .Append(Environment.NewLine).Append(Environment.NewLine);
        for (int i = 0; i < errors.Count && i < maxShown; i++)
        {
            builder.Append("• ").Append(errors[i]).Append(Environment.NewLine);
        }

        if (errors.Count > maxShown)
        {
            builder.Append(T($"……另有 {errors.Count - maxShown} 个问题未列出。", $"...and {errors.Count - maxShown} more issue(s) not listed."))
                .Append(Environment.NewLine);
        }

        MessageBox.Show(
            this,
            builder.ToString().TrimEnd(),
            T("导入宏脚本失败", "Import Macro Script Failed"),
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
                Command = CellText(cells[ColCommand]),
                Min = CellText(cells[ColMin]),
                Max = CellText(cells[ColMax]),
                Keyword = CellText(cells[ColKeyword]),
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
        if (!running)
        {
            _pausedMacro = false;
        }

        ApplyControlStates();
    }

    private void ApplyControlStates()
    {
        bool running = _runningMacro;
        bool paused = running && _pausedMacro;

        _runButton.Enabled = !running;
        _runButton.BackColor = running ? SlateBack : GreenBack;
        _runButton.ForeColor = running ? DisabledButtonForeColor : Color.White;

        _pauseButton.Enabled = running;
        _pauseButton.Text = paused ? T("继续", "Resume") : T("暂停", "Pause");
        _pauseButton.BackColor = !running ? SlateBack : (paused ? GreenBack : AmberBack);
        _pauseButton.ForeColor = running ? Color.White : DisabledButtonForeColor;

        _stopButton.Enabled = running;
        _stopButton.BackColor = running ? RedBack : SlateBack;
        _stopButton.ForeColor = running ? Color.White : DisabledButtonForeColor;

        _restartButton.Enabled = !running;
        _addRowButton.Enabled = !running;
        _removeRowButton.Enabled = !running;
        UpdateMoveButtonStates();
        _exportScriptButton.Enabled = !running;
        _importScriptButton.Enabled = !running;
        _grid.ReadOnly = running;
        _commandInput.Enabled = !running;
        _serialPortInput.Enabled = !running;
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

        ExecutionPlan plan = result.Plan;

        // Run 预检（二）：若执行计划含 SERIAL_HEX_ / SERIAL_ASCII_，校验串口命令负载与串口号；
        // 这两类问题与宏步骤校验一样统一列在“宏校验失败”弹窗中。
        SerialPlanCheck serialCheck = SerialPlanInspector.Inspect(plan);
        string? serialPortName = null;
        if (serialCheck.UsesSerial)
        {
            bool portFormatValid = SerialPortSettings.TryNormalizePortName(
                _serialPortInput.Text,
                out string normalizedPort,
                out string? portError);

            if (serialCheck.Errors.Count > 0 || !portFormatValid)
            {
                var serialErrors = new List<ValidationIssue>(serialCheck.Errors);
                if (!portFormatValid)
                {
                    serialErrors.Add(new ValidationIssue(
                        null,
                        MacroField.SerialPort,
                        portError ?? T("串口号无效", "Invalid serial port")));
                }

                ShowValidationErrors(serialErrors);
                return;
            }

            serialPortName = normalizedPort;
        }

        CmdSession? session = _session;
        if (session is null || !session.IsRunning)
        {
            MessageBox.Show(
                this,
                T(
                    "cmd 终端尚未启动或已退出，正在重新启动，请稍后再试。",
                    "The cmd terminal has not started or has exited. Restarting it; please try again shortly."),
                T("无法执行", "Cannot Run"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
            RestartSession();
            return;
        }

        var cts = new CancellationTokenSource();
        var pause = new MacroPauseController();
        SerialPortConnection? serialPort = null;

        // 含串口步骤时在开始运行前实际打开并配置串口（115200 8N1），打不开则报错且不启动宏。
        if (serialPortName is not null)
        {
            try
            {
                serialPort = SerialPortConnection.Open(serialPortName);
            }
            catch (Exception ex)
            {
                cts.Dispose();
                MessageBox.Show(
                    this,
                    ex.Message,
                    T("串口打开失败", "Serial Port Open Failed"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
                _serialPortInput.Focus();
                _serialPortInput.SelectAll();
                return;
            }
        }

        _macroCts = cts;
        CancellationToken token = cts.Token;
        _macroPause = pause;

        bool completed = false;
        string? errorMessage = null;

        try
        {
            SetRunningState(true);
            SetStatusNotice(StatusNotice.None);
            PrepareGridForRun();

            if (serialPort is not null)
            {
                AppendTerminalText(FormatSerialOpenedLog(serialPort));
            }

            await MacroRunner.RunAsync(
                plan,
                async (command, ct) =>
                {
                    if (SerialCommandParser.TryParse(command, out SerialCommand? serial, out string? parseError))
                    {
                        if (serial is null)
                        {
                            throw new InvalidOperationException(parseError
                                ?? T("串口命令无效", "Invalid serial command"));
                        }

                        SerialPortConnection port = serialPort
                            ?? throw new InvalidOperationException(T(
                                "串口未打开，无法发送",
                                "Serial port is not open; cannot send"));
                        // 串口步骤不经 cmd：先把串口命令原文单独一行写入终端（因此也同步进入终端日志），
                        // 例如 SERIAL_HEX_089ABC；发送成功后再追加摘要日志。
                        AppendTerminalText(command + "\n");
                        // 不把取消令牌直接传给 Task.Run：即使等待期间收到停止，也先等本次写入结束
                        // （Write 有 5 秒超时），避免 finally 关闭串口与后台写入并发。
                        await Task.Run(() =>
                        {
                            ct.ThrowIfCancellationRequested();
                            port.Write(serial.Bytes);
                        });
                        AppendTerminalText(FormatSerialSentLog(port.PortName, serial));
                        return;
                    }

                    await session.ExecuteAsync(command, ct);
                },
                (ms, ct) => pause.DelayAsync(ms, ct),
                OnMacroProgress,
                token,
                pause: pause);

            completed = true;
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            // 用户点击“停止”或按 Esc：无论是取消等待还是重启会话导致的异常，都按“已停止”处理。
            SetStatusNotice(StatusNotice.Stopped);
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
        }
        finally
        {
            // 宏结束、停止或出错后关闭串口（每次 Run 重新打开并检查能否打开）。
            serialPort?.Dispose();
            serialPort = null;

            if (ReferenceEquals(_macroCts, cts))
            {
                _macroCts = null;
            }

            if (ReferenceEquals(_macroPause, pause))
            {
                _macroPause = null;
            }

            cts.Dispose();

            if (!_closing)
            {
                ClearCurrentRowHighlight();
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
                T($"执行中断：{errorMessage}", $"Execution interrupted: {errorMessage}"),
                T("CMD 宏", "CMD Macro"),
                MessageBoxButtons.OK,
                MessageBoxIcon.Error);
        }

        _commandInput.Focus();
    }

    private string FormatSerialOpenedLog(SerialPortConnection port) => T(
        $"[已打开串口 {port.PortName}（{port.BaudRate} 波特率，8N1）]\n",
        $"[Opened serial port {port.PortName} ({port.BaudRate} baud, 8N1)]\n");

    private string FormatSerialSentLog(string portName, SerialCommand serial)
    {
        if (serial.Kind == SerialPayloadKind.Hex)
        {
            string hex = string.Join(" ", serial.Bytes.Select(b => b.ToString("X2", CultureInfo.InvariantCulture)));
            return T(
                $"[串口 {portName}] 已发送 HEX: {hex}（{serial.Bytes.Length} 字节）\n",
                $"[Serial {portName}] Sent HEX: {hex} ({serial.Bytes.Length} bytes)\n");
        }

        return T(
            $"[串口 {portName}] 已发送 ASCII: {serial.Payload}（{serial.Bytes.Length} 字节）\n",
            $"[Serial {portName}] Sent ASCII: {serial.Payload} ({serial.Bytes.Length} bytes)\n");
    }

    private void PauseClicked()
    {
        if (!_runningMacro || _closing || _macroPause is null)
        {
            return;
        }

        if (!_macroPause.IsPaused)
        {
            _macroPause.Pause();
            _pausedMacro = true;
            ApplyControlStates();
            SetStatusNotice(StatusNotice.Paused);
        }
        else
        {
            _macroPause.Resume();
            _pausedMacro = false;
            ApplyControlStates();
            SetStatusNotice(StatusNotice.None);
        }
    }

    private void OnMacroProgress(MacroProgress progress)
    {
        if (_closing || IsDisposed)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(() => OnMacroProgress(progress));
            }
            catch (InvalidOperationException)
            {
                // 窗口正在关闭
            }

            return;
        }

        if (!_runningMacro)
        {
            return;
        }

        if (progress.Phase == MacroPhase.Executing)
        {
            // 记录本次运行的实际命令执行顺序（行号）：RANDOM 随机组按随机顺序执行，完成提示按实际顺序显示。
            _executedRowNumbers.Add(progress.Step.RowNumber);
        }

        int rowIndex = progress.Step.RowNumber - 1;
        string actualDelay = progress.DelayMs.ToString(CultureInfo.InvariantCulture);

        // Executing 与 Waiting 进度都携带本步随机延时：命令一开始执行就立即显示“实际延时值”，
        // 命令执行期间、等待期间以及循环的每一轮都能看到当前步骤的实际延时。
        HighlightCurrentRow(rowIndex);
        SetActualDelayCell(rowIndex, actualDelay);
    }

    private void PrepareGridForRun()
    {
        ClearCurrentRowHighlight();
        _executedRowNumbers.Clear();
        foreach (DataGridViewRow row in _grid.Rows)
        {
            row.Cells[ColActualDelay].Value = string.Empty;
        }
    }

    private void SetActualDelayCell(int rowIndex, string text)
    {
        if (rowIndex < 0 || rowIndex >= _grid.Rows.Count)
        {
            return;
        }

        _grid.Rows[rowIndex].Cells[ColActualDelay].Value = text;
    }

    private void HighlightCurrentRow(int rowIndex)
    {
        if (rowIndex < 0 || rowIndex >= _grid.Rows.Count)
        {
            ClearCurrentRowHighlight();
            return;
        }

        if (_highlightedRowIndex == rowIndex)
        {
            return;
        }

        ClearCurrentRowHighlight();

        DataGridViewRow row = _grid.Rows[rowIndex];
        row.DefaultCellStyle.BackColor = Color.FromArgb(254, 243, 199);
        row.DefaultCellStyle.ForeColor = Color.FromArgb(120, 53, 15);
        row.DefaultCellStyle.SelectionBackColor = Color.FromArgb(253, 230, 138);
        row.DefaultCellStyle.SelectionForeColor = Color.FromArgb(120, 53, 15);
        _highlightedRowIndex = rowIndex;

        if (!row.Displayed)
        {
            try
            {
                _grid.FirstDisplayedScrollingRowIndex = rowIndex;
            }
            catch (InvalidOperationException)
            {
                // 网格尚未完成布局时忽略滚动请求
            }
        }
    }

    private void ClearCurrentRowHighlight()
    {
        if (_highlightedRowIndex >= 0 && _highlightedRowIndex < _grid.Rows.Count)
        {
            DataGridViewCellStyle style = _grid.Rows[_highlightedRowIndex].DefaultCellStyle;
            style.BackColor = Color.Empty;
            style.ForeColor = Color.Empty;
            style.SelectionBackColor = Color.Empty;
            style.SelectionForeColor = Color.Empty;
        }

        _highlightedRowIndex = -1;
    }

    private void StopClicked()
    {
        if (!_runningMacro || _macroCts is null)
        {
            return;
        }

        _pauseButton.Enabled = false;
        _stopButton.Enabled = false;
        _macroCts.Cancel();

        // 被停止的命令可能正阻塞在输入读取上（例如 pause），仅取消等待不够，
        // 因此直接结束旧会话并换一个新 cmd。
        AppendTerminalText(T("[已停止，正在重新启动 cmd...]\n", "[Stopped; restarting cmd...]\n"));
        RestartSession();
    }

    private void ShowValidationErrors(IReadOnlyList<ValidationIssue> errors)
    {
        const int maxShown = 20;
        var builder = new StringBuilder();
        builder.Append(T("无法执行，请先修正以下问题：", "Cannot run. Fix the following issues first:"))
            .Append(Environment.NewLine).Append(Environment.NewLine);
        for (int i = 0; i < errors.Count && i < maxShown; i++)
        {
            builder.Append("• ").Append(errors[i].Display).Append(Environment.NewLine);
        }

        if (errors.Count > maxShown)
        {
            builder.Append(T($"……另有 {errors.Count - maxShown} 个问题未列出。", $"...and {errors.Count - maxShown} more issue(s) not listed."))
                .Append(Environment.NewLine);
        }

        MessageBox.Show(
            this,
            builder.ToString().TrimEnd(),
            T("宏校验失败", "Macro Validation Failed"),
            MessageBoxButtons.OK,
            MessageBoxIcon.Warning);

        ValidationIssue? first = errors.FirstOrDefault(e => e.RowNumber is int row && row >= 1 && row <= _grid.Rows.Count);
        if (first?.RowNumber is int rowNumber)
        {
            int column = ColumnIndexForField(first.Field);
            _grid.CurrentCell = _grid.Rows[rowNumber - 1].Cells[column];
            _grid.Focus();
        }
        else if (errors.Any(e => e.Field == MacroField.SerialPort))
        {
            _serialPortInput.Focus();
            _serialPortInput.SelectAll();
        }
    }

    private static int ColumnIndexForField(string field) => field switch
    {
        var f when f == MacroField.Command => ColCommand,
        var f when f == MacroField.Min => ColMin,
        var f when f == MacroField.Max => ColMax,
        var f when f == MacroField.Keyword => ColKeyword,
        _ => ColCommand,
    };

    private void ShowCompletion(ExecutionPlan plan)
    {
        string order = string.Join(" → ", _executedRowNumbers);
        int stepCount = _executedRowNumbers.Count;
        var builder = new StringBuilder();
        builder.Append(T("命令执行完毕。", "Execution complete.")).Append(Environment.NewLine).Append(Environment.NewLine);
        builder.Append(T($"共执行 {stepCount} 条命令。", $"Executed {stepCount} command(s).")).Append(Environment.NewLine);
        builder.Append(T($"执行顺序（行号）：{order}", $"Execution order (row numbers): {order}")).Append(Environment.NewLine);
        if (plan.HasRandomGroups)
        {
            builder.Append(T(
                "说明：RANDOM 随机组内的步骤按本次随机顺序执行。",
                "Note: steps inside each RANDOM group ran in this run's random order.")).Append(Environment.NewLine);
        }

        builder.Append(T(
            "每条命令后的随机等待（含最后一步）均已完成。",
            "The random wait after every command (including the last step) has finished."));

        if (plan.UnexecutedRowNumbers.Count > 0)
        {
            builder.Append(Environment.NewLine).Append(Environment.NewLine);
            builder.Append(T(
                $"提示：第 {string.Join("、", plan.UnexecutedRowNumbers)} 行未执行任何命令（空白占位行、命令留空的 _LOOP / GOTO_LOOP 标记行，或位于 GOTO_LOOP 之后未执行的行）。",
                $"Note: row(s) {string.Join(", ", plan.UnexecutedRowNumbers)} did not run any command (blank placeholder rows, command-less _LOOP / GOTO_LOOP marker rows, or rows after GOTO_LOOP that were not reached)."));
        }

        MessageBox.Show(
            this,
            builder.ToString(),
            T("CMD 宏", "CMD Macro"),
            MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }
}
