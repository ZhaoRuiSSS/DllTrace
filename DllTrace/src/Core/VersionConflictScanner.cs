using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace DllTrace.Core;

/// <summary>同一 DLL 名称在多个目录下的副本。</summary>
public sealed class VersionCopy
{
    public string Path { get; init; } = "";
    public string Directory { get; init; } = "";
    /// <summary>文件版本资源；读取失败或无版本信息为 null。</summary>
    public string? Version { get; init; }
}

/// <summary>
/// 版本冲突 / 多副本检测：同一 DLL 名称存在于多个目录（例如应用目录自带了一份系统同名 DLL、
/// 或两个依赖目录各带一份不同版本的运行库）时，加载器实际加载哪一份取决于搜索顺序，
/// 属于典型的 DLL Hell 风险点。
///
/// 检测范围：以已找到 DLL 所在目录为扫描目录集（不额外枚举整个磁盘），对每个候选名称在
/// 各扫描目录中做 File.Exists 探测——开销 O(候选数 × 目录数)，对数千依赖也在毫秒级。
/// </summary>
public static class VersionConflictScanner
{
    private const int MaxDirs = 300;        // 扫描目录数上限
    private const int MaxVersionReads = 1000; // 版本资源读取次数上限

    /// <summary>
    /// 扫描同名多副本。返回 键(规范化名称) → 副本列表（按目录排序，≥2 项才有条目）。
    /// </summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<VersionCopy>> Scan(IEnumerable<DllInfo> dlls)
    {
        // 1. 扫描目录集 = 已找到、非虚拟 DLL 的所在目录
        var found = dlls.Where(d => d.Found && !d.IsApiSet &&
                                    !string.IsNullOrEmpty(d.FullPath))
                        .ToList();
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in found)
        {
            var dir = Path.GetDirectoryName(d.FullPath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                dirs.Add(dir);
        }
        dirs = dirs.Take(MaxDirs).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (dirs.Count == 0) return EmptyResult;

        // 2. 候选名称 = 全部已找到 DLL 的文件名（含系统组件——应用目录自带同名系统 DLL 也算冲突风险）
        var names = found.Select(d => Path.GetFileName(d.FullPath))
                         .Where(n => !string.IsNullOrEmpty(n))
                         .Distinct(StringComparer.OrdinalIgnoreCase)
                         .ToList();

        // 3. 名称 × 目录 File.Exists 探测
        var copies = new Dictionary<string, List<VersionCopy>>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
        {
            foreach (var dir in dirs)
            {
                string path = Path.Combine(dir, name);
                if (!File.Exists(path)) continue;
                if (!copies.TryGetValue(name, out var list))
                    copies[name] = list = new List<VersionCopy>();
                list.Add(new VersionCopy { Path = path, Directory = dir });
            }
        }

        // 4. 读取副本版本（仅多副本名称需要；总量设上限防病态数据）
        var result = new Dictionary<string, IReadOnlyList<VersionCopy>>(StringComparer.OrdinalIgnoreCase);
        int versionReads = 0;
        foreach (var (name, list) in copies)
        {
            if (list.Count < 2) continue;
            var withVersion = new List<VersionCopy>();
            foreach (var copy in list.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase))
            {
                string? version = null;
                if (versionReads < MaxVersionReads)
                {
                    versionReads++;
                    try
                    {
                        version = FileVersionInfo.GetVersionInfo(copy.Path).FileVersion;
                        if (string.IsNullOrEmpty(version)) version = null;
                    }
                    catch { version = null; }
                }
                withVersion.Add(new VersionCopy
                {
                    Path = copy.Path,
                    Directory = copy.Directory,
                    Version = version,
                });
            }
            result[SystemInfo.NormalizeName(name)] = withVersion;
        }
        return result;
    }

    /// <summary>副本版本是否存在差异（全部未知版本时视为无法判定，返回 false）。</summary>
    public static bool HasVersionDivergence(IReadOnlyList<VersionCopy> copies) =>
        copies.Select(c => c.Version).Where(v => v != null).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1;

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<VersionCopy>> EmptyResult =
        new Dictionary<string, IReadOnlyList<VersionCopy>>();
}
