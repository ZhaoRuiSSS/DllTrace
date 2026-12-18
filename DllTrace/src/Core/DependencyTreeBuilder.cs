using System;
using System.Collections.Generic;

namespace DllTrace.Core;

/// <summary>
/// 把依赖边列表投影为树形结构。依赖图本质是 DAG（同一 DLL 可被多个模块引用），
/// 树形视图采用 IDE 惯例：首次出现完整展开，重复出现显示为灰色引用节点（避免子树指数爆炸）；
/// 沿祖先链回到自身时标记为循环引用。
/// </summary>
public static class DependencyTreeBuilder
{
    /// <summary>树节点数据。Info 为对应的 DllInfo（根节点与上限占位为 null）。</summary>
    public sealed class TreeNodeData
    {
        public string Name { get; init; } = "";
        public DllInfo? Info { get; init; }
        /// <summary>到达该节点的边是否为延迟加载边。</summary>
        public bool Delayed { get; init; }
        /// <summary>true = 引用/循环/上限占位节点，不再展开子树。</summary>
        public bool IsReference { get; init; }
        /// <summary>引用节点的标记说明（"已在上层展开" / "循环引用" / "上限"）。</summary>
        public string? Note { get; init; }
        public List<TreeNodeData> Children { get; } = new();
        public bool HasChildren => Children.Count > 0;
    }

    /// <summary>渲染节点总数防御上限。</summary>
    public const int DefaultMaxNodes = 20000;

    /// <summary>
    /// 构建以 rootKey 为根的依赖树。
    /// </summary>
    /// <param name="rootKey">根键（exe 文件名的规范化形式）。</param>
    /// <param name="rootDisplay">根节点显示文本（exe 文件名）。</param>
    /// <param name="edges">完整依赖边列表（键为规范化名称）。</param>
    /// <param name="dllsByKey">规范化名称 → DllInfo 映射。</param>
    /// <param name="maxTotalNodes">渲染节点总数上限。</param>
    /// <param name="keepPredicate">可选视图过滤：仅保留命中节点及其全部祖先链（如"仅缺失"视图）。</param>
    public static TreeNodeData Build(
        string rootKey, string rootDisplay,
        IEnumerable<(string Parent, string Child, bool Delayed)> edges,
        IReadOnlyDictionary<string, DllInfo> dllsByKey,
        int maxTotalNodes = DefaultMaxNodes,
        Func<DllInfo, bool>? keepPredicate = null)
    {
        // 邻接表: 父 -> [(子, 延迟)]，完全相同的边去重
        var adjacency = new Dictionary<string, List<(string Child, bool Delayed)>>(StringComparer.Ordinal);
        var seen = new HashSet<(string, string, bool)>(); // ValueTuple 结构相等比较
        foreach (var (p, c, d) in edges)
        {
            if (!seen.Add((p, c, d))) continue;
            if (!adjacency.TryGetValue(p, out var list))
                adjacency[p] = list = new List<(string Child, bool)>();
            list.Add((c, d));
        }

        // 视图过滤: 保留命中节点 + 全部祖先链, 丢弃其余边 (如"仅缺失"视图)
        if (keepPredicate != null)
        {
            var parentsOf = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (var kvp in adjacency)
                foreach (var (child, _) in kvp.Value)
                {
                    if (!parentsOf.TryGetValue(child, out var plist))
                        parentsOf[child] = plist = new List<string>();
                    plist.Add(kvp.Key);
                }

            var kept = new HashSet<string>(StringComparer.Ordinal) { rootKey };
            var stack = new Stack<string>();
            foreach (var (key, info) in dllsByKey)
                if (keepPredicate(info))
                    stack.Push(key);
            while (stack.Count > 0)
            {
                string k = stack.Pop();
                if (!kept.Add(k)) continue;
                if (parentsOf.TryGetValue(k, out var plist))
                    foreach (var p in plist) stack.Push(p);
            }
            adjacency = adjacency
                .Where(kvp => kept.Contains(kvp.Key))
                .ToDictionary(
                    kvp => kvp.Key,
                    kvp => kvp.Value.Where(pair => kept.Contains(pair.Child)).ToList(),
                    StringComparer.Ordinal);
        }

        // 同父的子节点排序: 静态导入在前、延迟在后，组内按名称
        foreach (var list in adjacency.Values)
            list.Sort((a, b) =>
            {
                int byDelay = a.Delayed.CompareTo(b.Delayed);
                return byDelay != 0 ? byDelay
                     : string.Compare(a.Child, b.Child, StringComparison.OrdinalIgnoreCase);
            });

        int total = 1; // 根节点
        var expandedSeen = new HashSet<string>(StringComparer.Ordinal);
        var ancestors = new HashSet<string>(StringComparer.Ordinal) { rootKey };

        var root = new TreeNodeData { Name = rootDisplay, Info = null };

        void BuildChildren(TreeNodeData parent, string key)
        {
            if (!adjacency.TryGetValue(key, out var children)) return;
            foreach (var (child, delayed) in children)
            {
                if (total >= maxTotalNodes)
                {
                    parent.Children.Add(new TreeNodeData
                    {
                        Name = "…（已达显示上限，其余子树省略）",
                        IsReference = true, Note = "上限",
                    });
                    return;
                }
                total++;

                if (ancestors.Contains(child))
                {
                    // 沿祖先链回到自身: 循环引用 (静态解析视角, 实际由加载器处理)
                    parent.Children.Add(new TreeNodeData
                    {
                        Name = child,
                        Info = dllsByKey.GetValueOrDefault(child),
                        Delayed = delayed, IsReference = true, Note = "循环引用",
                    });
                    continue;
                }
                if (expandedSeen.Contains(child))
                {
                    // 菱形依赖: 首次出现已完整展开, 此处只显示引用
                    parent.Children.Add(new TreeNodeData
                    {
                        Name = child,
                        Info = dllsByKey.GetValueOrDefault(child),
                        Delayed = delayed, IsReference = true, Note = "已在上层展开",
                    });
                    continue;
                }

                var node = new TreeNodeData
                {
                    Name = child,
                    Info = dllsByKey.GetValueOrDefault(child),
                    Delayed = delayed,
                };
                parent.Children.Add(node);
                ancestors.Add(child);
                BuildChildren(node, child);
                ancestors.Remove(child);
                expandedSeen.Add(child);
            }
        }

        BuildChildren(root, rootKey);
        return root;
    }
}
