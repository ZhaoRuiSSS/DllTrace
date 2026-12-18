using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using DllTrace.Core;
using DllTrace.Export;

namespace DllTrace.UI;

public sealed class MainForm : Form
{
    // ---- 主题色 ----
    private static readonly Color AccentColor = Color.FromArgb(37, 99, 235);      // 主蓝
    private static readonly Color DangerColor = Color.FromArgb(220, 38, 38);      // 缺失红
    private static readonly Color WarnColor = Color.FromArgb(217, 119, 6);        // 不匹配橙
    private static readonly Color OkColor = Color.FromArgb(22, 140, 76);          // 找到绿
    private static readonly Color MutedColor = Color.FromArgb(107, 114, 128);     // 次要灰
    private static readonly Color PageBg = Color.FromArgb(243, 244, 246);         // 页面底色
    private static readonly Color DropZoneIdle = Color.FromArgb(239, 246, 255);   // 拖拽区平时
    private static readonly Color DropZoneHot = Color.FromArgb(219, 234, 254);    // 拖拽悬停

    // ---- 表格颜色层次 ----
    private static readonly Color InkDark = Color.FromArgb(31, 41, 55);           // 正文深灰
    private static readonly Color SysGray = Color.FromArgb(129, 140, 155);        // 系统组件次要灰
    private static readonly Color LevelAccent = Color.FromArgb(30, 64, 120);      // 直接依赖深蓝
    private static readonly Color PathGray = Color.FromArgb(89, 98, 117);         // 完整路径次要灰
    private static readonly Color DelayBlue = Color.FromArgb(59, 92, 138);        // 延迟加载蓝灰
    private static readonly Color DangerBg = Color.FromArgb(254, 242, 242);       // 缺失行淡红底
    private static readonly Color WarnBg = Color.FromArgb(255, 248, 233);         // 架构不匹配行淡橙底
    private static readonly Color MutedBg = Color.FromArgb(248, 249, 250);        // 忽略/按需行淡灰底
    private static readonly Color AltRowBg = Color.FromArgb(250, 251, 252);       // 交替行底色
    private static readonly Font GridBoldFont = new("Microsoft YaHei UI", 9.5F, FontStyle.Bold);

    // ---- 控件 ----
    private Panel _dropZone = null!;
    private Label _lblDropTitle = null!;
    private Label _lblDropTarget = null!;
    private Button _btnReanalyze = null!;
    private FlowLayoutPanel _summaryPanel = null!;
    private List<(Label num, Func<int> value, Color hot)> _chips = new();
    private Panel _filterPanel = null!;
    private TextBox _txtSearch = null!;
    private Button _btnResetFilter = null!;

    // ---- Excel 式复选筛选: 每个维度一个下拉按钮, 内含复选项 (默认全选) ----
    private static readonly string[] FilterDimNames = { "状态", "类型", "启动", "层级", "架构" };
    /// <summary>筛选维度定义: 维度名 / 选项名 / 该选项的行匹配谓词 (各维度的选项构成全集划分)。</summary>
    private readonly List<(string Dim, string Label, Func<DllInfo, bool> Test)> _filterDefs = new();
    /// <summary>每个维度当前勾选的选项名集合 (全部勾选 = 无过滤)。</summary>
    private readonly Dictionary<string, HashSet<string>> _filterSel = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _filterButtons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Form> _filterPopups = new(StringComparer.Ordinal);
    private bool _syncingFilters;
    private DateTime _lastPopupCloseTime;
    private string? _lastPopupCloseDim;
    private DataGridView _grid = null!;
    private TextBox _txtExportDir = null!;
    private CheckBox _chkExcludeSystem = null!;
    private CheckBox _chkCopyExe = null!;
    private CheckBox _chkMinimal = null!;
    private CheckBox _chkSkipMismatch = null!;
    private Label _lblExportEstimate = null!;
    private Button _btnManifestOnly = null!;
    private Button _btnExport = null!;
    private Button _btnOpenDir = null!;
    private ToolStripStatusLabel _statusLabel = null!;
    private ToolStripProgressBar _progress = null!;
    private ToolStripStatusLabel _btnCancel = null!;

    // ---- 状态 ----
    private PeInfo? _exePe;
    private string _exePath = "";
    private List<DllInfo> _results = new();
    /// <summary>DLL 文件大小缓存 (供导出体积预估使用, 避免反复读磁盘)。</summary>
    private readonly Dictionary<string, long> _fileSizeCache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _ctSource;
    private bool _busy;
    private string _lastExportDir = "";
    /// <summary>用户标记为可忽略的缺失 DLL（规范化名称），持久化到设置文件。</summary>
    private HashSet<string> _ignoredMissing = new(StringComparer.Ordinal);
    // 表格排序状态: null = 默认排序 (层级->名称)
    private string? _sortColumn;
    private bool _sortAsc = true;
    private Button _btnTree = null!;
    private IReadOnlyList<(string Parent, string Child, bool Delayed)>? _treeEdges;
    private string _treeRootKey = "";
    private string _treeRootName = "";
    private IReadOnlyDictionary<string, IReadOnlyList<VersionCopy>>? _conflicts;

    public MainForm()
    {
        BuildUi();
        // 标题栏与任务栏使用 exe 内嵌的应用图标 (默认 WinForms 通用图标与产品观感不符)
        try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
        catch { /* 提取失败时保留默认图标 */ }
    }

    // ================= 界面构建 =================

    private void BuildUi()
    {
        Text = "DllTrace - DLL 依赖分析与导出工具";
        Font = new Font("Microsoft YaHei UI", 9.5F);
        MinimumSize = new Size(1020, 700);
        Size = new Size(1220, 780);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = PageBg;
        DoubleBuffered = true;

        // 全窗口拖拽支持（窗体本身）
        AllowDrop = true;
        DragEnter += OnFormDragEnter;
        DragLeave += OnFormDragLeave;
        DragDrop += OnFormDragDrop;

        // ---- 标题栏 ----
        var header = new Panel { Dock = DockStyle.Top, Height = 56, BackColor = Color.White };
        header.Paint += (s, e) =>
            e.Graphics.DrawLine(new Pen(Color.FromArgb(229, 231, 235)), 0, header.Height - 1, header.Width, header.Height - 1);
        header.Controls.Add(new Label
        {
            Text = "DllTrace",
            Font = new Font("Microsoft YaHei UI", 15F, FontStyle.Bold),
            ForeColor = AccentColor,
            AutoSize = true,
            Location = new Point(18, 8),
        });
        header.Controls.Add(new Label
        {
            Text = "DLL 依赖分析与导出工具 · 纯静态分析 · 拖拽 EXE 即可开始",
            ForeColor = MutedColor,
            AutoSize = true,
            Location = new Point(160, 20),
        });

        // ---- 拖拽区 / 目标选择区 ----
        _dropZone = new Panel
        {
            Dock = DockStyle.Top,
            Height = 66,
            BackColor = DropZoneIdle,
            Margin = new Padding(14, 12, 14, 0),
        };
        _dropZone.Paint += DrawDropZoneBorder;
        _dropZone.Click += OnBrowseExe;
        _dropZone.Cursor = Cursors.Hand;
        _dropZone.AllowDrop = true;
        _dropZone.DragEnter += OnFormDragEnter;
        _dropZone.DragLeave += OnFormDragLeave;
        _dropZone.DragDrop += OnFormDragDrop;

        _lblDropTitle = new Label
        {
            Text = "将 EXE 文件拖拽到窗口任意位置，或点击此处选择",
            Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold),
            ForeColor = AccentColor,
            AutoSize = true,
            Location = new Point(18, 13),
            BackColor = Color.Transparent,
        };
        _lblDropTarget = new Label
        {
            Text = "",
            ForeColor = MutedColor,
            AutoSize = false,
            Size = new Size(820, 22),
            Location = new Point(20, 38),
            TextAlign = ContentAlignment.MiddleLeft,
            BackColor = Color.Transparent,
        };
        _btnReanalyze = new Button
        {
            Text = "重新分析",
            Size = new Size(96, 30),
            FlatStyle = FlatStyle.Flat,
            BackColor = AccentColor,
            ForeColor = Color.White,
            Enabled = false,
        };
        _btnReanalyze.FlatAppearance.BorderSize = 0;
        _btnReanalyze.Click += OnAnalyze;
        _btnTree = new Button
        {
            Text = "依赖树",
            Size = new Size(96, 30),
            FlatStyle = FlatStyle.Flat,
            Enabled = false,
        };
        _btnTree.FlatAppearance.BorderColor = Color.FromArgb(209, 213, 219);
        _btnTree.Click += OnShowTree;
        _dropZone.Resize += (_, _) =>
        {
            int right = _dropZone.Width - _btnReanalyze.Width - 16;
            _btnReanalyze.Location = new Point(right, 18);
            _btnTree.Location = new Point(right - 8 - _btnTree.Width, 18);
        };

        // 修复: Panel 的 Click 不会被子控件 (Label) 触发 —— 拖拽区文字是 Label,
        // 点在文字上时必须把点击转发给浏览处理, 否则"点击此处更换"无响应。
        _lblDropTitle.Click += OnBrowseExe;
        _lblDropTarget.Click += OnBrowseExe;
        _lblDropTitle.Cursor = Cursors.Hand;
        _lblDropTarget.Cursor = Cursors.Hand;

        _dropZone.Controls.Add(_lblDropTitle);
        _dropZone.Controls.Add(_lblDropTarget);
        _dropZone.Controls.Add(_btnReanalyze);
        _dropZone.Controls.Add(_btnTree);

        // ---- 摘要统计条 ----
        _summaryPanel = new FlowLayoutPanel
        {
            Dock = DockStyle.Top,
            Height = 50,
            WrapContents = false,
            Padding = new Padding(14, 8, 0, 0),
            BackColor = PageBg,
            Visible = false,
        };

        // ---- 筛选行: Excel 式复选筛选 (五个维度下拉多选) + 关键词, 可组合, 可重置 ----
        _filterPanel = new Panel
        {
            Dock = DockStyle.Top,
            Height = 42,
            BackColor = PageBg,
            Padding = new Padding(14, 4, 14, 0),
            Visible = false,
        };
        // 各维度选项构成全集划分, 默认全部勾选 (即无过滤)
        _filterDefs.AddRange(new (string Dim, string Label, Func<DllInfo, bool> Test)[]
        {
            ("状态", "已找到",      d => d.Found),
            ("状态", "有效缺失",    IsEffectiveMissing),
            ("状态", "已忽略",      IsIgnoredMissing),
            ("状态", "按需组件",    IsAutoConditional),
            ("类型", "API Set",     d => d.IsApiSet),
            ("类型", "系统组件",    d => d.Found && d.IsSystem && !d.IsApiSet),
            ("类型", "应用/第三方", d => d.Found && !d.IsSystem),
            ("类型", "未定位",      d => !d.Found),
            ("启动", "启动必需",    d => d.RequiredAtStartup),
            ("启动", "延迟加载",    d => !d.RequiredAtStartup),
            ("层级", "直接依赖",    d => d.Level == 0),
            ("层级", "间接依赖",    d => d.Level > 0),
            ("架构", "位数正常",    d => !d.ArchMismatch),
            ("架构", "架构不匹配",  d => d.ArchMismatch),
        });
        foreach (var dim in FilterDimNames)
            _filterSel[dim] = new HashSet<string>(
                _filterDefs.Where(f => f.Dim == dim).Select(f => f.Label), StringComparer.Ordinal);

        var filterControls = new List<Control>();
        int fx = 14;
        foreach (var dim in FilterDimNames)
        {
            var btn = new Button
            {
                Text = dim + " ▾",
                Location = new Point(fx, 6),
                Size = new Size(92, 27),
                FlatStyle = FlatStyle.Flat,
                ForeColor = Color.FromArgb(55, 65, 81),
                TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(8, 0, 0, 0),
                Margin = new Padding(0),
            };
            var captured = dim;
            btn.Click += (_, _) => ToggleFilterPopup(captured, btn);
            _filterButtons[dim] = btn;
            filterControls.Add(btn);
            fx += 98;
        }
        var lblSearch = new Label { Text = "关键词:", AutoSize = true, Location = new Point(fx + 4, 10), ForeColor = MutedColor };
        fx += 60;
        _txtSearch = new TextBox { Width = 122, Location = new Point(fx, 7) };
        _txtSearch.TextChanged += (_, _) => FillGrid();
        fx += 128;
        _btnResetFilter = new Button
        {
            Text = "重置筛选",
            Location = new Point(fx, 6),
            Size = new Size(88, 27),
            FlatStyle = FlatStyle.Flat,
        };
        _btnResetFilter.Click += OnResetFilter;
        filterControls.Add(lblSearch);
        filterControls.Add(_txtSearch);
        filterControls.Add(_btnResetFilter);
        _filterPanel.Controls.AddRange(filterControls.ToArray());

        // ---- 结果表格 ----
        _grid = new DataGridView
        {
            Dock = DockStyle.Fill,
            ReadOnly = true,
            AllowUserToAddRows = false,
            AllowUserToDeleteRows = false,
            AllowUserToResizeRows = false,
            RowHeadersVisible = false,
            SelectionMode = DataGridViewSelectionMode.FullRowSelect,
            MultiSelect = false,
            AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.Fill,
            BackgroundColor = Color.White,
            BorderStyle = BorderStyle.None,
            GridColor = Color.FromArgb(238, 240, 243),
            EnableHeadersVisualStyles = false,
            RowTemplate = { Height = 26 },
        };
        _grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(249, 250, 251);
        _grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(55, 65, 81);
        _grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(249, 250, 251);
        _grid.ColumnHeadersDefaultCellStyle.Font = new Font("Microsoft YaHei UI", 9F, FontStyle.Bold);
        _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
        _grid.ColumnHeadersHeight = 32;
        _grid.AlternatingRowsDefaultCellStyle.BackColor = Color.FromArgb(250, 251, 252);
        _grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(219, 234, 254);
        _grid.DefaultCellStyle.SelectionForeColor = Color.Black;

        _grid.Columns.Add("colName", "DLL 名称");
        _grid.Columns.Add("colPath", "完整路径");
        _grid.Columns.Add("colFound", "找到");
        _grid.Columns.Add("colSystem", "系统组件");
        _grid.Columns.Add("colArch", "架构");
        _grid.Columns.Add("colLevel", "层级");
        _grid.Columns.Add("colStatus", "状态/备注");
        _grid.Columns[0].FillWeight = 18;
        _grid.Columns[1].FillWeight = 42;
        _grid.Columns[2].FillWeight = 6;
        _grid.Columns[3].FillWeight = 8;
        _grid.Columns[4].FillWeight = 9;
        _grid.Columns[5].FillWeight = 5;
        _grid.Columns[6].FillWeight = 17;
        _grid.CellFormatting += OnCellFormatting;
        _grid.CellPainting += OnHeaderPaint;            // 表头自绘: 排序箭头加大加色
        _grid.CellDoubleClick += OnGridDoubleClick;
        _grid.ColumnHeaderMouseClick += OnHeaderSort;   // 点击表头排序
        _grid.AllowDrop = true;
        _grid.DragEnter += OnFormDragEnter;
        _grid.DragLeave += OnFormDragLeave;
        _grid.DragDrop += OnFormDragDrop;

        var ctx = new ContextMenuStrip();
        ctx.Items.Add("打开所在文件夹", null, (_, _) => OpenRowFolder());
        ctx.Items.Add("复制完整路径", null, (_, _) => CopyRowInfo(d => d.FullPath));
        ctx.Items.Add("复制 DLL 名称", null, (_, _) => CopyRowInfo(d => d.Name));
        ctx.Items.Add(new ToolStripSeparator());
        var ignoreItem = new ToolStripMenuItem("标记为可忽略 (运行时按需加载, 不再提示)");
        ignoreItem.Click += (_, _) => IgnoreSelectedMissing();
        ctx.Items.Add(ignoreItem);
        var unignoreItem = new ToolStripMenuItem("取消忽略");
        unignoreItem.Click += (_, _) => UnignoreSelectedMissing();
        ctx.Items.Add(unignoreItem);
        ctx.Opening += (_, e) =>
        {
            var d = SelectedDll;
            bool isMissing = d is { Found: false, KnownConditional: false };
            string key = d == null ? "" : SystemInfo.NormalizeName(d.Name);
            ignoreItem.Enabled = isMissing && !_ignoredMissing.Contains(key);
            unignoreItem.Enabled = isMissing && _ignoredMissing.Contains(key);
        };
        _grid.ContextMenuStrip = ctx;

        // ---- 导出面板 ----
        var exportPanel = new Panel { Dock = DockStyle.Bottom, Height = 100, BackColor = Color.White };
        exportPanel.Paint += (s, e) =>
            e.Graphics.DrawLine(new Pen(Color.FromArgb(229, 231, 235)), 0, 0, exportPanel.Width, 0);

        var lblExport = new Label
        {
            Text = "导出文件夹:",
            AutoSize = true,
            Location = new Point(16, 14),
            ForeColor = Color.FromArgb(55, 65, 81),
        };
        _txtExportDir = new TextBox { Width = 440, Location = new Point(100, 10) };
        var btnBrowseDir = new Button
        {
            Text = "浏览...",
            Location = new Point(546, 9),
            Size = new Size(72, 27),
            FlatStyle = FlatStyle.Flat,
        };
        btnBrowseDir.Click += OnBrowseExportDir;

        _chkExcludeSystem = new CheckBox
        {
            Text = "排除系统 DLL",
            Checked = true,
            AutoSize = true,
            Location = new Point(632, 13),
        };
        _chkExcludeSystem.CheckedChanged += OnExportOptionChanged;
        _chkCopyExe = new CheckBox
        {
            Text = "同时复制主程序",
            Checked = true,
            AutoSize = true,
            Location = new Point(756, 13),
            ForeColor = Color.FromArgb(55, 65, 81),
        };
        _chkCopyExe.CheckedChanged += OnExportOptionChanged;
        _chkMinimal = new CheckBox
        {
            Text = "最小集 (仅携带非系统 DLL, 目标机器免装运行库)",
            Checked = true,
            AutoSize = true,
            Location = new Point(460, 46),
            ForeColor = Color.FromArgb(55, 65, 81),
        };
        _chkSkipMismatch = new CheckBox
        {
            Text = "排除架构不匹配 DLL",
            Checked = true,
            AutoSize = true,
            Location = new Point(815, 46),
            ForeColor = Color.FromArgb(55, 65, 81),
        };
        _chkSkipMismatch.CheckedChanged += OnExportOptionChanged;
        _lblExportEstimate = new Label
        {
            Text = "",
            AutoSize = true,
            Location = new Point(466, 74),
            Font = new Font("Microsoft YaHei UI", 9.5F, FontStyle.Bold),
            ForeColor = AccentColor,
            Visible = false,
        };

        _btnExport = new Button
        {
            Text = "导出 DLL 并生成清单",
            Size = new Size(180, 32),
            Location = new Point(16, 40),
            Enabled = false,
            FlatStyle = FlatStyle.Flat,
            BackColor = AccentColor,
            ForeColor = Color.White,
        };
        _btnExport.FlatAppearance.BorderSize = 0;
        _btnExport.Click += OnExport;
        _btnOpenDir = new Button
        {
            Text = "打开导出目录",
            Size = new Size(120, 32),
            Location = new Point(204, 40),
            Enabled = false,
            FlatStyle = FlatStyle.Flat,
        };
        _btnOpenDir.Click += (_, _) => OpenInExplorer(_lastExportDir);
        _btnManifestOnly = new Button
        {
            Text = "仅生成清单",
            Size = new Size(110, 32),
            Location = new Point(332, 40),
            Enabled = false,
            FlatStyle = FlatStyle.Flat,
        };
        _btnManifestOnly.Click += OnManifestOnly;

        exportPanel.Controls.AddRange(new Control[]
        {
            lblExport, _txtExportDir, btnBrowseDir, _chkExcludeSystem, _chkCopyExe, _chkMinimal, _chkSkipMismatch,
            _lblExportEstimate, _btnExport, _btnOpenDir, _btnManifestOnly,
        });

        // ---- 状态栏 ----
        var status = new StatusStrip { SizingGrip = false, BackColor = Color.White };
        _statusLabel = new ToolStripStatusLabel("请选择一个 exe 文件后开始分析")
        {
            Spring = true,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = MutedColor,
        };
        _progress = new ToolStripProgressBar { Visible = false, Width = 160 };
        _btnCancel = new ToolStripStatusLabel("取消") { ForeColor = DangerColor, Visible = false, IsLink = true };
        _btnCancel.Click += (_, _) => _ctSource?.Cancel();
        status.Items.AddRange(new ToolStripItem[] { _statusLabel, _progress, _btnCancel });

        // 注意 WinForms Dock 装填顺序：先加的占据边缘最内侧
        Controls.Add(_grid);
        Controls.Add(_filterPanel);
        Controls.Add(_summaryPanel);
        Controls.Add(_dropZone);
        Controls.Add(header);
        Controls.Add(exportPanel);
        Controls.Add(status);

        LoadSettings();
        FormClosing += (_, _) => { _ctSource?.Cancel(); SaveSettings(); };
    }

    private void DrawDropZoneBorder(object? sender, PaintEventArgs e)
    {
        bool hot = _dropZone.BackColor == DropZoneHot;
        using var pen = new Pen(hot ? AccentColor : Color.FromArgb(191, 219, 254), hot ? 2F : 1.5F);
        pen.DashStyle = hot
            ? System.Drawing.Drawing2D.DashStyle.Solid
            : System.Drawing.Drawing2D.DashStyle.Dash;
        e.Graphics.DrawRectangle(pen, 1, 1, _dropZone.Width - 3, _dropZone.Height - 3);
    }

    // ================= 拖拽支持 =================

    // ---- 快捷方式 (.lnk) 解析：COM IShellLinkW + IPersistFile ----
    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCom { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        // 仅需 GetPath（vtable 首个方法，后续成员无需声明）
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cch, IntPtr pfd, uint fFlags);
    }

    [ComImport, Guid("0000010B-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        // IPersist
        void GetClassID(out Guid pClassID);
        // IPersistFile（后续成员无需声明）
        [PreserveSig] int IsDirty();
        [PreserveSig] int Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
    }

    /// <summary>解析 .lnk 快捷方式的目标路径；失败返回 null。支持最多 4 层 .lnk 嵌套。</summary>
    private static string? ResolveShortcut(string lnkPath)
    {
        string current = lnkPath;
        for (int depth = 0; depth < 4 && Path.GetExtension(current).Equals(".lnk", StringComparison.OrdinalIgnoreCase); depth++)
        {
            string? target = null;
            try
            {
                var link = (IShellLinkW)new ShellLinkCom();
                var persist = (IPersistFile)link;
                if (persist.Load(current, 0 /* STGM_READ */) != 0) return null;
                var sb = new StringBuilder(1024);
                link.GetPath(sb, sb.Capacity, IntPtr.Zero, 0 /* SLGP_DEFAULT */);
                target = sb.ToString();
            }
            catch { return null; }
            if (string.IsNullOrWhiteSpace(target)) return null;
            current = Environment.ExpandEnvironmentVariables(target.Trim());
        }
        return current;
    }


    private void OnFormDragEnter(object? sender, DragEventArgs e)
    {
        if (_busy) { e.Effect = DragDropEffects.None; return; }
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true)
        {
            e.Effect = DragDropEffects.Copy;
            _dropZone.BackColor = DropZoneHot;
            _lblDropTitle.Text = "松开鼠标开始分析";
            _dropZone.Invalidate();
        }
        else
        {
            e.Effect = DragDropEffects.None;
        }
    }

    private void OnFormDragLeave(object? sender, EventArgs e)
    {
        ResetDropZone();
    }

    private void OnFormDragDrop(object? sender, DragEventArgs e)
    {
        ResetDropZone();
        if (_busy) return;
        if (e.Data?.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;

        if (files.Length > 1)
            SetStatus($"一次只分析一个文件，已取第一个: {Path.GetFileName(files[0])}", MutedColor);

        string file = files[0];
        string ext = Path.GetExtension(file).ToLowerInvariant();

        // .lnk 快捷方式由 AnalyzeInternal 统一解析到真实目标
        if (ext is not (".lnk" or ".exe" or ".dll"))
        {
            MessageBox.Show(this, $"「{Path.GetFileName(file)}」不是 exe/dll 文件，无法分析。", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        AnalyzeInternal(file);
    }

    private void ResetDropZone()
    {
        _dropZone.BackColor = DropZoneIdle;
        _lblDropTitle.Text = string.IsNullOrEmpty(_exePath)
            ? "将 EXE 文件或其快捷方式拖拽到窗口任意位置，或点击此处选择"
            : "将 EXE 文件或其快捷方式拖拽到窗口任意位置，或点击此处更换";
        _dropZone.Invalidate();
    }

    private void UpdateDropZoneTarget()
    {
        _lblDropTarget.Text = _exePath;
        _lblDropTitle.Text = "将 EXE 文件或其快捷方式拖拽到窗口任意位置，或点击此处更换";
    }

    // ================= 文件选择 / 分析 =================

    private void OnBrowseExe(object? sender, EventArgs e)
    {
        if (_busy) return;
        using var dlg = new OpenFileDialog
        {
            Title = "选择要分析的 EXE 文件",
            Filter = "可执行文件 (*.exe)|*.exe|动态库 (*.dll)|*.dll|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (!string.IsNullOrWhiteSpace(_exePath))
        {
            try { dlg.InitialDirectory = Path.GetDirectoryName(_exePath); } catch { }
        }
        if (dlg.ShowDialog(this) == DialogResult.OK)
            AnalyzeInternal(dlg.FileName);
    }

    private void OnAnalyze(object? sender, EventArgs e)
    {
        if (!string.IsNullOrEmpty(_exePath)) AnalyzeInternal(_exePath);
    }

    private async void AnalyzeInternal(string path)
    {
        if (_busy)
        {
            MessageBox.Show(this, "正在分析中，请等待完成或点击状态栏「取消」。", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // ---- 前置路径校验（同步快速失败）----
        path = path.Trim().Trim('"');
        if (path.Length == 0)
        {
            ShowError("路径为空。", "错误");
            return;
        }
        if (!File.Exists(path))
        {
            ShowError($"文件不存在:\n{path}", "错误");
            return;
        }
        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex)
        {
            ShowError($"路径非法: {ex.Message}", "错误");
            return;
        }

        // ---- 快捷方式 (.lnk)：解析到真实目标 ----
        if (Path.GetExtension(full).Equals(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            string? target = ResolveShortcut(full);
            if (string.IsNullOrWhiteSpace(target))
            {
                ShowError($"无法解析快捷方式:\n{full}\n可能指向虚拟位置（如控制面板项），请直接拖入实际的 exe 文件。", "提示");
                return;
            }
            if (!File.Exists(target))
            {
                ShowError($"快捷方式指向的文件不存在:\n{target}\n目标程序可能已被移动或卸载。", "提示");
                return;
            }
            try { full = Path.GetFullPath(target); }
            catch (Exception ex)
            {
                ShowError($"快捷方式目标路径非法: {ex.Message}", "错误");
                return;
            }
            SetStatus($"已解析快捷方式 → {full}", MutedColor);
        }

        if (Path.GetExtension(full).ToLowerInvariant() is not (".exe" or ".dll"))
        {
            ShowError("请选择 .exe 可执行文件（也支持直接分析 .dll）。", "提示");
            return;
        }

        var pe = PeParser.Parse(full);
        if (pe.Error != null)
        {
            ShowError($"无法解析该文件:\n{pe.Error}", "解析失败");
            SetStatus($"解析失败: {pe.Error}", DangerColor);
            return;
        }
        if (pe.Arch == PeArch.Unknown && pe.ImportDlls.Count == 0 && pe.DelayImportDlls.Count == 0)
        {
            ShowError("该文件没有任何导入信息，可能不是可执行文件。", "解析失败");
            return;
        }

        // ---- 异步执行递归解析 ----
        _exePath = full;
        _exePe = pe;
        UpdateDropZoneTarget();
        Text = $"DllTrace - {Path.GetFileName(full)}";   // 标题栏跟随分析对象
        SetBusy(true, "正在分析依赖...");

        _ctSource = new CancellationTokenSource();
        var ct = _ctSource.Token;
        var progress = new Progress<ResolveProgress>(p =>
            SetStatus($"正在解析: {p.CurrentName}  (已解析 {p.Resolved}, 队列 {p.Queued})", AccentColor));

        try
        {
            var resolver = new DependencyResolver(full, pe);
            var (dlls, _) = await Task.Run(() => resolver.Analyze(full, pe, progress, ct), ct);

            _results = dlls;
            _treeEdges = resolver.Edges;
            _treeRootKey = resolver.RootKey;
            _treeRootName = Path.GetFileName(full);
            _conflicts = null;   // 新分析, 版本冲突扫描缓存作废
            _summaryPanel.Visible = true;
            _filterPanel.Visible = true;
            FillSummary();
            FillGrid();

            int found = dlls.Count(d => d.Found);
            int missing = dlls.Count(IsEffectiveMissing);
            int conditional = dlls.Count(IsAutoConditional);
            int mismatch = dlls.Count(d => d.ArchMismatch);
            int startup = dlls.Count(d => d.Found && !d.IsSystem && d.RequiredAtStartup);
            SetStatus($"依赖总数 {dlls.Count} | 已找到 {found} | 缺失 {missing}" +
                      (conditional > 0 ? $" | 按需组件 {conditional}" : "") +
                      (mismatch > 0 ? $" | 架构不匹配 {mismatch}" : "") +
                      $" | 启动必需非系统 DLL {startup} 个" +
                      (_chkMinimal.Checked ? " (最小集导出已开启)" : ""),
                      missing > 0 ? DangerColor : OkColor);

            // 导出目录默认值：exe 旁的 "名称_DLLs"（仅当为空时）
            if (_txtExportDir.Text.Trim().Length == 0)
            {
                try
                {
                    _txtExportDir.Text = Path.Combine(
                        Path.GetDirectoryName(full) ?? "",
                        Path.GetFileNameWithoutExtension(full) + "_DLLs");
                }
                catch { }
            }
            _btnExport.Enabled = dlls.Count > 0;

            if (pe.Arch == PeArch.Unknown)
                MessageBox.Show(this, "警告: 未能识别主程序架构，架构一致性检查不可用。", "提示",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (OperationCanceledException)
        {
            SetStatus("分析已取消。", MutedColor);
        }
        catch (UnauthorizedAccessException)
        {
            ShowError("读取被拒绝: 权限不足。\n请以管理员身份运行本工具，或检查文件 ACL。", "错误");
            SetStatus("分析失败: 权限不足", DangerColor);
        }
        catch (IOException ex)
        {
            ShowError($"读取失败 (文件可能被占用):\n{ex.Message}", "错误");
            SetStatus("分析失败: IO 错误", DangerColor);
        }
        catch (Exception ex)
        {
            ShowError($"分析过程发生未预期异常:\n{ex}", "错误");
            SetStatus("分析失败", DangerColor);
        }
        finally
        {
            SetBusy(false);
            ResetDropZone();
        }
    }

    // ================= 摘要与表格 =================

    /// <summary>当前筛选命中的条目 (与结果表格同一口径)。</summary>
    private List<DllInfo> FilteredView() => ApplyFilter().ToList();

    /// <summary>统计卡片悬停口径说明。</summary>
    private readonly ToolTip _chipTooltip = new();

    private void FillSummary()
    {
        // 卡片取值 lambda 直接读 FilteredView() (当前筛选命中的条目) 实时计算:
        // 1) 不能闭包本次调用的局部变量 —— _chips 只在首次创建,
        //    闭包局部变量会导致第二次及以后的分析仍显示第一次的数字 (统计冻结 bug);
        // 2) 不能直接读 _results —— 统计卡片要与筛选联动, 筛选后显示命中条数而非总依赖数。
        if (_chips.Count == 0)
        {
            var defs = new (string Caption, Func<int> Value, Color Hot, string Hint)[]
            {
                ("依赖总数",   () => FilteredView().Count,                             AccentColor, "当前筛选命中的依赖条数, 与「导出筛选结果」范围一致"),
                ("已找到",     () => FilteredView().Count(d => d.Found),               OkColor,     "在 exe 目录 / 对应位数系统目录 / PATH 中定位到文件的依赖"),
                ("缺失",       () => FilteredView().Count(IsEffectiveMissing),         DangerColor, "未定位到文件, 且未被忽略、不属于按需组件 (需重点关注)"),
                ("已忽略",     () => FilteredView().Count(IsIgnoredMissing),           MutedColor,  "用户手动标记为可忽略的缺失项 (设置文件中持久化)"),
                ("按需组件",   () => FilteredView().Count(IsAutoConditional),          MutedColor,  "内置知识库识别的 Windows 运行时按需提供组件 (非缺失)"),
                ("系统组件",   () => FilteredView().Count(d => d.Found && d.IsSystem), MutedColor,  "Windows 原生自带的组件 (后续安装的不算)"),
                ("架构不匹配", () => FilteredView().Count(d => d.ArchMismatch),        WarnColor,   "位数与主程序不一致, 实际运行时无法加载"),
            };
            foreach (var def in defs)
            {
                var chip = new Panel { Width = 110, Height = 38, Margin = new Padding(0, 0, 8, 0), BackColor = Color.White };
                chip.Paint += (s, e) =>
                {
                    using var pen = new Pen(Color.FromArgb(229, 231, 235));
                    e.Graphics.DrawRectangle(pen, 0, 0, chip.Width - 1, chip.Height - 1);
                };
                var num = new Label
                {
                    Font = new Font("Microsoft YaHei UI", 11F, FontStyle.Bold),
                    AutoSize = true,
                    Location = new Point(10, 1),
                };
                var caption = new Label
                {
                    Font = new Font("Microsoft YaHei UI", 7.8F),
                    AutoSize = true,
                    Location = new Point(10, 21),
                    ForeColor = MutedColor,
                    Text = def.Caption,
                };
                chip.Controls.Add(num);
                chip.Controls.Add(caption);
                _summaryPanel.Controls.Add(chip);
                _chips.Add((num, def.Value, def.Hot));
                // 注意: ToolTip 设在父 Panel 上不会覆盖子 Label —— 必须逐个设置,
                // 否则鼠标悬停在数字/文字上时提示不弹出
                _chipTooltip.SetToolTip(chip, def.Hint);
                _chipTooltip.SetToolTip(num, def.Hint);
                _chipTooltip.SetToolTip(caption, def.Hint);
            }
        }

        foreach (var (num, value, hot) in _chips)
        {
            num.Text = value().ToString();
            num.ForeColor = hot;
        }
    }

    private void FillGrid()
    {
        if (_results.Count == 0 || IsDisposed) return;
        var view = ApplyFilter().ToList();
        _grid.SuspendLayout();
        _grid.Rows.Clear();
        foreach (var d in view)
        {
            string archText = d.IsApiSet ? "-" : PeParser.ArchToString(d.Arch);
            string status = BuildStatus(d);
            int rowIdx = _grid.Rows.Add(d.Name, d.FullPath, d.Found, d.IsSystem, archText, d.Level, status);
            var row = _grid.Rows[rowIdx];
            row.Tag = d;

            // 行级视觉分组: 状态前景色 + 淡色底 (缺失淡红 / 不匹配淡橙 / 忽略与按需淡灰)
            bool ignored = IsIgnoredMissing(d) || IsAutoConditional(d);
            if (ignored)
                row.DefaultCellStyle.ForeColor = MutedColor;
            else if (!d.Found)
                row.DefaultCellStyle.ForeColor = DangerColor;
            else if (d.ArchMismatch)
                row.DefaultCellStyle.ForeColor = WarnColor;
            else if (d.IsSystem)
                row.DefaultCellStyle.ForeColor = Color.FromArgb(96, 96, 96);
            else
                row.DefaultCellStyle.ForeColor = InkDark;

            row.DefaultCellStyle.BackColor =
                ignored ? MutedBg
                : !d.Found ? DangerBg
                : d.ArchMismatch ? WarnBg
                : rowIdx % 2 == 1 ? AltRowBg
                : Color.White;
        }
        _grid.ResumeLayout();

        // 统计卡片与筛选联动: 每次筛选变化 (FillGrid 由各筛选控件事件触发) 同步刷新卡片数字
        FillSummary();

        // 导出按钮跟随筛选结果: 空结果不可导出
        _btnExport.Enabled = view.Count > 0 && !_busy;
        _btnExport.Text = view.Count > 0
            ? $"导出筛选结果 ({view.Count})"
            : "导出筛选结果 (0 条)";
        _btnManifestOnly.Enabled = view.Count > 0 && !_busy;

        UpdateStatusBar(view);
    }

    /// <summary>状态栏: 筛选命中 / 有效缺失 / 导出预估 (复制数量与总体积)。</summary>
    private void UpdateStatusBar(List<DllInfo> view)
    {
        if (_results.Count == 0 || IsDisposed) return;
        int missing = _results.Count(IsEffectiveMissing);
        int ignored = _results.Count(IsIgnoredMissing);
        int conditional = _results.Count(IsAutoConditional);
        var extra = new List<string>();
        if (ignored > 0) extra.Add($"已忽略 {ignored}");
        if (conditional > 0) extra.Add($"按需组件 {conditional}");

        // 导出预估: 按当前筛选 + 导出选项, 预计复制的数量与总体积 (口径与 DllExporter 一致)
        bool exclSys = _chkExcludeSystem.Checked, mini = _chkMinimal.Checked, skipM = _chkSkipMismatch.Checked;
        int willCopy = 0, willSkip = 0; long totalBytes = 0;
        foreach (var d in view)
        {
            if (!d.Found || ((exclSys || mini) && d.IsSystem) || d.IsApiSet || (skipM && d.ArchMismatch))
            {
                willSkip++;
                continue;
            }
            willCopy++;
            if (!_fileSizeCache.TryGetValue(d.FullPath, out long len))
            {
                try { len = new FileInfo(d.FullPath).Length; } catch { len = 0; }
                _fileSizeCache[d.FullPath] = len;
            }
            totalBytes += len;
        }
        // 勾选"同时复制主程序"时把主程序体积计入预估
        if (_chkCopyExe.Checked && !string.IsNullOrEmpty(_exePath))
        {
            willCopy++;
            if (!_fileSizeCache.TryGetValue(_exePath, out long exeLen))
            {
                try { exeLen = new FileInfo(_exePath).Length; } catch { exeLen = 0; }
                _fileSizeCache[_exePath] = exeLen;
            }
            totalBytes += exeLen;
        }

        // 显眼位置: 导出面板右上角, 蓝色加粗, 随筛选与导出选项实时刷新
        _lblExportEstimate.Visible = true;
        _lblExportEstimate.Text = $"导出预估: 复制 {willCopy} 个 ({FormatSize(totalBytes)}), 跳过 {willSkip} 个";

        SetStatus($"显示 {view.Count} / 共 {_results.Count} 条 | 有效缺失 {missing}" +
                  (extra.Count > 0 ? $" ({string.Join(", ", extra)})" : "") +
                  $" | 导出预估: 复制 {willCopy} 个 ({FormatSize(totalBytes)}), 跳过 {willSkip} 个", MutedColor);
    }

    private static string FormatSize(long bytes) =>
        bytes >= 1L << 20 ? $"{bytes / 1048576.0:0.#} MB" :
        bytes >= 1L << 10 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes} B";

    /// <summary>缺失、未被用户忽略、且不属于内置按需组件知识库的 DLL 才视为"有效缺失"。</summary>
    private bool IsEffectiveMissing(DllInfo d) =>
        !d.Found && !d.KnownConditional && !_ignoredMissing.Contains(SystemInfo.NormalizeName(d.Name));

    private bool IsIgnoredMissing(DllInfo d) =>
        !d.Found && !d.KnownConditional && _ignoredMissing.Contains(SystemInfo.NormalizeName(d.Name));

    /// <summary>命中内置知识库的"运行时按需加载"组件 (自动归类, 不计入缺失, 无需用户手动忽略)。</summary>
    private bool IsAutoConditional(DllInfo d) => !d.Found && d.KnownConditional;

    /// <summary>
    /// 表头自绘: 排序列画蓝色高亮背景 + 大号实心箭头（内置 SortGlyph 只有几像素的浅灰小三角,
    /// 在 EnableHeadersVisualStyles=false 下几乎不可见）; 未排序列画浅灰双三角提示可排序。
    /// </summary>
    private void OnHeaderPaint(object? sender, DataGridViewCellPaintingEventArgs e)
    {
        if (e.RowIndex != -1 || e.ColumnIndex < 0 || e.ColumnIndex >= _grid.Columns.Count || e.Graphics is null) return;
        var col = _grid.Columns[e.ColumnIndex];
        bool sorted = col.Name == _sortColumn;

        e.Handled = true;
        e.Paint(e.ClipBounds, DataGridViewPaintParts.Background | DataGridViewPaintParts.Border);
        using (var bg = new SolidBrush(sorted ? Color.FromArgb(219, 234, 254) : Color.FromArgb(249, 250, 251)))
            e.Graphics.FillRectangle(bg, e.CellBounds);
        e.Paint(e.ClipBounds, DataGridViewPaintParts.Border);   // 填充后重画边框

        var textBounds = new Rectangle(e.CellBounds.X + 6, e.CellBounds.Y, e.CellBounds.Width - 6, e.CellBounds.Height);
        TextRenderer.DrawText(e.Graphics, col.HeaderText,
            _grid.ColumnHeadersDefaultCellStyle.Font, textBounds,
            sorted ? AccentColor : Color.FromArgb(55, 65, 81),
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);

        // 箭头区域: 靠右, 垂直居中
        const float W = 12f, H = 8f;                            // 排序列实心三角尺寸
        float cx = e.CellBounds.Right - W - 10f;
        float cy = e.CellBounds.Top + e.CellBounds.Height / 2f;

        if (sorted)
        {
            using var brush = new SolidBrush(AccentColor);
            e.Graphics.FillPolygon(brush,
                _sortAsc ? TriUp(cx, cy, W, H) : TriDown(cx, cy, W, H));
        }
        else
        {
            // 可排序提示: 上下两个小实心三角, 低对比灰
            const float w2 = 8f, h2 = 4f;
            using var brush = new SolidBrush(Color.FromArgb(203, 213, 225));
            e.Graphics.FillPolygon(brush, TriUp(cx + (W - w2) / 2, cy - h2 - 1f, w2, h2));
            e.Graphics.FillPolygon(brush, TriDown(cx + (W - w2) / 2, cy + 1f, w2, h2));
        }
    }

    private static PointF[] TriUp(float cx, float cy, float w, float h) =>
        new[] { new PointF(cx, cy + h / 2), new PointF(cx + w, cy + h / 2), new PointF(cx + w / 2, cy - h / 2) };

    private static PointF[] TriDown(float cx, float cy, float w, float h) =>
        new[] { new PointF(cx, cy - h / 2), new PointF(cx + w, cy - h / 2), new PointF(cx + w / 2, cy + h / 2) };

    private void OnHeaderSort(object? sender, DataGridViewCellMouseEventArgs e)
    {
        if (e.ColumnIndex < 0 || e.ColumnIndex >= _grid.Columns.Count) return;
        string col = _grid.Columns[e.ColumnIndex].Name;
        if (_sortColumn == col)
        {
            if (_sortAsc) _sortAsc = false;               // 升 -> 降
            else { _sortColumn = null; _sortAsc = true; } // 降 -> 取消
        }
        else
        {
            _sortColumn = col; _sortAsc = true;
        }
        FillGrid();
    }

    private IEnumerable<DllInfo> ApplyFilter()
    {
        IEnumerable<DllInfo> q = _results;
        // Excel 式复选筛选: 每个维度保留勾选的选项, 任一勾选项命中即保留该行
        foreach (var dim in FilterDimNames)
        {
            var sel = _filterSel[dim];
            var defs = _filterDefs.Where(f => f.Dim == dim).ToList();
            q = q.Where(d => defs.Any(f => sel.Contains(f.Label) && f.Test(d)));
        }
        string kw = _txtSearch.Text.Trim();
        if (kw.Length > 0)
            q = q.Where(d => d.Name.Contains(kw, StringComparison.OrdinalIgnoreCase)
                          || d.FullPath.Contains(kw, StringComparison.OrdinalIgnoreCase)
                          || d.RequestedBy.Contains(kw, StringComparison.OrdinalIgnoreCase));

        var list = q.OrderBy(d => d.Level)
                    .ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
        if (_sortColumn != null)
        {
            Comparison<DllInfo> cmp = _sortColumn switch
            {
                "colName"   => (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
                "colPath"   => (a, b) => string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase),
                "colFound"  => (a, b) => a.Found.CompareTo(b.Found),
                "colSystem" => (a, b) => a.IsSystem.CompareTo(b.IsSystem),
                "colArch"   => (a, b) => a.Arch.CompareTo(b.Arch),
                "colLevel"  => (a, b) => a.Level.CompareTo(b.Level),
                "colStatus" => (a, b) => string.Compare(BuildStatus(a), BuildStatus(b), StringComparison.OrdinalIgnoreCase),
                _           => (a, b) => 0,
            };
            list.Sort(cmp);
            if (!_sortAsc) list.Reverse();
        }
        return list;
    }

    /// <summary>当前筛选条件的可读描述（用于清单/状态栏）。</summary>
    private string FilterDescription()
    {
        var parts = new List<string>();
        foreach (var dim in FilterDimNames)
        {
            var sel = _filterSel[dim];
            var defs = _filterDefs.Where(f => f.Dim == dim).ToList();
            if (sel.Count == defs.Count)
            {
                parts.Add($"{dim}=全部");
                continue;
            }
            var names = defs.Where(f => sel.Contains(f.Label)).Select(f => f.Label).ToList();
            parts.Add($"{dim}=" + (names.Count > 0 ? string.Join("+", names) : "无"));
        }
        string kw = _txtSearch.Text.Trim();
        if (kw.Length > 0) parts.Add($"关键词\"{kw}\"");
        return string.Join(", ", parts);
    }

    /// <summary>是否存在生效的筛选 (任一维度未全选 或 关键词非空)。</summary>
    private bool FilterActive() =>
        FilterDimNames.Any(dim => _filterSel[dim].Count < _filterDefs.Count(f => f.Dim == dim))
        || _txtSearch.Text.Trim().Length > 0;

    /// <summary>导出选项 (排除系统 / 最小集 / 排除架构不匹配) 变化时刷新导出预估, 不影响表格。</summary>
    private void OnExportOptionChanged(object? sender, EventArgs e)
    {
        if (_results.Count == 0 || IsDisposed) return;
        UpdateStatusBar(ApplyFilter().ToList());
    }

    private void OnResetFilter(object? sender, EventArgs e)
    {
        foreach (var dim in FilterDimNames)
        {
            _filterSel[dim] = new HashSet<string>(
                _filterDefs.Where(f => f.Dim == dim).Select(f => f.Label), StringComparer.Ordinal);
            UpdateFilterButton(dim);
        }
        _txtSearch.Text = "";
        FillGrid();
        SetStatus("筛选已重置。", MutedColor);
    }

    // ================= Excel 式复选筛选下拉 =================

    /// <summary>打开/关闭某个维度的复选筛选面板 (点击按钮切换; 点击面板外自动关闭)。</summary>
    private void ToggleFilterPopup(string dim, Button anchor)
    {
        if (_filterPopups.TryGetValue(dim, out var open) && open.Visible)
        {
            open.Close();
            return;
        }
        // 点按钮时面板刚因失焦自动关闭的情形: 视为"关闭"而非立即重开
        if (_lastPopupCloseDim == dim && (DateTime.Now - _lastPopupCloseTime).TotalMilliseconds < 300)
            return;
        CloseFilterPopups();

        var defs = _filterDefs.Where(f => f.Dim == dim).ToList();
        var sel = _filterSel[dim];

        var popup = new Form
        {
            FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false,
            ShowIcon = false,
            MinimizeBox = false,
            MaximizeBox = false,
            StartPosition = FormStartPosition.Manual,
            BackColor = Color.White,
            KeyPreview = true,
            Owner = this,
            Size = new Size(190, 40 + defs.Count * 26 + 34),
        };

        var panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(10, 8, 10, 6),
            BorderStyle = BorderStyle.FixedSingle,
        };

        var allCheck = new CheckBox { Text = "(全选)", AutoSize = true, ForeColor = MutedColor, Checked = sel.Count == defs.Count };
        panel.Controls.Add(allCheck);
        panel.Controls.Add(new Label { Width = 168, Height = 1, BackColor = Color.FromArgb(229, 231, 235) });
        var itemBoxes = new List<(CheckBox Box, string Label)>();
        foreach (var f in defs)
        {
            var box = new CheckBox { Text = f.Label, AutoSize = true, Checked = sel.Contains(f.Label) };
            var captured = dim;
            box.CheckedChanged += (_, _) =>
            {
                if (_syncingFilters) return;
                if (box.Checked) sel.Add(f.Label); else sel.Remove(f.Label);
                UpdateFilterButton(captured);
                FillGrid();
            };
            itemBoxes.Add((box, f.Label));
            panel.Controls.Add(box);
        }

        allCheck.CheckedChanged += (_, _) =>
        {
            _syncingFilters = true;
            try
            {
                foreach (var (box, _) in itemBoxes)
                    box.Checked = allCheck.Checked;
                foreach (var f in defs)
                    if (allCheck.Checked) sel.Add(f.Label); else sel.Remove(f.Label);
            }
            finally { _syncingFilters = false; }
            UpdateFilterButton(dim);
            FillGrid();
        };
        var done = new LinkLabel { Text = "完成", AutoSize = true, LinkColor = AccentColor, LinkBehavior = LinkBehavior.HoverUnderline };
        done.Click += (_, _) => popup.Close();
        panel.Controls.Add(done);

        popup.Controls.Add(panel);
        // 点击面板外任何地方 (主窗体获得焦点) → 面板失焦自动关闭
        popup.Deactivate += (_, _) =>
        {
            _lastPopupCloseTime = DateTime.Now;
            _lastPopupCloseDim = dim;
            popup.Close();
        };
        popup.KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) popup.Close(); };

        popup.Location = anchor.PointToScreen(new Point(0, anchor.Height + 2));
        var wa = Screen.FromControl(anchor).WorkingArea;
        if (popup.Right > wa.Right) popup.Location = new Point(wa.Right - popup.Width, popup.Top);
        if (popup.Bottom > wa.Bottom) popup.Location = new Point(popup.Left, Math.Max(wa.Top, wa.Bottom - popup.Height));
        popup.Show(this);
        _filterPopups[dim] = popup;
    }

    private void CloseFilterPopups()
    {
        foreach (var p in _filterPopups.Values.Where(p => p.Visible))
            p.Close();
    }

    private void UpdateFilterButton(string dim)
    {
        if (!_filterButtons.TryGetValue(dim, out var btn)) return;
        var sel = _filterSel[dim];
        int total = _filterDefs.Count(f => f.Dim == dim);
        int n = _filterDefs.Count(f => f.Dim == dim && sel.Contains(f.Label));
        btn.Text = n == total ? $"{dim} ▾" : $"{dim}({n}/{total}) ▾";
        btn.ForeColor = n == total ? Color.FromArgb(55, 65, 81) : AccentColor;
    }

    private void IgnoreSelectedMissing()
    {
        var d = SelectedDll;
        if (d == null || d.Found) return;
        string key = SystemInfo.NormalizeName(d.Name);
        if (!_ignoredMissing.Add(key)) return;
        SaveSettings();
        FillSummary();
        FillGrid();
        SetStatus($"已忽略 {d.Name}: 该 DLL 视为运行时按需加载, 不再计入缺失与警告 (清单中仍会记录)。", OkColor);
    }

    private void UnignoreSelectedMissing()
    {
        var d = SelectedDll;
        if (d == null || d.Found) return;
        string key = SystemInfo.NormalizeName(d.Name);
        if (!_ignoredMissing.Remove(key)) return;
        SaveSettings();
        FillSummary();
        FillGrid();
        SetStatus($"已取消忽略 {d.Name}: 恢复计入缺失统计与导出警告。", MutedColor);
    }

    private string BuildStatus(DllInfo d)
    {
        if (!d.Found)
        {
            if (d.KnownConditional) return "按需加载组件 (Windows 运行时按需提供)";
            if (IsIgnoredMissing(d)) return "缺失 (已忽略: 运行时按需加载)";
            return d.IsSystem ? "KnownDLL (未定位文件)" : "缺失";
        }
        var parts = new List<string>();
        if (d.IsApiSet) parts.Add("API Set 虚拟 DLL");
        if (d.DelayLoaded) parts.Add("延迟加载");
        if (d.ArchMismatch) parts.Add($"架构不匹配 ({PeParser.ArchToString(d.Arch)})");
        if (d.Error != null) parts.Add(d.Error);
        if (parts.Count == 0)
            parts.Add(d.Level == 0 ? "直接依赖" : "间接依赖");
        return string.Join(" | ", parts);
    }

    private void OnCellFormatting(object? sender, DataGridViewCellFormattingEventArgs e)
    {
        if (e.RowIndex < 0) return;
        var d = _grid.Rows[e.RowIndex].Tag as DllInfo;

        switch (e.ColumnIndex)
        {
            case 0: // DLL 名称: 状态色 + 问题行加粗
                if (d == null) break;
                if (IsIgnoredMissing(d) || IsAutoConditional(d))
                    e.CellStyle.ForeColor = MutedColor;
                else if (!d.Found)
                {
                    e.CellStyle.ForeColor = DangerColor;
                    e.CellStyle.Font = GridBoldFont;
                }
                else if (d.ArchMismatch)
                {
                    e.CellStyle.ForeColor = WarnColor;
                    e.CellStyle.Font = GridBoldFont;
                }
                else
                    e.CellStyle.ForeColor = d.IsSystem ? Color.FromArgb(96, 96, 96) : InkDark;
                break;

            case 1: // 完整路径: 次要灰, 低于名称一档
                e.CellStyle.ForeColor = PathGray;
                break;

            case 2: // 找到: √ 绿 / × 红, 加粗
                if (e.Value is bool b)
                {
                    e.Value = b ? "√" : "×";
                    e.FormattingApplied = true;
                    e.CellStyle.ForeColor = b ? OkColor : DangerColor;
                    e.CellStyle.Font = GridBoldFont;
                }
                break;

            case 3: // 系统组件: 是 → 次要灰 (弱化), 否 → 深灰
                if (e.Value is bool sys)
                {
                    e.Value = sys ? "是" : "否";
                    e.FormattingApplied = true;
                    e.CellStyle.ForeColor = sys ? SysGray : InkDark;
                }
                break;

            case 4: // 架构: API Set "-" 次要灰; 不匹配橙色加粗
                if (d != null && d.IsApiSet)
                    e.CellStyle.ForeColor = SysGray;
                else if (d is { ArchMismatch: true })
                {
                    e.CellStyle.ForeColor = WarnColor;
                    e.CellStyle.Font = GridBoldFont;
                }
                else
                    e.CellStyle.ForeColor = InkDark;
                break;

            case 5: // 层级: 0 直接依赖深蓝强调, 间接依赖次要灰
                if (d != null)
                    e.CellStyle.ForeColor = d.Level == 0 ? LevelAccent : MutedColor;
                break;

            case 6: // 状态/备注: 按内容着色
                if (e.Value is string s)
                {
                    if (s.Contains("架构不匹配"))
                    {
                        e.CellStyle.ForeColor = WarnColor;
                        e.CellStyle.Font = GridBoldFont;
                    }
                    else if (s.Contains("延迟加载"))
                        e.CellStyle.ForeColor = DelayBlue;
                    else if (s.Contains("API Set") || s.Contains("按需加载"))
                        e.CellStyle.ForeColor = SysGray;
                    else if (s.Contains("解析错误"))
                        e.CellStyle.ForeColor = DangerColor;
                }
                break;
        }
    }

    private DllInfo? SelectedDll =>
        _grid.SelectedRows.Count > 0 ? _grid.SelectedRows[0].Tag as DllInfo : null;

    private void OnGridDoubleClick(object? sender, DataGridViewCellEventArgs e)
    {
        if (e.RowIndex >= 0) OpenRowFolder();
    }

    // ================= 依赖树视图 =================

    /// <summary>打开依赖树窗口 (无模态, 可与主列表对照)。</summary>
    private void OnShowTree(object? sender, EventArgs e)
    {
        if (_busy || _results.Count == 0 || _treeEdges == null) return;

        // 版本冲突扫描 (首次打开时执行一次, 之后复用缓存)
        if (_conflicts == null)
        {
            Cursor = Cursors.WaitCursor;
            try
            {
                _conflicts = VersionConflictScanner.Scan(_results);
            }
            catch
            {
                _conflicts = new Dictionary<string, IReadOnlyList<VersionCopy>>();
            }
            finally
            {
                Cursor = Cursors.Default;
            }
        }

        try
        {
            var form = new DependencyTreeForm(
                _treeRootName, _treeRootKey, _treeEdges, _results,
                FilteredView,
                LocateInGrid,
                d => IsIgnoredMissing(d) || IsAutoConditional(d),
                _conflicts);
            form.Show(this);
        }
        catch (Exception ex)
        {
            ShowError($"打开依赖树失败:\n{ex.Message}", "错误");
        }
    }

    /// <summary>在主列表中定位指定 DLL (清空选择 → 选中 → 滚动到可见)。</summary>
    public void LocateInGrid(string dllName)
    {
        foreach (DataGridViewRow row in _grid.Rows)
        {
            if (row.Tag is DllInfo d &&
                string.Equals(d.Name, dllName, StringComparison.OrdinalIgnoreCase))
            {
                _grid.ClearSelection();
                row.Selected = true;
                row.Cells[0].Selected = true;
                int target = Math.Max(0, row.Index - 5);
                if (_grid.FirstDisplayedScrollingRowIndex >= 0)
                    _grid.FirstDisplayedScrollingRowIndex = target;
                Activate();
                break;
            }
        }
    }
    private void OpenRowFolder()
    {
        var d = SelectedDll;
        if (d == null) return;
        if (!string.IsNullOrEmpty(d.FullPath) && File.Exists(d.FullPath))
            OpenInExplorer(d.FullPath, selectFile: true);
        else
            SetStatus($"{d.Name}: 没有可打开的文件路径", MutedColor);
    }

    private void CopyRowInfo(Func<DllInfo, string> selector)
    {
        var d = SelectedDll;
        if (d == null) return;
        string text = selector(d);
        if (!string.IsNullOrEmpty(text))
        {
            try { Clipboard.SetText(text); SetStatus($"已复制: {text}", MutedColor); } catch { }
        }
    }

    private static void OpenInExplorer(string path, bool selectFile = false)
    {
        try
        {
            if (selectFile && File.Exists(path))
                System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(path))
                System.Diagnostics.Process.Start("explorer.exe", path);
        }
        catch { /* 打开失败静默 */ }
    }

    // ================= 导出 =================

    private void OnBrowseExportDir(object? sender, EventArgs e)
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "选择 DLL 导出目标文件夹",
            ShowNewFolderButton = true,
        };
        string cur = _txtExportDir.Text.Trim();
        if (cur.Length > 0 && Directory.Exists(cur))
            dlg.SelectedPath = cur;
        else if (!string.IsNullOrEmpty(_exePath))
        {
            try { dlg.SelectedPath = Path.GetDirectoryName(_exePath) ?? ""; } catch { }
        }
        if (dlg.ShowDialog(this) == DialogResult.OK)
            _txtExportDir.Text = dlg.SelectedPath;
    }

    private async void OnExport(object? sender, EventArgs e)
    {
        if (_results.Count == 0 || _busy) return;

        // 导出范围 = 当前筛选结果; 空结果直接拦截
        var view = ApplyFilter().ToList();
        if (view.Count == 0)
        {
            MessageBox.Show(this,
                "当前筛选结果为空, 没有可导出的依赖。\n请调整筛选条件 (或点击「重置筛选」) 后再导出。",
                "无法导出", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        string dir = _txtExportDir.Text.Trim().Trim('"');
        if (dir.Length == 0)
        {
            MessageBox.Show(this, "请先选择导出文件夹。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        bool excludeSystem = _chkExcludeSystem.Checked;
        bool copyExe = _chkCopyExe.Checked;
        bool minimal = _chkMinimal.Checked;
        bool skipMismatch = _chkSkipMismatch.Checked;

        SetBusy(true, "正在导出...");
        _ctSource = new CancellationTokenSource();
        var ct = _ctSource.Token;
        var progress = new Progress<string>(msg => SetStatus($"正在复制: {msg}", AccentColor));
        bool filterActive = FilterActive();
        string scope = filterActive
            ? $"当前筛选 ({FilterDescription()}), {view.Count}/{_results.Count} 条"
            : "全部分析结果";

        try
        {
            var (records, fatal, complete) = await Task.Run(() =>
                DllExporter.Export(view, dir, excludeSystem, copyExe ? _exePath : null, progress, ct, minimal, skipMismatch, _ignoredMissing), ct);

            if (fatal != null)
            {
                MessageBox.Show(this, fatal, "导出失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                SetStatus("导出失败", DangerColor);
                return;
            }

            _lastExportDir = dir;
            _btnOpenDir.Enabled = true;

            string manifestPath = Path.Combine(dir, "manifest.txt");
            var (ok, err) = ManifestWriter.Write(manifestPath, _exePath, _exePe!.Arch, view,
                records, dir, excludeSystem, copyExe, complete, scope, _ignoredMissing, minimal, skipMismatch);

            int copied = records.Count(r => r.Outcome is CopyOutcome.Success or CopyOutcome.Overwritten);
            int skipped = records.Count(r => r.Outcome is CopyOutcome.SkippedSystem or CopyOutcome.SkippedApiSet
                                          or CopyOutcome.SkippedSamePath or CopyOutcome.SkippedMinimal
                                          or CopyOutcome.SkippedIgnored or CopyOutcome.SkippedArchMismatch);
            int failed = records.Count(r => r.Outcome is CopyOutcome.Failed or CopyOutcome.SourceMissing);

            string integrity = minimal
                ? (complete ? "完整性: 启动必需依赖已就位" : "完整性: 启动必需依赖有缺项 (详见清单)")
                : (complete ? "完整性: 通过" : "完整性: 有缺项 (详见清单)");
            SetStatus($"导出完成: 复制 {copied}, 跳过 {skipped}, 失败 {failed} | {integrity}" +
                      (ok ? $" | 清单: {manifestPath}" : " | 清单生成失败!"),
                      failed > 0 ? WarnColor : OkColor);

            if (!ok)
                MessageBox.Show(this, err, "清单生成失败", MessageBoxButtons.OK, MessageBoxIcon.Warning);

            var failList = records.Where(r => r.Outcome is CopyOutcome.Failed or CopyOutcome.SourceMissing).ToList();
            var missing = view.Where(d => IsEffectiveMissing(d) && !d.IsSystem).ToList();

            if (failList.Count > 0 || !complete || missing.Count > 0)
            {
                var lines = new List<string>();
                if (failList.Count > 0)
                {
                    lines.Add($"有 {failList.Count} 个文件复制失败:");
                    lines.AddRange(failList.Take(8).Select(f => $"  • {f.Dll.Name}: {f.Detail}"));
                    if (failList.Count > 8) lines.Add($"  ... 共 {failList.Count} 条, 详见 manifest.txt");
                }
                if (!complete)
                    lines.Add("导出目录尚不完整: 存在未就位的非系统依赖 (详见清单 [完整性校验])。");
                if (missing.Count > 0)
                {
                    lines.Add($"分析发现 {missing.Count} 个非系统 DLL 缺失, 主程序在缺少它们的机器上运行会报错:");
                    lines.AddRange(missing.Take(6).Select(d => $"  • {d.Name} (被 {d.RequestedBy} 引用)"));
                    if (missing.Count > 6) lines.Add($"  ... 共 {missing.Count} 个");
                }
                MessageBox.Show(this, string.Join("\n", lines), "导出结果 (有警告)",
                    MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            else
            {
                string minimalNote = minimal
                    ? "最小集模式: 系统组件未复制 (目标 Windows 自带), 程序所需的全部非系统依赖 (含 VC++/MFC 运行库与延迟加载依赖) 已就位。\n"
                    : "";
                MessageBox.Show(this,
                    $"导出完成!\n导出范围: {scope}\n复制 {copied} 个, 跳过 {skipped} 个 (系统 DLL / API Set / 同目录 / 最小集 / 架构不匹配)\n" +
                    minimalNote +
                    $"完整性校验通过: 筛选范围内的非系统依赖已就位, 可直接配合主程序加载。\n清单: {manifestPath}",
                    "导出结果", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
        catch (OperationCanceledException)
        {
            SetStatus("导出已取消 (已复制的文件保留)。", MutedColor);
        }
        catch (Exception ex)
        {
            ShowError($"导出发生未预期异常:\n{ex}", "错误");
            SetStatus("导出失败", DangerColor);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnManifestOnly(object? sender, EventArgs e)
    {
        if (_results.Count == 0 || _busy) return;
        var view = ApplyFilter().ToList();
        if (view.Count == 0)
        {
            MessageBox.Show(this, "当前筛选结果为空, 没有可写入清单的依赖。", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // 清单保存位置: 优先导出目录, 否则 exe 所在目录
        string dir = _txtExportDir.Text.Trim().Trim('"');
        if (dir.Length == 0)
        {
            try { dir = Path.GetDirectoryName(_exePath) ?? ""; } catch { }
        }
        if (dir.Length == 0 || !Directory.Exists(dir))
        {
            MessageBox.Show(this, "请先选择导出文件夹 (或分析一个磁盘上的 exe)。", "提示",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        SetBusy(true, "正在生成清单...");
        try
        {
            string manifestPath = Path.Combine(dir, "manifest.txt");
            bool filterActive = FilterActive();
            string scope = filterActive
                ? $"当前筛选 ({FilterDescription()}), {view.Count}/{_results.Count} 条"
                : "全部分析结果";
            var (ok, err) = ManifestWriter.Write(manifestPath, _exePath, _exePe!.Arch, view,
                null, null, _chkExcludeSystem.Checked, scopeDescription: scope, ignoredMissing: _ignoredMissing);
            if (ok)
            {
                _btnOpenDir.Enabled = true;
                SetStatus($"清单已生成: {manifestPath}", OkColor);
                OpenInExplorer(manifestPath, selectFile: true);
            }
            else
            {
                ShowError(err ?? "未知错误", "清单生成失败");
                SetStatus("清单生成失败", DangerColor);
            }
        }
        catch (Exception ex)
        {
            ShowError($"生成清单异常:\n{ex}", "错误");
            SetStatus("清单生成失败", DangerColor);
        }
        finally
        {
            SetBusy(false);
        }
    }

    // ================= 通用 =================

    private void ShowError(string message, string title)
    {
        MessageBox.Show(this, message, title, MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    private void SetStatus(string text, Color color)
    {
        // 分析/导出在后台线程运行, 窗体关闭后进度回调仍可能投递 —— 此时静默丢弃
        if (IsDisposed || Disposing) return;
        _statusLabel.Text = text;
        _statusLabel.ForeColor = color;
    }

    private void SetBusy(bool busy, string? initialStatus = null)
    {
        _busy = busy;
        Cursor = busy ? Cursors.WaitCursor : Cursors.Default;
        _btnReanalyze.Enabled = !busy && !string.IsNullOrEmpty(_exePath);
        _btnTree.Enabled = !busy && _results.Count > 0;
        _btnExport.Enabled = !busy && ApplyFilter().Any();
        _btnManifestOnly.Enabled = !busy && ApplyFilter().Any();
        _dropZone.Enabled = !busy;
        _progress.Visible = busy;
        if (busy)
        {
            _progress.Style = ProgressBarStyle.Marquee;
            _progress.MarqueeAnimationSpeed = 30;
            _btnCancel.Visible = true;
            if (initialStatus != null) SetStatus(initialStatus, AccentColor);
        }
        else
        {
            _btnCancel.Visible = false;
            _ctSource?.Dispose();
            _ctSource = null;
        }
    }

    /// <summary>
    /// 设置文件路径: %APPDATA%\DllTrace\settings.txt。
    /// 不放 exe 旁边 —— 分发到 Program Files 等只读目录时写入会静默失败。
    /// </summary>
    private static string SettingsDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DllTrace");

    private static string SettingsFile => Path.Combine(SettingsDir, "settings.txt");

    /// <summary>旧版设置文件位置 (exe 目录), 首次读取时迁移内容。</summary>
    private static string LegacySettingsFile => Path.Combine(AppContext.BaseDirectory, "dlltrace.settings.txt");

    private void LoadSettings()
    {
        try
        {
            string? source = null;
            if (File.Exists(SettingsFile))
            {
                source = SettingsFile;
            }
            else if (File.Exists(LegacySettingsFile))
            {
                source = LegacySettingsFile; // 一次性迁移: 新位置首次保存后旧文件即废弃
            }
            if (source == null) return;

            var lines = File.ReadAllLines(source);
            if (lines.Length > 0 && Directory.Exists(lines[0])) _txtExportDir.Text = lines[0];
            // 第 2 行起为用户忽略的缺失 DLL (规范化名称)
            foreach (var line in lines.Skip(1))
            {
                string name = line.Trim();
                if (name.Length > 0) _ignoredMissing.Add(SystemInfo.NormalizeName(name));
            }
        }
        catch { /* 配置损坏不影响使用 */ }
    }

    private void SaveSettings()
    {
        try
        {
            string dir = _txtExportDir.Text.Trim();
            if (dir.Length > 0 && Directory.Exists(dir))
            {
                Directory.CreateDirectory(SettingsDir);
                var lines = new List<string> { dir };
                lines.AddRange(_ignoredMissing.OrderBy(x => x, StringComparer.Ordinal));
                File.WriteAllLines(SettingsFile, lines);
            }
        }
        catch { /* 写入失败不影响退出 */ }
    }
}
