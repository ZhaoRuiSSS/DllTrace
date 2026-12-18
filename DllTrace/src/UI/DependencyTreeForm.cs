using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;
using DllTrace.Core;

namespace DllTrace.UI;

/// <summary>
/// 依赖树视图窗口：树形展示 exe → DLL 的完整依赖链。
/// 节点着色与主列表一致（缺失红 / 不匹配橙 / 系统灰 / 延迟加载蓝灰 / 引用斜体灰）；
/// 惰性展开（点击才构建子层）；双击或"在列表中定位"跳回主列表对应行。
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
    private static readonly Color SelectionBg = Color.FromArgb(219, 234, 254);

    public DependencyTreeForm(
        string rootDisplay, string rootKey,
        IReadOnlyList<(string Parent, string Child, bool Delayed)> edges,
        IEnumerable<DllInfo> allDlls,
        Func<IEnumerable<DllInfo>> filteredProvider,
        Action<string> locateInGrid,
        Func<DllInfo, bool> isIgnored)
    {
        _rootDisplay = rootDisplay;
        _rootKey = rootKey;
        _edges = edges;
        _filteredProvider = filteredProvider;
        _locateInGrid = locateInGrid;
        _isIgnored = isIgnored;

        Text = $"依赖树 - {rootDisplay}";
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(920, 660);
        MinimumSize = new Size(620, 420);
        BackColor = Color.White;
        Font = new Font("Microsoft YaHei UI", 9.5F);
        ShowInTaskbar = false;
        try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        var byKey = allDlls.ToDictionary(d => SystemInfo.NormalizeName(d.Name), StringComparer.Ordinal);
        var rootData = DependencyTreeBuilder.Build(rootKey, rootDisplay, edges, byKey);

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

        var rootUi = CreateUiNode(rootData, bold: true);
        _tree.Nodes.Add(rootUi);
        FillChildren(rootUi, rootData);
        rootUi.Expand();

        // ---- 底部: 图例 + 操作按钮 ----
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 46, BackColor = Color.FromArgb(249, 250, 251) };

        var legend = new FlowLayoutPanel
        {
            Location = new Point(12, 12),
            Size = new Size(560, 26),
            BackColor = Color.Transparent,
        };
        AddLegend(legend, "缺失", DangerColor);
        AddLegend(legend, "架构不匹配", WarnColor);
        AddLegend(legend, "系统组件", Color.FromArgb(96, 96, 96));
        AddLegend(legend, "（延迟加载）", DelayBlue);
        AddLegend(legend, "↗ 引用（灰）", MutedColor);
        AddLegend(legend, "↻ 循环引用", DangerColor);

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
        Controls.Add(bottom);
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

    // ================= 事件处理 =================

    private void OnBeforeExpand(object? sender, TreeViewCancelEventArgs e)
    {
        if (e.Node is null) return;
        // 占位节点 → 替换为真实子节点
        if (e.Node.Nodes.Count == 1 && e.Node.Nodes[0].Tag as string == DummyMarker)
        {
            e.Node.Nodes.Clear();
            if (e.Node.Tag is DependencyTreeBuilder.TreeNodeData data)
                FillChildren(e.Node, data);
        }
    }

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
            e.Graphics.FillRectangle(new SolidBrush(SelectionBg), e.Bounds);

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
        if (info.IsApiSet) return SysGray;
        if (info.IsSystem) return Color.FromArgb(96, 96, 96);
        return InkDark;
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

        // 节点集 = 当前筛选命中 + 根; 边两端都在集合内才输出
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
}
