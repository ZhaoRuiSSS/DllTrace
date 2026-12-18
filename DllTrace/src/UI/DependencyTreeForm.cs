using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using DllTrace.Core;

namespace DllTrace.UI;

/// <summary>
/// 依赖树视图窗口：树形展示 exe → DLL 的完整依赖链（方向自上而下：父模块 → 依赖）。
/// 功能：搜索定位（高亮 + 循环跳转）、视图过滤（全部/仅缺失/仅非系统/仅启动必需）、
/// 展开全部/折叠、节点详情面板、版本冲突/多副本提示、缺失与循环引用标识、Mermaid 导出。
/// 性能：数据模型一次性投影（含节点上限），UI 惰性展开（展开多少构建多少），搜索带防抖。
/// </summary>
public sealed class DependencyTreeForm : Form
{
    private readonly TreeView _tree;
    private readonly Func<IEnumerable<DllInfo>> _filteredProvider;
    private readonly Action<string> _locateInGrid;
    private readonly Func<DllInfo, bool> _isIgnored;
    private readonly string _rootKey;
    private readonly string _rootDisplay;
    private readonly IReadOnlyList<(string Parent, string Child, bool Delayed)> _edges;
    private readonly Dictionary<string, DllInfo> _byKey;
    private readonly IReadOnlyDictionary<string, IReadOnlyList<VersionCopy>> _conflicts;

    private DependencyTreeBuilder.TreeNodeData _rootData = null!;

    // 视图过滤
    private readonly ComboBox _cboView = null!;
    private static readonly (string Label, Func<DllInfo, bool>? Predicate)[] Views =
    {
        ("全部依赖", null),
        ("仅缺失", d => !d.Found),
        ("仅非系统", d => !d.IsSystem),
        ("仅启动必需", d => d.RequiredAtStartup),
    };

    // 搜索
    private readonly TextBox _txtSearch = null!;
    private readonly Label _lblSearchInfo = null!;
    private readonly Label _lblStats = null!;
    private readonly System.Windows.Forms.Timer _searchTimer = new() { Interval = 350 };
    private readonly HashSet<DependencyTreeBuilder.TreeNodeData> _matchData = new();
    private readonly HashSet<DependencyTreeBuilder.TreeNodeData> _matchPaths = new();
    private readonly List<TreeNode> _matchUi = new();
    private int _matchIndex = -1;

    // 详情面板
    private readonly Label _lblDetName = null!;
    private readonly Label _lblDetStatus = null!;
    private readonly Label _lblDetVersion = null!;
    private readonly Label _lblDetArch = null!;
    private readonly Label _lblDetLevel = null!;
    private readonly Label _lblDetBy = null!;
    private readonly Label _lblDetPath = null!;
    private readonly Label _lblDetConflict = null!;

    private static readonly Font BoldFont = new("Microsoft YaHei UI", 9.5F, FontStyle.Bold);
    private static readonly Font ItalicFont = new("Microsoft YaHei UI", 9.5F, FontStyle.Italic);
    private const string DummyMarker = "__dummy__";
    private readonly ToolTip _toolTip = new()
    {
        AutoPopDelay = 10000,
        InitialDelay = 400,
        ReshowDelay = 150,
        ShowAlways = true,
    };

    // 与 MainForm 表格配色保持一致
    private static readonly Color InkDark = Color.FromArgb(31, 41, 55);
    private static readonly Color SysGray = Color.FromArgb(129, 140, 155);
    private static readonly Color DangerColor = Color.FromArgb(220, 38, 38);
    private static readonly Color WarnColor = Color.FromArgb(217, 119, 6);
    private static readonly Color MutedColor = Color.FromArgb(107, 114, 128);
    private static readonly Color DelayBlue = Color.FromArgb(59, 92, 138);
    private static readonly Color PathGray = Color.FromArgb(89, 98, 117);
    private static readonly Color ConflictPurple = Color.FromArgb(126, 58, 178);  // 版本冲突/多副本
    private static readonly Color SelectionBg = Color.FromArgb(219, 234, 254);
    private static readonly Color MatchBg = Color.FromArgb(255, 244, 199);        // 搜索命中淡黄

    public DependencyTreeForm(
        string rootDisplay, string rootKey,
        IReadOnlyList<(string Parent, string Child, bool Delayed)> edges,
        IEnumerable<DllInfo> allDlls,
        Func<IEnumerable<DllInfo>> filteredProvider,
        Action<string> locateInGrid,
        Func<DllInfo, bool> isIgnored,
        IReadOnlyDictionary<string, IReadOnlyList<VersionCopy>> conflicts)
    {
        _rootDisplay = rootDisplay;
        _rootKey = rootKey;
        _edges = edges;
        _filteredProvider = filteredProvider;
        _locateInGrid = locateInGrid;
        _isIgnored = isIgnored;
        _conflicts = conflicts;
        _byKey = allDlls.ToDictionary(d => SystemInfo.NormalizeName(d.Name), StringComparer.Ordinal);

        Text = $"依赖树 - {rootDisplay}";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(1180, 720);
        MinimumSize = new Size(760, 480);
        BackColor = Color.White;
        Font = new Font("Microsoft YaHei UI", 9.5F);
        ShowInTaskbar = false;
        try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        // ---- 顶部工具条: 统计 + 搜索 + 视图 + 展开折叠 ----
        var top = new Panel { Dock = DockStyle.Top, Height = 40, BackColor = Color.FromArgb(249, 250, 251), Padding = new Padding(10, 8, 10, 0) };

        _lblStats = new Label { Text = "", AutoSize = true, Location = new Point(12, 11), ForeColor = MutedColor };

        _txtSearch = new TextBox
        {
            Location = new Point(200, 8),
            Size = new Size(220, 25),
            Anchor = AnchorStyles.Top | AnchorStyles.Left,
        };
        _txtSearch.TextChanged += (_, _) => { _searchTimer.Stop(); _searchTimer.Start(); };
        _txtSearch.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.Handled = true;
                e.SuppressKeyPress = true;
                JumpToMatch();
            }
            if (e.KeyCode == Keys.Escape)
            {
                _txtSearch.Text = "";
            }
        };
        _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); ApplySearch(); };

        _lblSearchInfo = new Label { Text = "", AutoSize = true, Location = new Point(428, 12), ForeColor = MutedColor };

        _cboView = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(540, 8),
            Size = new Size(120, 25),
        };
        foreach (var (label, _) in Views) _cboView.Items.Add(label);
        _cboView.SelectedIndex = 0;
        _cboView.SelectedIndexChanged += (_, _) => { RebuildTree(); ApplySearch(); };

        var btnExpandAll = new Button { Text = "展开全部", Size = new Size(84, 26), FlatStyle = FlatStyle.Flat, Location = new Point(672, 8) };
        btnExpandAll.FlatAppearance.BorderColor = Color.FromArgb(209, 213, 219);
        btnExpandAll.Click += OnExpandAll;
        var btnCollapse = new Button { Text = "折叠到根", Size = new Size(84, 26), FlatStyle = FlatStyle.Flat, Location = new Point(760, 8) };
        btnCollapse.FlatAppearance.BorderColor = Color.FromArgb(209, 213, 219);
        btnCollapse.Click += (_, _) => CollapseToRoot();

        top.Controls.AddRange(new Control[] { _lblStats, _txtSearch, _lblSearchInfo, _cboView, btnExpandAll, btnCollapse });

        // ---- 右侧详情面板 ----
        var detail = new Panel { Dock = DockStyle.Right, Width = 300, BackColor = Color.FromArgb(249, 250, 251), Padding = new Padding(12, 10, 12, 10) };
        var detTitle = new Label
        {
            Text = "节点详情",
            Font = new Font("Microsoft YaHei UI", 10.5F, FontStyle.Bold),
            ForeColor = InkDark,
            AutoSize = true,
            Location = new Point(12, 10),
        };
        _lblDetName = MakeDetailLabel(bold: true, top: 40);
        _lblDetStatus = MakeDetailLabel(top: 72);
        _lblDetVersion = MakeDetailLabel(top: 102);
        _lblDetArch = MakeDetailLabel(top: 132);
        _lblDetLevel = MakeDetailLabel(top: 162);
        _lblDetBy = MakeDetailLabel(top: 192);
        _lblDetPath = new Label
        {
            Font = Font,
            ForeColor = PathGray,
            Location = new Point(12, 222),
            Size = new Size(detail.Width - 24, 110),
            BorderStyle = BorderStyle.None,
            BackColor = Color.Transparent,
        };
        _lblDetPath.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        _lblDetConflict = new Label
        {
            Font = Font,
            ForeColor = ConflictPurple,
            Location = new Point(12, 336),
            Size = new Size(detail.Width - 24, 150),
            BackColor = Color.Transparent,
        };
        _lblDetConflict.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
        detail.Controls.AddRange(new Control[] { detTitle, _lblDetName, _lblDetStatus, _lblDetVersion, _lblDetArch, _lblDetLevel, _lblDetBy, _lblDetPath, _lblDetConflict });

        // ---- 树 ----
        _tree = new TreeView
        {
            Dock = DockStyle.Fill,
            DrawMode = TreeViewDrawMode.OwnerDrawText,
            BorderStyle = BorderStyle.None,
            BackColor = Color.White,
            HideSelection = false,
            ItemHeight = 24,          // 更宽松的行距
            Indent = 26,              // 更清晰的层级缩进
            ShowLines = true,         // 层级连线
            ShowPlusMinus = true,
        };
        _tree.DrawNode += OnDrawNode;
        _tree.BeforeExpand += OnBeforeExpand;
        _tree.NodeMouseDoubleClick += OnNodeDoubleClick;
        _tree.NodeMouseHover += OnNodeHover;
        _tree.MouseLeave += (_, _) => _toolTip.RemoveAll();
        _tree.AfterSelect += (_, _) => UpdateDetailPanel();

        // ---- 底部: 图例 + 操作按钮 ----
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 46, BackColor = Color.FromArgb(249, 250, 251) };

        var legend = new FlowLayoutPanel
        {
            Location = new Point(12, 12),
            Size = new Size(700, 26),
            BackColor = Color.Transparent,
        };
        AddLegend(legend, "缺失", DangerColor);
        AddLegend(legend, "架构不匹配", WarnColor);
        AddLegend(legend, "版本冲突/多副本", ConflictPurple);
        AddLegend(legend, "系统组件", Color.FromArgb(96, 96, 96));
        AddLegend(legend, "（延迟加载）", DelayBlue);
        AddLegend(legend, "↗ 引用（灰）", MutedColor);
        AddLegend(legend, "↻ 循环引用", DangerColor);
        AddLegend(legend, "方向: 父模块 ↓ 依赖", MutedColor);

        var btnLocate = new Button
        {
            Text = "在列表中定位",
            Size = new Size(110, 28),
            FlatStyle = FlatStyle.Flat,
            Enabled = false,
        };
        btnLocate.FlatAppearance.BorderColor = Color.FromArgb(209, 213, 219);
        btnLocate.Click += (_, _) => LocateSelected();
        var btnMermaid = new Button
        {
            Text = "导出 Mermaid",
            Size = new Size(110, 28),
            FlatStyle = FlatStyle.Flat,
        };
        btnMermaid.FlatAppearance.BorderColor = Color.FromArgb(209, 213, 219);
        btnMermaid.Click += OnExportMermaid;
        bottom.Resize += (_, _) =>
        {
            btnMermaid.Location = new Point(bottom.Width - 122, 9);
            btnLocate.Location = new Point(bottom.Width - 122 - 8 - 110, 9);
        };

        _tree.AfterSelect += (_, _) =>
            btnLocate.Enabled = _tree.SelectedNode?.Tag is DependencyTreeBuilder.TreeNodeData { IsReference: false };

        Controls.Add(_tree);
        Controls.Add(detail);
        Controls.Add(top);
        Controls.Add(bottom);

        RebuildTree();
    }

    private Label MakeDetailLabel(bool bold = false, int top = 0)
    {
        return new Label
        {
            Font = bold ? new Font("Microsoft YaHei UI", 10F, FontStyle.Bold) : Font,
            ForeColor = InkDark,
            Location = new Point(12, top),
            AutoSize = false,
            Size = new Size(276, 26),
        };
    }

    private static void AddLegend(FlowLayoutPanel panel, string text, Color color)
    {
        panel.Controls.Add(new Label
        {
            Text = text,
            ForeColor = color,
            AutoSize = true,
            Margin = new Padding(0, 6, 14, 0),
        });
    }

    // ================= 数据构建与视图切换 =================

    /// <summary>按当前视图过滤重建数据模型与 UI 树。</summary>
    private void RebuildTree()
    {
        var predicate = Views[Math.Max(_cboView.SelectedIndex, 0)].Predicate;
        try
        {
            _rootData = DependencyTreeBuilder.Build(_rootKey, _rootDisplay, _edges, _byKey,
                DependencyTreeBuilder.DefaultMaxNodes, predicate);
        }
        catch (Exception ex)
        {
            _rootData = new DependencyTreeBuilder.TreeNodeData { Name = _rootDisplay };
            MessageBox.Show(this, $"构建依赖树失败:\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }

        int dataCount = CountDataNodes(_rootData);
        _lblStats.Text = $"依赖 {_byKey.Count} 个 · 树节点 {dataCount} 个";

        _tree.BeginUpdate();
        _tree.Nodes.Clear();
        var rootUi = CreateUiNode(_rootData, bold: true);
        _tree.Nodes.Add(rootUi);
        FillChildren(rootUi, _rootData);
        _tree.EndUpdate();
        rootUi.Expand();

        if (_rootData.Children.Count == 0)
            _lblSearchInfo.Text = "当前视图下没有依赖节点";
        else
            _lblSearchInfo.Text = "";

        // 数据变了, 搜索状态作废
        _matchData.Clear();
        _matchPaths.Clear();
        _matchUi.Clear();
        _matchIndex = -1;
        if (_txtSearch.Text.Length > 0) ApplySearch();
    }

    private static int CountDataNodes(DependencyTreeBuilder.TreeNodeData n)
    {
        int c = 1;
        foreach (var ch in n.Children) c += CountDataNodes(ch);
        return c;
    }

    // ================= 节点构建（惰性） =================

    private static TreeNode CreateUiNode(DependencyTreeBuilder.TreeNodeData data, bool bold = false)
    {
        // 关键: Text 必须包含全部绘制文本 (引用前缀 + 名称 + 延迟标注),
        // 否则 TreeView 按 Text 宽度计算节点 Bounds, 绘制内容会被截断
        var node = new TreeNode(DisplayText(data) + DelaySuffix(data))
        {
            Tag = data,
        };
        if (bold)
            node.NodeFont = BoldFont;
        else if (data.IsReference)
            node.NodeFont = ItalicFont;
        // 惰性展开: 有子树时先放占位节点, BeforeExpand 时再真正构建
        if (data.HasChildren)
            node.Nodes.Add(new TreeNode("…") { Tag = DummyMarker });
        return node;
    }

    private static void FillChildren(TreeNode ui, DependencyTreeBuilder.TreeNodeData data)
    {
        foreach (var child in data.Children)
            ui.Nodes.Add(CreateUiNode(child));
    }

    /// <summary>确保 UI 节点的子节点已构建（替换占位节点）。</summary>
    private static void EnsureChildrenBuilt(TreeNode ui, DependencyTreeBuilder.TreeNodeData data)
    {
        if (data.HasChildren && ui.Nodes.Count == 1 && ui.Nodes[0].Tag as string == DummyMarker)
        {
            ui.Nodes.Clear();
            FillChildren(ui, data);
        }
    }

    // ================= 展开 / 折叠 =================

    private void OnBeforeExpand(object? sender, TreeViewCancelEventArgs e)
    {
        if (e.Node is null) return;
        // 占位节点 → 替换为真实子节点
        if (e.Node.Tag is DependencyTreeBuilder.TreeNodeData data)
            EnsureChildrenBuilt(e.Node, data);
    }

    private void OnExpandAll(object? sender, EventArgs e)
    {
        int total = CountDataNodes(_rootData);
        if (total > 3000 &&
            MessageBox.Show(this, $"当前视图共 {total} 个节点，展开全部可能需要数秒。继续？",
                "确认", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        Cursor = Cursors.WaitCursor;
        _tree.BeginUpdate();
        try
        {
            BuildAllChildren(_tree.Nodes[0], _rootData);
            _tree.ExpandAll();
            _tree.Nodes[0].EnsureVisible();
        }
        finally
        {
            _tree.EndUpdate();
            Cursor = Cursors.Default;
        }
    }

    /// <summary>递归把整棵数据树全部物化为 UI 节点（ExpandAll 前必须做完）。</summary>
    private static void BuildAllChildren(TreeNode ui, DependencyTreeBuilder.TreeNodeData data)
    {
        EnsureChildrenBuilt(ui, data);
        for (int i = 0; i < ui.Nodes.Count && i < data.Children.Count; i++)
            BuildAllChildren(ui.Nodes[i], data.Children[i]);
    }

    private void CollapseToRoot()
    {
        _tree.CollapseAll();
        _tree.Nodes[0].Expand();
    }

    // ================= 搜索 =================

    /// <summary>执行搜索: 数据层找全部匹配 + 祖先路径, UI 层展开路径、高亮、可循环跳转。</summary>
    private void ApplySearch()
    {
        string kw = _txtSearch.Text.Trim();
        _matchData.Clear();
        _matchPaths.Clear();
        _matchUi.Clear();
        _matchIndex = -1;
        if (kw.Length == 0)
        {
            _lblSearchInfo.Text = "";
            _tree.Invalidate();
            return;
        }

        // 数据层 DFS: 匹配节点及其祖先链 (引用占位节点同样参与匹配)
        var path = new Stack<DependencyTreeBuilder.TreeNodeData>();
        void Visit(DependencyTreeBuilder.TreeNodeData n)
        {
            path.Push(n);
            if (n.Name.Contains(kw, StringComparison.OrdinalIgnoreCase))
            {
                _matchData.Add(n);
                foreach (var p in path) _matchPaths.Add(p);
            }
            foreach (var c in n.Children) Visit(c);
            path.Pop();
        }
        Visit(_rootData);

        if (_matchData.Count == 0)
        {
            _lblSearchInfo.Text = "无匹配";
            _tree.Invalidate();
            return;
        }
        _lblSearchInfo.Text = $"匹配 {_matchData.Count} 个 (Enter 跳转)";

        // UI 层: 展开通往匹配节点的路径, 收集可跳转的 UI 节点
        _tree.BeginUpdate();
        try
        {
            ExpandMatchPaths(_tree.Nodes[0], _rootData);
        }
        finally
        {
            _tree.EndUpdate();
        }
        _tree.Invalidate();

        if (_matchUi.Count > 0)
        {
            _matchIndex = 0;
            SelectMatch();
        }
    }

    private void ExpandMatchPaths(TreeNode ui, DependencyTreeBuilder.TreeNodeData data)
    {
        if (_matchData.Contains(data)) _matchUi.Add(ui);
        if (!data.HasChildren) return;
        EnsureChildrenBuilt(ui, data);
        for (int i = 0; i < ui.Nodes.Count && i < data.Children.Count; i++)
        {
            var cui = ui.Nodes[i];
            var cdata = data.Children[i];
            if (_matchPaths.Contains(cdata))
            {
                cui.Expand();   // 触发 BeforeExpand 构建真实子节点
                ExpandMatchPaths(cui, cdata);
            }
            else if (_matchData.Contains(cdata))
            {
                _matchUi.Add(cui);
            }
        }
    }

    private void JumpToMatch()
    {
        if (_matchUi.Count == 0) { ApplySearch(); return; }
        _matchIndex = (_matchIndex + 1) % _matchUi.Count;
        SelectMatch();
    }

    private void SelectMatch()
    {
        if (_matchIndex < 0 || _matchIndex >= _matchUi.Count) return;
        var node = _matchUi[_matchIndex];
        node.EnsureVisible();
        _tree.SelectedNode = node;
        _tree.Focus();
    }

    // ================= 绘制 =================

    private void OnDrawNode(object? sender, DrawTreeNodeEventArgs e)
    {
        if (e.Node is null || e.Node.Tag is not DependencyTreeBuilder.TreeNodeData data)
        {
            e.DrawDefault = true; // 占位节点
            return;
        }

        var font = e.Node.NodeFont ?? _tree.Font;
        bool selected = (e.State & TreeNodeStates.Selected) != 0;
        if (selected)
        {
            using var selBrush = new SolidBrush(SelectionBg);
            e.Graphics.FillRectangle(selBrush, e.Bounds);
        }
        else if (_matchData.Contains(data))
        {
            using var matchBrush = new SolidBrush(MatchBg);
            e.Graphics.FillRectangle(matchBrush, e.Bounds);
        }

        // 不加 EndEllipsis: 节点 Text 已含全部文本, 长内容可横向滚动查看, 悬停有完整提示
        string main = DisplayText(data);
        TextRenderer.DrawText(e.Graphics, main, font, e.Bounds, ColorFor(data),
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);

        // 延迟加载边: 追加蓝灰标注 (后缀计入节点 Text 宽度, 不会被 Bounds 截断)
        string suffix = DelaySuffix(data);
        if (suffix.Length > 0)
        {
            int offset = TextRenderer.MeasureText(main, font, Size.Empty, TextFormatFlags.NoPadding).Width;
            var rect = new Rectangle(e.Bounds.X + offset, e.Bounds.Y,
                Math.Max(e.Bounds.Width - offset, 120), e.Bounds.Height);
            TextRenderer.DrawText(e.Graphics, suffix, font, rect, DelayBlue,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
        }
    }

    private static string DisplayText(DependencyTreeBuilder.TreeNodeData d)
    {
        if (d.IsReference)
            return d.Note == "循环引用" ? $"↻ {d.Name}（循环引用）"
                 : d.Note == "上限" ? d.Name
                 : $"↗ {d.Name}（已在上层展开）";
        return d.Name;
    }

    /// <summary>延迟加载标注 (绘制为独立颜色后缀, 已计入节点 Text 宽度)。</summary>
    private static string DelaySuffix(DependencyTreeBuilder.TreeNodeData d) =>
        !d.IsReference && d.Delayed ? "（延迟加载）" : "";

    private Color ColorFor(DependencyTreeBuilder.TreeNodeData d)
    {
        if (d.Info == null) return InkDark;                       // 根 exe
        if (d.IsReference) return d.Note == "循环引用" ? DangerColor : MutedColor;
        var info = d.Info;
        if (_isIgnored(info)) return MutedColor;
        if (!info.Found) return DangerColor;
        if (info.ArchMismatch) return WarnColor;
        if (_conflicts.ContainsKey(SystemInfo.NormalizeName(info.Name))) return ConflictPurple;
        if (info.IsApiSet) return SysGray;
        if (info.IsSystem) return Color.FromArgb(96, 96, 96);
        return InkDark;
    }

    // ================= 详情面板 / 定位 =================

    private void UpdateDetailPanel()
    {
        if (_tree.SelectedNode?.Tag is not DependencyTreeBuilder.TreeNodeData data)
        {
            _lblDetName.Text = "（未选中）";
            return;
        }

        _lblDetName.Text = data.Name;

        if (data.Info == null)
        {
            _lblDetStatus.Text = "根节点（主程序）";
            _lblDetVersion.Text = "";
            _lblDetArch.Text = "";
            _lblDetLevel.Text = data.HasChildren ? $"直接依赖 {data.Children.Count} 个" : "无依赖";
            _lblDetBy.Text = "";
            _lblDetPath.Text = "";
            _lblDetConflict.Text = "";
            return;
        }

        var info = data.Info;
        if (data.IsReference)
        {
            _lblDetStatus.Text = $"引用占位: {data.Note}";
            _lblDetVersion.Text = "";
            _lblDetArch.Text = "";
            _lblDetLevel.Text = "";
            _lblDetBy.Text = "";
            _lblDetPath.Text = "完整展开见首次出现的节点。";
            _lblDetConflict.Text = "";
            return;
        }

        string status = info.Found ? "已找到" : "缺失";
        if (_isIgnored(info)) status += " · 已忽略";
        if (info.KnownConditional) status += " · 按需加载组件";
        if (info.IsApiSet) status += " · API Set 虚拟 DLL";
        if (info.IsSystem) status += " · 系统组件";
        if (info.ArchMismatch) status += " · 架构不匹配";
        _lblDetStatus.Text = $"状态: {status}";
        _lblDetStatus.ForeColor = ColorFor(data);

        _lblDetVersion.Text = $"版本: {info.FileVersion ?? "未知"}";
        _lblDetArch.Text = $"架构: {PeParser.ArchToString(info.Arch)}{(info.ArchMismatch ? "（与主程序不一致）" : "")}";
        _lblDetLevel.Text = $"层级: {info.Level}（{(info.Level == 0 ? "直接依赖" : "间接依赖")}）· {info.Status}";
        _lblDetBy.Text = $"首次引用者: {info.RequestedBy}";
        _lblDetPath.Text = string.IsNullOrEmpty(info.FullPath) ? "路径: （未定位）" : $"路径: {info.FullPath}";

        // 版本冲突 / 多副本
        var copies = _conflicts.GetValueOrDefault(SystemInfo.NormalizeName(info.Name));
        if (copies is { Count: >= 2 })
        {
            bool diverged = VersionConflictScanner.HasVersionDivergence(copies);
            var sb = new StringBuilder();
            sb.AppendLine(diverged ? "⚠ 版本冲突 (同名不同版):" : "ℹ 多副本 (同名同版):");
            foreach (var c in copies)
                sb.AppendLine($"  [{c.Version ?? "版本未知"}] {c.Path}");
            _lblDetConflict.Text = sb.ToString().TrimEnd();
        }
        else
        {
            _lblDetConflict.Text = "";
        }
    }

    private void LocateSelected()
    {
        if (_tree.SelectedNode?.Tag is DependencyTreeBuilder.TreeNodeData data && !data.IsReference)
            _locateInGrid(data.Name);
    }

    private void OnNodeDoubleClick(object? sender, TreeNodeMouseClickEventArgs e)
    {
        if (e.Node is not null && e.Node.Tag is DependencyTreeBuilder.TreeNodeData data && !data.IsReference)
            _locateInGrid(data.Name);
    }

    /// <summary>悬停节点时给出完整提示: 全名 + 状态 + 路径 (名称截断时尤其实用)。</summary>
    private void OnNodeHover(object? sender, TreeNodeMouseHoverEventArgs e)
    {
        if (e.Node?.Tag is not DependencyTreeBuilder.TreeNodeData data)
        {
            _toolTip.RemoveAll();
            return;
        }

        var tip = new StringBuilder();
        tip.Append(data.IsReference ? $"引用节点: {data.Name}" : data.Name);
        if (data.Info is { } info)
        {
            tip.AppendLine().Append("状态: ").Append(info.Found ? "已找到" : "缺失");
            if (info.IsApiSet) tip.Append(" · API Set 虚拟 DLL");
            if (info.IsSystem) tip.Append(" · 系统组件");
            if (info.ArchMismatch) tip.Append(" · 架构不匹配");
            if (info.DelayLoaded) tip.Append(" · 延迟加载");
            if (info.FileVersion != null) tip.Append(" · 版本 ").Append(info.FileVersion);
            if (!string.IsNullOrEmpty(info.FullPath))
                tip.AppendLine().Append("路径: ").Append(info.FullPath);
        }
        if (data.Note != null && data.Note != "上限")
            tip.AppendLine().Append($"说明: {data.Note}");
        _toolTip.SetToolTip(_tree, tip.ToString());
    }

    /// <summary>导出当前筛选可见子图为 Mermaid graph TD 文本 (.mmd)。</summary>
    private void OnExportMermaid(object? sender, EventArgs e)
    {
        using var dlg = new SaveFileDialog
        {
            Title = "导出依赖树为 Mermaid 文本",
            Filter = "Mermaid 文本 (*.mmd)|*.mmd|文本文件 (*.txt)|*.txt",
            FileName = $"依赖树-{Path.GetFileNameWithoutExtension(_rootDisplay)}.mmd",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        // 节点集 = 主列表当前筛选命中 + 根; 边两端都在集合内才输出
        var filtered = _filteredProvider().ToList();
        var set = filtered.Select(d => SystemInfo.NormalizeName(d.Name)).ToHashSet(StringComparer.Ordinal);
        set.Add(_rootKey);

        var infoByKey = filtered
            .GroupBy(d => SystemInfo.NormalizeName(d.Name))
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var ids = new Dictionary<string, string>(StringComparer.Ordinal) { [_rootKey] = "N0" };
        int nextId = 1;
        string IdOf(string key)
        {
            if (ids.TryGetValue(key, out var id)) return id;
            return ids[key] = $"N{nextId++}";
        }
        static string Sanitize(string s) => s.Replace("\"", "'");

        var lines = new List<string> { "graph TD" };
        lines.Add($"    N0[\"{Sanitize(_rootDisplay)}\"]");
        int count = 0;
        foreach (var (parent, child, delayed) in _edges)
        {
            if (!set.Contains(parent) || !set.Contains(child)) continue;
            string arrow = delayed ? "-->|延迟加载|" : "-->";
            string label = Sanitize(infoByKey.GetValueOrDefault(child)?.Name ?? child);
            lines.Add($"    {IdOf(parent)} {arrow} {IdOf(child)}[\"{label}\"]");
            count++;
        }
        lines.Add("");
        lines.Add("%% 样式建议: 缺失=红框 (classDef missing fill:#FEF2F2,stroke:#DC2626), 架构不匹配=橙框 (classDef mismatch fill:#FFF8E9,stroke:#D97706)");
        lines.Add($"%% 共 {ids.Count} 节点 / {count} 条边 (仅当前筛选可见子图)");

        try
        {
            File.WriteAllText(dlg.FileName, string.Join('\n', lines) + "\n", new UTF8Encoding(false));
            MessageBox.Show(this, $"已导出 {ids.Count} 节点 / {count} 条边:\n{dlg.FileName}", "导出完成",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"导出失败:\n{ex.Message}", "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _toolTip.Dispose();
            _searchTimer.Dispose();
        }
        base.Dispose(disposing);
    }
}
