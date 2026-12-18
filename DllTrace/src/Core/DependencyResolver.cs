using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace DllTrace.Core;

/// <summary>解析进度通知。</summary>
public sealed record ResolveProgress(int Resolved, int Queued, string CurrentName);

/// <summary>依赖分析结果中记录的一个 DLL 条目。</summary>
public sealed class DllInfo
{
    /// <summary>导入表中声明的原始名称。</summary>
    public string Name { get; set; } = "";
    /// <summary>解析出的完整路径；未找到时为空字符串。</summary>
    public string FullPath { get; set; } = "";
    public bool Found { get; set; }
    public bool IsSystem { get; set; }
    public bool IsApiSet { get; set; }
    /// <summary>是否为延迟加载导入（直接父模块的延迟导入表引入）。</summary>
    public bool DelayLoaded { get; set; }
    /// <summary>
    /// 是否为"启动必需"：从主程序出发沿静态导入边可达。
    /// false 表示该 DLL 只能经由延迟加载链到达, 程序启动时不需要, 仅在使用对应功能时才加载。
    /// </summary>
    public bool RequiredAtStartup { get; set; } = true;
    /// <summary>是否命中内置知识库中的"运行时按需加载"组件 (不视为缺失)。</summary>
    public bool KnownConditional { get; set; }
    public PeArch Arch { get; set; } = PeArch.Unknown;
    /// <summary>依赖层级：0 = exe 的直接依赖，1+ = 间接依赖。</summary>
    public int Level { get; set; }
    /// <summary>首次引用该 DLL 的上层模块。</summary>
    public string RequestedBy { get; set; } = "";
    /// <summary>架构是否与主程序一致（API Set 不参与该判断）。</summary>
    public bool ArchMismatch { get; set; }
    /// <summary>状态描述文本。</summary>
    public string Status { get; set; } = "";
    /// <summary>解析或解析 PE 时的附加错误信息。</summary>
    public string? Error { get; set; }
    /// <summary>文件版本资源（如 "10.0.19041.1"）；无版本信息或未找到时为 null。用于版本冲突提示。</summary>
    public string? FileVersion { get; set; }
}

/// <summary>
/// 依赖解析器：从 exe 出发广度优先递归解析导入表，产出完整的依赖清单。
/// 去重键为规范化后的 DLL 名称（与真实加载器一致：同名 DLL 全进程只加载一次）。
/// </summary>
public sealed class DependencyResolver
{
    private const int MaxNodes = 5000;   // 防御性上限，避免病态文件撑爆内存
    private const int MaxLevel = 32;

    private readonly string _exeDir;
    private readonly string _systemDir;
    private readonly PeArch _exeArch;

    private readonly Dictionary<string, DllInfo> _visited = new(StringComparer.Ordinal); // key: 规范化名称
    private readonly Queue<(string name, string parent, int level, bool delayed)> _queue = new();

    /// <summary>根节点键（exe 文件名的规范化形式）。Analyze 之后有效。</summary>
    public string RootKey { get; private set; } = "";

    /// <summary>完整依赖边列表（父键, 子键, 是否延迟加载边），键为规范化名称，供树形视图与图导出使用。Analyze 之后有效。</summary>
    public IReadOnlyList<(string Parent, string Child, bool Delayed)> Edges => _edges;

    public DependencyResolver(string exePath, PeInfo exePe)
    {
        _exeDir = Path.GetDirectoryName(Path.GetFullPath(exePath)) ?? Environment.CurrentDirectory;
        _systemDir = SystemInfo.GetSystemDirForArch(exePe.Arch);
        _exeArch = exePe.Arch;
    }

    /// <summary>执行完整分析。返回结果列表与分析日志。</summary>
    /// <param name="progress">可选进度回调（每解析完一个节点报告一次）。</param>
    /// <param name="ct">可选取消令牌。</param>
    public (List<DllInfo> Dlls, List<string> Log) Analyze(
        string exePath, PeInfo exePe,
        IProgress<ResolveProgress>? progress = null,
        CancellationToken ct = default)
    {
        var log = new List<string> { $"分析目标: {exePath}", $"目标架构: {PeParser.ArchToString(_exeArch)}", $"系统目录: {_systemDir}" };

        // 根节点：exe 自身的直接依赖（静态导入 + 延迟导入）
        string rootKey = SystemInfo.NormalizeName(Path.GetFileName(exePath));
        RootKey = rootKey;
        foreach (var name in exePe.ImportDlls) Enqueue(name, Path.GetFileName(exePath), 0, false, rootKey, false);
        foreach (var name in exePe.DelayImportDlls) Enqueue(name, Path.GetFileName(exePath), 0, true, rootKey, true);

        while (_queue.Count > 0 && _visited.Count < MaxNodes)
        {
            ct.ThrowIfCancellationRequested();

            var (name, parent, level, delayed) = _queue.Dequeue();
            string key = SystemInfo.NormalizeName(name);
            if (_visited.ContainsKey(key)) continue;

            var info = ResolveOne(name, parent, level, delayed);
            _visited[key] = info;
            progress?.Report(new ResolveProgress(_visited.Count, _queue.Count, name));

            // 已找到的非虚拟 DLL 才继续向下递归
            if (info.Found && !info.IsApiSet && level < MaxLevel)
            {
                try
                {
                    var pe = PeParser.Parse(info.FullPath);
                    if (pe.Error == null)
                    {
                        info.Arch = pe.Arch;
                        info.ArchMismatch = pe.Arch != _exeArch;
                        foreach (var n in pe.ImportDlls) Enqueue(n, info.Name, level + 1, false, key, false);
                        foreach (var n in pe.DelayImportDlls) Enqueue(n, info.Name, level + 1, true, key, true);
                    }
                    else
                    {
                        info.Error = "依赖的 DLL 无法解析导入表：" + pe.Error;
                    }
                }
                catch (Exception ex)
                {
                    info.Error = "递归解析失败：" + ex.Message;
                }
            }
        }

        // 启动必需集计算: 从主程序出发沿"静态导入边"做闭包。
        // 经延迟加载边到达的节点(及其子树)在启动时不需要, 仅使用对应功能时才由加载器补载。
        MarkStartupClosure(rootKey, log);

        var list = _visited.Values.OrderBy(d => d.Level).ThenBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        log.Add($"共发现 {list.Count} 个依赖");
        return (list, log);
    }

    /// <summary>依赖图边: 父模块 -> 子 DLL, 及该边的导入类型 (true = 延迟加载)。</summary>
    private readonly List<(string Parent, string Child, bool Delayed)> _edges = new();

    private void MarkStartupClosure(string rootKey, List<string> log)
    {
        var adjacency = new Dictionary<string, List<(string Child, bool Delayed)>>(StringComparer.Ordinal);
        foreach (var (parent, child, delayed) in _edges)
        {
            if (!adjacency.TryGetValue(parent, out var list))
                adjacency[parent] = list = new List<(string, bool)>();
            list.Add((child, delayed));
        }

        var startup = new HashSet<string>(StringComparer.Ordinal) { rootKey };
        var stack = new Stack<string>();
        stack.Push(rootKey);
        while (stack.Count > 0)
        {
            var u = stack.Pop();
            if (!adjacency.TryGetValue(u, out var list)) continue;
            foreach (var (child, delayed) in list)
            {
                if (!delayed && startup.Add(child))
                    stack.Push(child);
            }
        }

        int startupCount = 0, delayOnlyCount = 0;
        foreach (var d in _visited.Values)
        {
            bool required = startup.Contains(SystemInfo.NormalizeName(d.Name));
            d.RequiredAtStartup = required;
            if (required) startupCount++; else delayOnlyCount++;
        }
        log.Add($"启动必需集: {startupCount} 个; 仅延迟加载可达: {delayOnlyCount} 个");
    }

    private void Enqueue(string rawName, string parent, int level, bool delayed, string parentKey, bool edgeDelayed)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return;
        string trimmed = rawName.Trim();
        _edges.Add((parentKey, SystemInfo.NormalizeName(trimmed), edgeDelayed));
        _queue.Enqueue((trimmed, parent, level, delayed));
    }

    private DllInfo ResolveOne(string name, string parent, int level, bool delayed)
    {
        var info = new DllInfo
        {
            Name = name,
            RequestedBy = parent,
            Level = level,
            DelayLoaded = delayed,
        };

        // 1) API Set 虚拟 DLL：加载器内部映射，磁盘无文件，必为系统组件
        if (SystemInfo.IsApiSetName(name))
        {
            info.IsApiSet = true;
            info.IsSystem = true;
            info.Found = true;
            info.Status = "API Set (虚拟 DLL)";
            return info;
        }

        string? candidate = FindFile(name, new[] { _exeDir }, new[] { _systemDir }, SystemInfo.PathDirs.ToArray());

        if (candidate != null)
        {
            info.Found = true;
            info.FullPath = candidate;
            info.IsSystem = SystemInfo.IsSystemComponent(name, candidate);
            info.Status = info.IsSystem ? "系统组件" : "应用/第三方";
            info.FileVersion = ReadFileVersion(candidate);

            var pe = PeParser.Parse(candidate);
            if (pe.Error == null)
            {
                info.Arch = pe.Arch;
                info.ArchMismatch = pe.Arch != _exeArch;
            }
            else
            {
                info.Error = pe.Error;
            }
        }
        else
        {
            // 常规搜索未命中 -> WinSxS 组件仓库探测 (部分系统组件仅存在于仓库, 运行时按需投影)
            string? sxs = SystemInfo.ProbeWinSxS(name, _exeArch);
            if (sxs != null)
            {
                info.Found = true;
                // WinSxS 中同样混有 VC++ 可再分发包运行库 —— 它们不是 Windows 自带组件,
                // 导出/最小启动集需要携带, 不按系统组件对待
                info.IsSystem = !SystemInfo.IsRedistributableRuntime(name);
                info.FullPath = sxs;
                info.Status = info.IsSystem
                    ? "系统组件仓库 (WinSxS, 运行时按需投影)"
                    : "可再分发包运行库 (WinSxS 仓库)";
                info.FileVersion = ReadFileVersion(sxs);
                var pe = PeParser.Parse(sxs);
                if (pe.Error == null)
                {
                    info.Arch = pe.Arch;
                    info.ArchMismatch = pe.Arch != _exeArch;
                }
                else
                {
                    info.Error = pe.Error;
                }
            }
            else
            {
                info.Found = false;
                info.IsSystem = SystemInfo.KnownDlls.Contains(SystemInfo.NormalizeName(name));
                // 内置知识库：Windows 运行时按需加载组件 (如打印平台 PdmUtilities.dll),
                // 静态分析无法确认文件存在, 但运行时由系统按需提供, 不视为"真缺失"。
                info.KnownConditional = SystemInfo.IsRuntimeConditional(name);
                info.Status = info.KnownConditional
                    ? "已知按需加载组件 (Windows 运行时按需提供)"
                    : info.IsSystem ? "系统 KnownDLL (未定位文件)" : "缺失";
            }
        }

        return info;
    }

    /// <summary>读取文件版本资源；失败或无版本信息返回 null。</summary>
    private static string? ReadFileVersion(string path)
    {
        try
        {
            string v = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion ?? "";
            return v.Length > 0 ? v : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// 简化的加载器搜索顺序：应用程序目录 -> 目标架构系统目录 -> PATH 各目录。
    /// 不模拟 SxS 清单与 .local 重定向（静态分析的限制，会在日志中说明）。
    /// </summary>
    private static string? FindFile(string dllName, params IEnumerable<string>[] searchDirs)
    {
        foreach (var dirGroup in searchDirs)
        {
            foreach (var dir in dirGroup)
            {
                try
                {
                    string candidate = Path.Combine(dir, dllName);
                    if (File.Exists(candidate))
                        return Path.GetFullPath(candidate);
                }
                catch (ArgumentException)
                {
                    // 目录名含非法字符时跳过
                }
                catch (IOException)
                {
                    // 目录不可访问时跳过
                }
            }
        }
        return null;
    }
}
