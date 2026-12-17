using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using DllTrace.Core;

namespace DllTrace.Export;

public enum CopyOutcome
{
    Success,
    Overwritten,
    SkippedSystem,
    SkippedApiSet,
    SkippedSamePath,
    SkippedMinimal,
    SkippedIgnored,
    SkippedConditional,
    SkippedArchMismatch,
    SourceMissing,
    Failed,
}

/// <summary>单个 DLL 的复制结果记录。</summary>
public sealed class CopyRecord
{
    public DllInfo Dll { get; init; } = null!;
    public CopyOutcome Outcome { get; set; }
    public string Detail { get; set; } = "";
}

public static class CopyOutcomeText
{
    public static string Of(CopyOutcome o) => o switch
    {
        CopyOutcome.Success         => "复制成功",
        CopyOutcome.Overwritten     => "复制成功 (覆盖旧文件)",
        CopyOutcome.SkippedSystem   => "已跳过 (排除系统 DLL)",
        CopyOutcome.SkippedApiSet   => "已跳过 (API Set 虚拟 DLL)",
        CopyOutcome.SkippedSamePath => "已跳过 (源文件已在导出目录)",
        CopyOutcome.SkippedMinimal  => "已跳过 (最小启动集: 延迟加载依赖)",
        CopyOutcome.SkippedIgnored  => "已跳过 (已忽略: 运行时按需加载)",
        CopyOutcome.SkippedConditional => "已跳过 (Windows 按需加载组件, 运行时由系统提供)",
        CopyOutcome.SkippedArchMismatch => "已跳过 (架构不匹配: 位数与主程序不一致)",
        CopyOutcome.SourceMissing   => "失败 (源文件缺失)",
        CopyOutcome.Failed          => "失败",
        _                           => "未知",
    };
}

/// <summary>
/// DLL 导出器：把分析出的 DLL 复制到用户指定的导出目录。
/// 只读源文件、只写导出目录，绝不修改原始 exe 与原始 DLL。
/// </summary>
public static class DllExporter
{
    /// <summary>
    /// 执行导出。
    /// </summary>
    /// <param name="dlls">分析结果。</param>
    /// <param name="targetDir">导出目录（不存在时会创建）。</param>
    /// <param name="excludeSystem">是否排除系统 DLL（含 API Set）。</param>
    /// <param name="exePathToCopy">同时复制的主程序路径（生成可直接运行的目录）；null 表示不复制。</param>
    /// <param name="progress">可选进度回调（每个文件一条）。</param>
    /// <param name="ct">可选取消令牌。</param>
    /// <param name="minimalStartupOnly">
    /// 最小集模式: 只携带程序"自带"的依赖 —— 排除系统组件 (目标 Windows 自带),
    /// 其余全部已找到的非系统 DLL (含 VC++/MFC 运行库与延迟加载依赖) 都会复制,
    /// 保证目标机器无需预装任何运行库。
    /// </param>
    /// <param name="skipArchMismatch">排除架构不匹配的 DLL (位数与主程序不一致, 实际运行时无法加载)。</param>
    /// <param name="ignoredMissing">用户标记为可忽略的缺失 DLL (规范化小写); 它们不再记为复制失败。</param>
    /// <returns>complete = 导出目录是否已包含全部非系统依赖（可直接配合主程序加载）。</returns>
    public static (List<CopyRecord> Records, string? FatalError, bool Complete) Export(
        IEnumerable<DllInfo> dlls, string targetDir, bool excludeSystem,
        string? exePathToCopy = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default,
        bool minimalStartupOnly = false,
        bool skipArchMismatch = false,
        IReadOnlyCollection<string>? ignoredMissing = null)
    {
        var records = new List<CopyRecord>();

        try
        {
            if (string.IsNullOrWhiteSpace(targetDir))
                return (records, "导出目录为空，请先选择导出文件夹", false);
            targetDir = Path.GetFullPath(targetDir);
            Directory.CreateDirectory(targetDir);
            // 校验目录可写：实际创建一个临时探测文件
            string probe = Path.Combine(targetDir, $".dlltrace_probe_{Guid.NewGuid():N}.tmp");
            try
            {
                File.WriteAllText(probe, "");
            }
            finally
            {
                try { File.Delete(probe); } catch { /* 探测文件清理失败不影响导出 */ }
            }
        }
        catch (UnauthorizedAccessException)
        {
            return (records, $"权限不足：无法创建或写入导出目录 {targetDir}", false);
        }
        catch (ArgumentException)
        {
            return (records, $"导出目录路径非法：{targetDir}", false);
        }
        catch (IOException ex)
        {
            return (records, $"导出目录不可用：{ex.Message}", false);
        }
        catch (Exception ex)
        {
            return (records, $"导出目录初始化失败：{ex.Message}", false);
        }

        // ---- 主程序（可选）----
        if (!string.IsNullOrWhiteSpace(exePathToCopy))
        {
            ct.ThrowIfCancellationRequested();
            var rec = new CopyRecord
            {
                Dll = new DllInfo
                {
                    Name = Path.GetFileName(exePathToCopy),
                    RequestedBy = "(主程序)",
                    Level = 0,
                },
            };
            try
            {
                string dest = Path.Combine(targetDir, Path.GetFileName(exePathToCopy));
                bool existed = File.Exists(dest);
                CopyOne(exePathToCopy, dest, rec);
                rec.Outcome = existed ? CopyOutcome.Overwritten : CopyOutcome.Success;
            }
            catch (UnauthorizedAccessException)
            {
                rec.Outcome = CopyOutcome.Failed;
                rec.Detail = "主程序复制失败：权限不足";
            }
            catch (Exception ex)
            {
                rec.Outcome = CopyOutcome.Failed;
                rec.Detail = "主程序复制失败：" + ex.Message;
            }
            records.Add(rec);
            progress?.Report($"主程序: {rec.Dll.Name}");
        }

        int index = 0;
        var list = dlls.DistinctBy(d => SystemInfo.NormalizeName(d.Name), StringComparer.Ordinal).ToList();
        foreach (var dll in list)
        {
            ct.ThrowIfCancellationRequested();
            index++;
            progress?.Report($"{dll.Name} ({index}/{list.Count})");
            var rec = new CopyRecord { Dll = dll };

            if (!dll.Found)
            {
                // 内置知识库命中的"运行时按需加载"组件: 自动归类, 不参与复制也不视为失败
                if (dll.KnownConditional)
                {
                    rec.Outcome = CopyOutcome.SkippedConditional;
                    rec.Detail = "Windows 按需加载组件, 运行时由系统按需提供, 无需复制";
                }
                // 用户已标记为"忽略"的缺失 DLL: 不视为失败, 记为跳过
                else if (ignoredMissing != null && ignoredMissing.Contains(SystemInfo.NormalizeName(dll.Name)))
                {
                    rec.Outcome = CopyOutcome.SkippedIgnored;
                    rec.Detail = "已标记为忽略 (运行时按需加载), 不参与复制";
                }
                else
                {
                    rec.Outcome = CopyOutcome.SourceMissing;
                    rec.Detail = $"找不到 {dll.Name}，无法复制" + (string.IsNullOrEmpty(dll.Error) ? "" : $"；{dll.Error}");
                }
                records.Add(rec);
                continue;
            }

            if (excludeSystem && dll.IsSystem)
            {
                rec.Outcome = dll.IsApiSet ? CopyOutcome.SkippedApiSet : CopyOutcome.SkippedSystem;
                rec.Detail = dll.IsApiSet ? "API Set 由系统加载器映射，无需复制" : "按用户设置排除系统 DLL";
                records.Add(rec);
                continue;
            }

            if (dll.IsApiSet)
            {
                // 不排除系统时也复制不了不存在的虚拟 DLL，明确说明而不是静默失败
                rec.Outcome = CopyOutcome.SkippedApiSet;
                rec.Detail = "API Set 是虚拟名称，磁盘上无对应文件";
                records.Add(rec);
                continue;
            }

            // 架构不匹配: 位数与主程序不一致, 实际加载器根本无法加载, 复制过去没有意义
            if (skipArchMismatch && dll.ArchMismatch)
            {
                rec.Outcome = CopyOutcome.SkippedArchMismatch;
                rec.Detail = $"按用户设置排除 (位数 {PeParser.ArchToString(dll.Arch)} 与主程序不一致)";
                records.Add(rec);
                continue;
            }

            // 最小集模式: 系统组件由目标 Windows 自带, 一律不复制;
            // 非"系统"的 DLL —— 含 VC++/MFC 运行库与延迟加载依赖 —— 全部随导出目录携带,
            // 保证程序在未安装对应运行库的机器上也能直接运行。
            if (minimalStartupOnly && dll.IsSystem)
            {
                rec.Outcome = CopyOutcome.SkippedMinimal;
                rec.Detail = "最小集模式: 系统 DLL 由目标 Windows 自带, 无需复制";
                records.Add(rec);
                continue;
            }

            try
            {
                string dest = Path.Combine(targetDir, Path.GetFileName(dll.FullPath));
                // 边界：源文件本身就在导出目录（如导出目录=exe 目录），避免自我覆盖
                if (string.Equals(Path.GetFullPath(dll.FullPath), dest, StringComparison.OrdinalIgnoreCase))
                {
                    rec.Outcome = CopyOutcome.SkippedSamePath;
                    rec.Detail = "源文件已在导出目录中，无需复制";
                    records.Add(rec);
                    continue;
                }

                bool existed = File.Exists(dest);
                CopyOne(dll.FullPath, dest, rec);
                rec.Outcome = existed ? CopyOutcome.Overwritten : CopyOutcome.Success;
            }
            catch (UnauthorizedAccessException)
            {
                rec.Outcome = CopyOutcome.Failed;
                rec.Detail = "权限不足，目标位置或源文件拒绝访问";
            }
            catch (IOException ex)
            {
                rec.Outcome = CopyOutcome.Failed;
                rec.Detail = "IO 错误：" + ex.Message;
            }
            catch (Exception ex)
            {
                rec.Outcome = CopyOutcome.Failed;
                rec.Detail = "未知错误：" + ex.Message;
            }
            records.Add(rec);
        }

        // ---- 完整性校验：非系统依赖是否都已就位于导出目录 ----
        // 最小集模式下口径一致: 程序运行所需的全部非系统依赖 (含延迟加载) 都必须就位;
        // 架构不匹配项按用户设置排除时不参与校验
        bool complete = true;
        foreach (var dll in list)
        {
            if (dll.Found && !dll.IsSystem && !dll.IsApiSet
                && !(skipArchMismatch && dll.ArchMismatch))
            {
                string dest = Path.Combine(targetDir, Path.GetFileName(dll.FullPath));
                if (!File.Exists(dest)) { complete = false; break; }
            }
        }
        return (records, null, complete);
    }

    private static void CopyOne(string src, string dest, CopyRecord rec)
    {
        // File.Copy 会继承源文件属性: 若上一次复制把只读属性带了过来,
        // 本次 overwrite 会因无法改写只读目标而失败。覆盖前先清除目标属性。
        if (File.Exists(dest))
        {
            try { File.SetAttributes(dest, FileAttributes.Normal); }
            catch { /* 清除失败时交由 File.Copy 抛出真实原因 */ }
        }
        File.Copy(src, dest, overwrite: true);
        long size = new FileInfo(dest).Length;
        rec.Detail = $"{dest} ({size:N0} 字节)";
    }
}
